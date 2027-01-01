using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CloudPrintClient.Services;
using Microsoft.Win32;

namespace CloudPrintClient.UI.Pages;

/**日志查看页面*/
public partial class LogViewPage : UserControl
{
    private List<LogEntry> _allEntries = new();
    private string _logDir => AppPaths.LogDir;
    /**实时刷新定时器*/
    private DispatcherTimer? _liveTimer;
    /**关键词筛选防抖*/
    private DispatcherTimer? _keywordTimer;
    /**当前显示列表*/
    private List<LogRowItem> _display = new();
    private int _liveTicks;

    /**日志加载中标记*/
    private bool _loadingLog;
    private string? _pendingFile;
    /**加载版本号*/
    private int _loadVersion;

    /**单次最多加载5000行*/
    private const int MaxLoadedLines = 5000;

    /**折叠分组结果*/
    private List<LogRowItem> _collapsedItems = new();
    private readonly HashSet<string> _expandedGroups = new();

    private bool _changingFiles;
    private bool _tailLimited;
    private string? _selectedFile;

    public LogViewPage()
    {
        InitializeComponent();
        var defaults = ListLogs.Columns.Select((column, index) => (Column: column, Index: index, Width: column.Width)).ToArray();
        MenuResetColumns.Click += (_, _) =>
        {
            foreach (var item in defaults)
            {
                item.Column.DisplayIndex = item.Index;
                item.Column.Width = item.Width;
            }
        };
    }

    private void LogViewPage_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshLogs();
        if (ChkLive.IsChecked == true) StartLiveTimer();
    }

    private void LogViewPage_Unloaded(object sender, RoutedEventArgs e)
    {
        StopLiveTimer();
        _keywordTimer?.Stop();
        _pendingFile = null;
        _loadVersion++;
    }

    private void RefreshLogs()
    {
        try
        {
            var names = new DirectoryInfo(_logDir).GetFiles("*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.Name).ToList();
            if (!CmbFile.Items.Cast<string>().SequenceEqual(names))
            {
                string? current = CmbFile.SelectedItem as string;
                _changingFiles = true;
                CmbFile.ItemsSource = names;
                CmbFile.SelectedItem = current != null && names.Contains(current) ? current : names.FirstOrDefault();
            }
            LoadSelection();
        }
        catch (Exception ex)
        {
            ShowReadError("无法读取日志目录，请检查目录权限", ex);
        }
        finally { _changingFiles = false; }
    }

    private void CmbFile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_changingFiles && IsLoaded) LoadSelection();
    }

    private void LoadSelection()
    {
        var file = CmbFile.SelectedItem as string;
        if (_selectedFile != file || file == null)
        {
            _loadVersion++;
            _pendingFile = null;
            _selectedFile = file;
            _allEntries = new();
            _tailLimited = false;
            _expandedGroups.Clear();
            RebuildDisplay();
        }
        MenuClear.IsEnabled = file != null;
        if (file != null) _ = LoadLogAsync(file);
        else LblStatus.Text = "";
    }

    private void ShowReadError(string message, Exception ex)
    {
        LblStatus.Text = message;
        LblStatus.Foreground = BrushCache.Get("#B42318");
        if (_allEntries.Count == 0) EmptyLogs.Text = message;
        Log.Warn("UI", $"{message}：{ex.Message}");
    }

    /**后台读取日志尾部*/
    private static (List<LogEntry> Entries, bool Limited) ReadTail(string path)
    {
        var entries = new List<LogEntry>(1024);
        var window = new Queue<string>(MaxLoadedLines);
        bool limited = false;
        /**共享读取正在写入的日志*/
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(fs))
        {
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (window.Count == MaxLoadedLines) { window.Dequeue(); limited = true; }
                window.Enqueue(line);
            }
        }
        // 文本格式的异常堆栈跨行，附到上条正文；窗口开头的孤立续行不生成伪记录。
        StringBuilder? multiline = null;
        foreach (var line in window)
        {
            var entry = ParseLine(line);
            if (entry != null)
            {
                if (multiline != null) entries[entries.Count - 1].Message = multiline.ToString();
                multiline = null;
                entries.Add(entry);
            }
            else if (entries.Count > 0)
            {
                multiline ??= new StringBuilder(entries[entries.Count - 1].Message);
                multiline.AppendLine().Append(line);
            }
        }
        if (multiline != null) entries[entries.Count - 1].Message = multiline.ToString();
        return (entries, limited);
    }

    private async Task LoadLogAsync(string fileName)
    {
        if (_loadingLog)
        {
            /**记录待处理加载请求*/
            _pendingFile = fileName;
            _loadVersion++;
            return;
        }
        _loadingLog = true;
        int version = ++_loadVersion;
        string path = System.IO.Path.Combine(_logDir, fileName);
        if (_allEntries.Count == 0) EmptyLogs.Text = "正在读取日志…";
        if (ChkLive.IsChecked != true) LblStatus.Text = "正在读取…";
        try
        {
            var (entries, limited) = await Task.Run(() => ReadTail(path));
            if (version != _loadVersion || !IsLoaded) return;
            bool follow = ChkLive.IsChecked == true && IsAtBottom();
            _tailLimited = limited;
            _allEntries = entries;
            RebuildDisplay(preservePosition: true);
            LblStatus.Foreground = BrushCache.Get("#53667F");
            LblStatus.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
            if (follow) JumpToLatest();
        }
        catch (Exception ex)
        {
            if (version == _loadVersion && IsLoaded)
                ShowReadError(_allEntries.Count > 0 ? "刷新失败，保留上次结果" : "读取失败，请重新刷新", ex);
        }
        finally
        {
            _loadingLog = false;
            if (_pendingFile != null)
            {
                string next = _pendingFile;
                _pendingFile = null;
                _ = LoadLogAsync(next);
            }
        }
    }

    // 与 Log.Write 对齐：只识别开头四个字段，正文可包含任意括号、连字符和空格。
    private static readonly Regex TextHeader = new(
        @"^\[([^\]]+)\] \[([^\]]+)\] \[([^\]]*)\] \[([^\]]*)\](?: |$)",
        RegexOptions.CultureInvariant);

    private static LogEntry? ParseLine(string line)
    {
        if (line.StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                var entry = Utils.Json.Deserialize<LogEntry>(line);
                if (entry == null || string.IsNullOrEmpty(entry.Time) || string.IsNullOrEmpty(entry.Level)) return null;
                entry.Module ??= "";
                entry.Message ??= "";
                if (string.IsNullOrEmpty(entry.TaskId)) entry.TaskId = "-";
                return entry;
            }
            catch (Newtonsoft.Json.JsonException) { return null; }
        }

        var match = TextHeader.Match(line);
        if (!match.Success) return null;
        return new LogEntry
        {
            Time = match.Groups[1].Value,
            Level = match.Groups[2].Value,
            Module = match.Groups[3].Value,
            TaskId = match.Groups[4].Length == 0 ? "-" : match.Groups[4].Value,
            Message = line.Substring(match.Length)
        };
    }

    /**匹配筛选关键词*/
    private static bool Matches(LogEntry e, string keyword)
        => e.Message.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0
           || e.Module.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0
           || e.TaskId.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0
           || e.Time.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0
           || e.Level.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;

    /**重建日志显示列表*/
    private void RebuildDisplay(bool preservePosition = false)
    {
        var level = CmbLevel.SelectedValue as string;
        string keyword = TxtKeyword.Text.Trim();
        bool allLevels = string.IsNullOrEmpty(level);
        bool noFilter = allLevels && keyword.Length == 0;
        var filtered = noFilter ? _allEntries : _allEntries.Where(e =>
            (allLevels || e.Level == level) && Matches(e, keyword)).ToList();

        /**折叠连续相同日志*/
        var folded = new List<LogRowItem>();
        for (int i = 0; i < filtered.Count;)
        {
            int j = i + 1;
            while (j < filtered.Count && SameLog(filtered[i], filtered[j])) j++;
            int count = j - i;
            if (count >= 2)
            {
                folded.Add(new LogRowItem
                {
                    Entry = filtered[i],
                    IsGroup = true,
                    GroupKey = GroupKeyOf(filtered[i]),
                    RepeatCount = count,
                    GroupEntries = filtered.GetRange(i, count)
                });
            }
            else
            {
                folded.Add(new LogRowItem { Entry = filtered[i] });
            }
            i = j;
        }
        _collapsedItems = folded;
        if (noFilter && _expandedGroups.Count > 0)
            _expandedGroups.IntersectWith(folded.Where(r => r.IsGroup).Select(r => r.GroupKey));

        var display = BuildDisplay();
        if (!SameDisplay(display, _display))
            BindRows(display, ListLogs.SelectedItem as LogRowItem, preservePosition);

        int total = _allEntries.Count;
        TaskColumn.Visibility = _allEntries.Any(e => e.TaskId != "-") ? Visibility.Visible : Visibility.Collapsed;
        BtnWarnings.Content = $"警告 {_allEntries.Count(e => e.Level == "WARN")}";
        BtnErrors.Content = $"错误 {_allEntries.Count(e => e.Level == "ERROR")}";
        BtnReset.IsEnabled = !noFilter;
        BtnExport.IsEnabled = total > 0;
        BtnLatest.IsEnabled = filtered.Count > 0;
        EmptyLogs.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyLogs.Text = total > 0 ? "没有匹配的日志，请调整关键词或重置筛选"
            : CmbFile.SelectedItem == null ? "暂无日志文件，生成日志后请刷新" : "当前文件暂无可显示的日志";
        LblCount.Text = $"已加载 {total} 条" + (_tailLimited ? $"（最近 {MaxLoadedLines} 行）" : "")
            + (noFilter ? "" : $"  ·  匹配 {filtered.Count} 条");
    }

    // 日志滚动到 5000 行后旧记录会移出窗口；按记录恢复视口，而非只按原来的行号。
    private void BindRows(List<LogRowItem> rows, LogRowItem? selected, bool preservePosition)
    {
        var viewer = FindScrollViewer(ListLogs);
        int top = preservePosition && viewer != null ? (int)viewer.VerticalOffset : 0;
        if (top > 0 && top < _display.Count)
        {
            var anchor = _display[top];
            top = Math.Max(0, rows.FindIndex(r => SameRow(r, anchor)));
        }
        _display = rows;
        ListLogs.ItemsSource = rows;
        if (selected != null) ListLogs.SelectedItem = rows.FirstOrDefault(r => SameRow(r, selected));
        viewer?.ScrollToVerticalOffset(top);
    }

    private static bool SameRow(LogRowItem a, LogRowItem b) =>
        a.IsGroup == b.IsGroup && a.Time == b.Time && SameLog(a.Entry, b.Entry);

    /**按展开状态生成列表*/
    private List<LogRowItem> BuildDisplay()
    {
        var display = new List<LogRowItem>();
        foreach (var item in _collapsedItems)
        {
            bool expanded = item.IsGroup && _expandedGroups.Contains(item.GroupKey);
            if (item.IsGroup) item.Expanded = expanded;
            display.Add(item);
            if (expanded)
                display.AddRange(item.GroupEntries.Select(e => new LogRowItem { Entry = e }));
        }
        return display;
    }

    private static bool SameDisplay(List<LogRowItem> a, List<LogRowItem> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].RepeatCount != b[i].RepeatCount || !SameRow(a[i], b[i])) return false;
        }
        return true;
    }

    private static bool SameLog(LogEntry a, LogEntry b) =>
        a.Level == b.Level && a.Module == b.Module && a.TaskId == b.TaskId && a.Message == b.Message;

    private static string GroupKeyOf(LogEntry e) =>
        $"{e.Time}|{e.Level}|{e.Module}|{e.TaskId}|{e.Message}";

    /**切换折叠组展开状态*/
    private void ToggleGroup(LogRowItem group)
    {
        if (!_expandedGroups.Add(group.GroupKey)) _expandedGroups.Remove(group.GroupKey);
        BindRows(BuildDisplay(), group, preservePosition: true);
    }

    /**判断列表是否在底部*/
    private bool IsAtBottom()
    {
        try
        {
            if (ListLogs.Items.Count == 0) return true;
            var viewer = FindScrollViewer(ListLogs);
            return viewer == null || viewer.VerticalOffset >= viewer.ScrollableHeight - 0.5;
        }
        catch
        {
            return true;
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer) return viewer;
            var nested = FindScrollViewer(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private LogRowItem? RowAt(MouseButtonEventArgs e) =>
        e.OriginalSource is DependencyObject source &&
        ItemsControl.ContainerFromElement(ListLogs, source) is DataGridRow row ? row.Item as LogRowItem : null;

    private void ListLogs_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (RowAt(e) is { IsGroup: true } group)
        {
            ToggleGroup(group);
            e.Handled = true;
        }
    }

    private void ListLogs_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && RowAt(e) is { IsGroup: false } row)
        {
            e.Handled = true;
            ShowDetail(row);
        }
    }

    private void ListLogs_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ListLogs.SelectedItem is not LogRowItem row) return;
        e.Handled = true;
        if (row.IsGroup) ToggleGroup(row);
        else ShowDetail(row);
    }

    private void ListLogs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BtnDetail != null) BtnDetail.IsEnabled = ListLogs.SelectedItem != null;
    }

    private void BtnDetail_Click(object sender, RoutedEventArgs e)
    {
        if (ListLogs.SelectedItem is LogRowItem row) ShowDetail(row);
    }

    private void ShowDetail(LogRowItem item)
    {
        var dlg = new LogDetailWindow(FormatDetail(item.Entry)) { Owner = Window.GetWindow(this) };
        dlg.ShowDialog();
    }

    private void BtnLatest_Click(object sender, RoutedEventArgs e) => JumpToLatest();

    private void JumpToLatest()
    {
        if (_display.Count == 0) return;
        var viewer = FindScrollViewer(ListLogs);
        if (viewer != null) viewer.ScrollToBottom();
        else ListLogs.ScrollIntoView(_display[_display.Count - 1]);
    }

    private void BtnMore_Click(object sender, RoutedEventArgs e)
    {
        BtnMore.ContextMenu.PlacementTarget = BtnMore;
        BtnMore.ContextMenu.IsOpen = true;
    }

    private void Page_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            TxtKeyword.Focus();
            TxtKeyword.SelectAll();
        }
        else if (e.Key == Key.Escape && TxtKeyword.IsKeyboardFocusWithin) TxtKeyword.Clear();
        else if (e.Key == Key.F5) RefreshLogs();
        else return;
        e.Handled = true;
    }

    private void QuickFilter_Click(object sender, RoutedEventArgs e)
    {
        var level = ((Button)sender).Tag;
        CmbLevel.SelectedValue = Equals(CmbLevel.SelectedValue, level) ? "" : level;
    }

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        TxtKeyword.Clear();
        _keywordTimer?.Stop();
        if (CmbLevel.SelectedIndex == 0) RebuildDisplay();
        else CmbLevel.SelectedIndex = 0;
    }

    private static string FormatDetail(LogEntry e) =>
        $"时间：{e.Time}\r\n等级：{e.Level}\r\n模块：{e.Module}\r\n任务 ID：{e.TaskId}\r\n\r\n内容：\r\n{e.Message}";

    /**顶部控件*/

    /**关键词变化防抖*/
    private void TxtKeyword_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _keywordTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _keywordTimer.Tick -= KeywordTimer_Tick;
        _keywordTimer.Tick += KeywordTimer_Tick;
        _keywordTimer.Stop();
        _keywordTimer.Start();
    }

    private void KeywordTimer_Tick(object? sender, EventArgs e)
    {
        _keywordTimer?.Stop();
        RebuildDisplay();
    }

    /**切换等级立即筛选*/
    private void CmbLevel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        _keywordTimer?.Stop();
        RebuildDisplay();
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e) => RefreshLogs();

    /**清空当前日志文件*/
    private async void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        if (CmbFile.SelectedItem is not string file)
        {
            Dialogs.Info("请先选择要清空的日志文件。");
            return;
        }
        if (!Dialogs.Confirm($"确定清空日志文件「{file}」吗？\n将删除该文件的全部内容，且不可恢复。", danger: true)) return;
        try
        {
            Log.ClearFile(System.IO.Path.Combine(_logDir, file));
            /**清空后重新加载*/
            if (_selectedFile == file) await LoadLogAsync(file);
        }
        catch (Exception ex)
        {
            Dialogs.Warn($"清空日志失败：{ex.Message}");
        }
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        var entries = _allEntries;
        var dlg = new SaveFileDialog
        {
            Filter = "日志文件|*.log",
            Title = $"导出全部已加载日志（{entries.Count} 条，不受筛选影响）",
            FileName = $"日志导出_{DateTime.Now:yyyyMMdd_HHmmss}.log"
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            /**导出全部已加载日志*/
            File.WriteAllLines(dlg.FileName, entries.Select(e => $"[{e.Time}] [{e.Level}] [{e.Module}] [{e.TaskId}] {e.Message}"));
            Dialogs.Info($"已导出到：{dlg.FileName}");
        }
        catch (Exception ex)
        {
            Dialogs.Error($"导出失败：{ex.Message}");
        }
    }

    /**实时刷新开关*/
    private void ChkLive_Click(object sender, RoutedEventArgs e)
    {
        if (ChkLive.IsChecked == true) StartLiveTimer();
        else StopLiveTimer();
    }

    private void StartLiveTimer()
    {
        if (_liveTimer != null) return;
        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _liveTimer.Tick += LiveTimer_Tick;
        _liveTimer.Start();
    }

    private void StopLiveTimer()
    {
        _liveTimer?.Stop();
        _liveTimer = null;
    }

    private async void LiveTimer_Tick(object? sender, EventArgs e)
    {
        try
        {
            // 慢盘读取尚未结束时跳过本次轮询，避免反复作废正在读取的结果。
            if (_loadingLog || !IsLoaded) return;
            if (++_liveTicks % 5 == 0) RefreshLogs();
            else if (CmbFile.SelectedItem is string f) await LoadLogAsync(f);
        }
        catch (Exception ex)
        {
            Log.Warn("UI", $"日志实时刷新异常：{ex.Message}");
        }
    }

    /**打开日志目录*/
    private void BtnOpenLogDir_Click(object sender, RoutedEventArgs e)
        => OpenDirectoryInExplorer(_logDir);

    /**打开临时目录*/
    private void BtnOpenTempDir_Click(object sender, RoutedEventArgs e)
        => OpenDirectoryInExplorer(AppPaths.TempDir);

    private static void OpenDirectoryInExplorer(string dir)
    {
        try
        {
            if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{dir}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Dialogs.Warn($"打开目录失败：{ex.Message}");
        }
    }
}

public class LogEntry
{
    public string Time { get; set; } = "";
    public string Level { get; set; } = "";
    public string Module { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string Message { get; set; } = "";
}

/**日志显示行*/
public class LogRowItem
{
    public LogEntry Entry { get; set; } = null!;
    public bool IsGroup { get; set; }
    public string GroupKey { get; set; } = "";
    public int RepeatCount { get; set; }
    public List<LogEntry> GroupEntries { get; set; } = new();
    public bool Expanded { get; set; }

    public string Time => Entry.Time;
    public string ShortTime => Time.Length == 23 && Time[10] == ' ' ? Time.Substring(11) : Time;
    public string Level => Entry.Level;
    public string Module => Entry.Module;
    public string TaskId => Entry.TaskId == "-" ? "—" : Entry.TaskId;
    public string Message => Entry.Message;
    public string FoldHint => !IsGroup ? "" : Expanded ? $"收起 {RepeatCount} 条" : $"展开 {RepeatCount} 条";
}

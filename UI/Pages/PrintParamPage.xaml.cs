using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudPrintClient.Models;
using CloudPrintClient.Services;

namespace CloudPrintClient.UI.Pages;

/**打印参数配置页面*/
public partial class PrintParamPage : UserControl
{
    private bool _loading = true; /**加载时抑制事件*/

    private AppConfig? _loadedConfig;
    private int _capabilityRequest;
    private int _editVersion;

    /**纸张编辑草稿*/
    private sealed class PaperDraft
    {
        public string Name { get; set; } = "";
        public string Width { get; set; } = "";
        public string Height { get; set; } = "";
        public string Description { get; set; } = "";
    }

    private readonly ObservableCollection<PaperDraft> _papers = new();
    private static readonly string[] StandardPapers = { "A4", "B5", "A5", "A3" };

    public PrintParamPage()
    {
        InitializeComponent();
        PaperRows.ItemsSource = _papers;
    }

    private void PrintParamPage_Loaded(object sender, RoutedEventArgs e)
    {
        /**保留未提交编辑*/
        if (!ReferenceEquals(_loadedConfig, App.Config.Config)) LoadFromConfig();
        _ = ReloadCapabilitiesAsync();
    }

    private void LoadFromConfig()
    {
        _loading = true;
        try
        {
            LoadFromConfigCore();
            _loadedConfig = App.Config.Config;
            _editVersion++;
            DirtyLabel.Visibility = Visibility.Collapsed;
            LblNotice.Visibility = Visibility.Collapsed;
            BtnRevert.IsEnabled = false;
            ClearErrors();
        }
        finally
        {
            /**确保复位加载标记*/
            _loading = false;
        }
    }

    private void LoadFromConfigCore()
    {
        var p = App.Config.Config.LocalPrintParam;

        /**动态生成纸张选项*/
        RebuildPaperItems(p.PaperSize);

        CmbOrientation.SelectedIndex = p.Orientation == "Landscape" ? 1 : 0;
        NumCopies.Value = RuntimeCompat.Clamp(p.Copies, 1, 99);
        CmbColor.SelectedIndex = p.ColorMode == "Color" ? 1 : 0;
        CmbDuplex.SelectedIndex = Array.IndexOf(new[] { "None", "LongEdge", "ShortEdge" }, p.Duplex);
        if (CmbDuplex.SelectedIndex < 0) CmbDuplex.SelectedIndex = 0;
        TxtPageRange.Text = p.PageRange ?? "";
        CmbNUp.SelectedIndex = Array.IndexOf(new[] { 1, 2, 4, 9 }, p.PagesPerSheet);
        if (CmbNUp.SelectedIndex < 0) CmbNUp.SelectedIndex = 0;
        CmbScale.SelectedIndex = Array.IndexOf(new[] { "FitToPaper", "ActualSize", "Custom" }, p.ScaleMode);
        if (CmbScale.SelectedIndex < 0) CmbScale.SelectedIndex = 0;
        NumScale.Value = RuntimeCompat.Clamp(p.CustomScalePercent, 10, 200);
        ChkOverride.IsChecked = App.Config.Config.AllowCloudOverrideParam;
        ChkCompletion.IsChecked = App.Config.Config.EnablePrintCompletionConfirm;

        /**回填可靠性策略*/
        var cfg = App.Config.Config;
        NumCompletionTimeout.Value = RuntimeCompat.Clamp(cfg.PrintCompletionTimeoutMinutes, 1, 120);
        NumRetry.Value = RuntimeCompat.Clamp(cfg.MaxPrintRetries, 0, 5);
        NumRetryBackoff.Value = RuntimeCompat.Clamp(cfg.PrintRetryBackoffSeconds, 1, 300);
        NumHardTimeout.Value = RuntimeCompat.Clamp(cfg.PrintHardTimeoutMinutes, 5, 240);
        CmbInterruptedPolicy.SelectedIndex =
            string.Equals(cfg.InterruptedTaskPolicy, "retry", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        _papers.Clear();
        foreach (var item in cfg.CustomPaperSizes)
            _papers.Add(new PaperDraft
            {
                Name = item.Name,
                Width = item.WidthMm.ToString(CultureInfo.InvariantCulture),
                Height = item.HeightMm.ToString(CultureInfo.InvariantCulture),
                Description = item.Description ?? ""
            });
    }

    /**重建纸张下拉项*/
    private void RebuildPaperItems(string current)
    {
        CmbPaper.Items.Clear();
        foreach (var s in StandardPapers)
            CmbPaper.Items.Add(new ComboBoxItem { Content = s, Tag = s });
        foreach (var p in App.Config.Config.CustomPaperSizes)
        {
            if (string.IsNullOrWhiteSpace(p.Name)) continue;
            CmbPaper.Items.Add(new ComboBoxItem
            {
                Content = string.IsNullOrEmpty(p.Description) ? p.Name : p.Description,
                Tag = p.Name
            });
        }

        int index = 0;
        for (int i = 0; i < CmbPaper.Items.Count; i++)
        {
            if (CmbPaper.Items[i] is ComboBoxItem item
                && string.Equals(item.Tag as string, current, StringComparison.OrdinalIgnoreCase))
            { index = i; break; }
        }
        CmbPaper.SelectedIndex = index;
    }

    private static bool PositiveSize(string text, out double value)
        => double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
           && value > 0 && !double.IsInfinity(value);

    private bool TryReadPapers(out List<CustomPaperSize> papers)
    {
        papers = new List<CustomPaperSize>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _papers.Count; i++)
        {
            var row = _papers[i];
            string name = row.Name.Trim();
            if (name.Length == 0) return PaperProblem($"第 {i + 1} 行：请填写纸张标识。", i, 0);
            if (StandardPapers.Contains(name, StringComparer.OrdinalIgnoreCase) || !names.Add(name))
                return PaperProblem($"第 {i + 1} 行：标识与其他纸张重复。", i, 0);
            if (!PositiveSize(row.Width, out double width))
                return PaperProblem($"第 {i + 1} 行：宽度必须大于 0。", i, 1);
            if (!PositiveSize(row.Height, out double height))
                return PaperProblem($"第 {i + 1} 行：高度必须大于 0。", i, 2);
            papers.Add(new CustomPaperSize
            {
                Name = name, WidthMm = width, HeightMm = height,
                Description = row.Description.Trim()
            });
        }
        if (CmbPaper.SelectedIndex >= StandardPapers.Length && CmbPaper.SelectedItem is ComboBoxItem current &&
            !names.Contains(current.Tag as string ?? ""))
            return PaperProblem("当前选用的纸张已删除或改名，请先在“纸张大小”中选择其他纸张。");
        return true;
    }

    private bool PaperProblem(string message, int row = -1, int field = 0)
    {
        PaperError.Text = message;
        PaperError.Visibility = Visibility.Visible;
        SetPaperEditor(true);
        if (row >= 0) FocusPaperField(row, field);
        Notice.Show(LblNotice, message, false, seconds: 8);
        return false;
    }

    private void SetPaperEditor(bool open)
    {
        PaperEditor.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        BtnPapers.Content = open ? "收起" : "编辑尺寸";
        if (!open) return;
        PaperEditor.UpdateLayout();
        PaperEditor.BringIntoView();
    }

    private void FocusPaperField(int row, int column)
    {
        PaperRows.UpdateLayout();
        if (PaperRows.ItemContainerGenerator.ContainerFromIndex(row) is ContentPresenter presenter &&
            System.Windows.Media.VisualTreeHelper.GetChildrenCount(presenter) > 0 &&
            System.Windows.Media.VisualTreeHelper.GetChild(presenter, 0) is Grid grid &&
            grid.Children[column] is TextBox field)
        {
            field.BringIntoView();
            field.Focus();
            field.SelectAll();
        }
    }

    private void BtnAddPaper_Click(object sender, RoutedEventArgs e)
    {
        _papers.Add(new PaperDraft());
        MarkEdited(PaperRows, e);
        FocusPaperField(_papers.Count - 1, 0);
    }

    private void RemovePaper_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PaperDraft row } && _papers.Remove(row))
            MarkEdited(PaperRows, e);
    }

    private void PaperFieldChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox { IsKeyboardFocusWithin: true }) MarkEdited(PaperRows, e);
    }

    private void BtnPapers_Click(object sender, RoutedEventArgs e)
        => SetPaperEditor(PaperEditor.Visibility != Visibility.Visible);

    private void SaveToConfig(List<CustomPaperSize> papers, string range)
    {
        var p = App.Config.Config.LocalPrintParam;
        p.PaperSize = (CmbPaper.SelectedItem as ComboBoxItem)?.Tag as string ?? "A4";
        p.Orientation = CmbOrientation.SelectedIndex == 1 ? "Landscape" : "Portrait";
        p.Copies = (int)NumCopies.Value;
        p.ColorMode = CmbColor.SelectedIndex == 1 ? "Color" : "Monochrome";
        p.Duplex = CmbDuplex.SelectedIndex switch { 1 => "LongEdge", 2 => "ShortEdge", _ => "None" };
        p.PageRange = range;
        p.PagesPerSheet = CmbNUp.SelectedIndex switch { 1 => 2, 2 => 4, 3 => 9, _ => 1 };
        p.ScaleMode = CmbScale.SelectedIndex switch { 1 => "ActualSize", 2 => "Custom", _ => "FitToPaper" };
        p.CustomScalePercent = (int)NumScale.Value;
        App.Config.Config.AllowCloudOverrideParam = ChkOverride.IsChecked == true;
        App.Config.Config.EnablePrintCompletionConfirm = ChkCompletion.IsChecked == true;

        /**保存可靠性策略*/
        var cfg = App.Config.Config;
        cfg.PrintCompletionTimeoutMinutes = (int)NumCompletionTimeout.Value;
        cfg.MaxPrintRetries = (int)NumRetry.Value;
        cfg.PrintRetryBackoffSeconds = (int)NumRetryBackoff.Value;
        cfg.PrintHardTimeoutMinutes = (int)NumHardTimeout.Value;
        cfg.InterruptedTaskPolicy = CmbInterruptedPolicy.SelectedIndex == 1 ? "retry" : "skip";
        cfg.CustomPaperSizes = papers;
    }

    private void ClearErrors()
    {
        PaperError.Visibility = Visibility.Collapsed;
        RangeHint.Text = "留空打印全部页，例：1-3,5,8";
        RangeHint.ClearValue(TextBlock.ForegroundProperty);
    }

    private void MarkEdited(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _editVersion++;
        DirtyLabel.Visibility = Visibility.Visible;
        BtnRevert.IsEnabled = true;
        LblNotice.Visibility = Visibility.Collapsed;
        if (sender == TxtPageRange || sender == PaperRows || sender == CmbPaper) ClearErrors();
    }

    private static bool ValidRange(string range)
    {
        if (range.Length == 0) return true;
        foreach (var part in range.Split(','))
        {
            var ends = part.Split('-');
            if (ends.Length > 2 || ends.Any(s => !int.TryParse(s.Trim(), out int n) || n < 1)) return false;
        }
        return true;
    }

    private void BtnRevert_Click(object sender, RoutedEventArgs e)
    {
        LoadFromConfig();
        Notice.Show(LblNotice, "已恢复上次保存的参数");
    }

    private void Page_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.S || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        BtnSave.Focus();
        BtnSave_Click(BtnSave, e);
    }

    private bool TryReadInputs(out List<CustomPaperSize> papers, out string range)
    {
        range = TxtPageRange.Text.Trim().Replace('，', ',').Replace('–', '-');
        if (!ValidRange(range))
        {
            RangeHint.Text = "请填写正整数页码，例如 1-3,5。";
            RangeHint.Foreground = BrushCache.Get("#B42318");
            TxtPageRange.Focus();
            RangeHint.BringIntoView();
            Notice.Show(LblNotice, "未保存，请检查页码范围", false);
            papers = new List<CustomPaperSize>();
            return false;
        }
        return TryReadPapers(out papers);
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadInputs(out var papers, out string range)) return;
        try
        {
            SaveToConfig(papers, range);
            App.Config.Save(raiseSavedEvent: false);
            LoadFromConfig();
            Notice.Show(LblNotice, "参数已保存，将应用于后续打印任务");
        }
        catch (Exception ex) { Dialogs.Error($"打印参数保存失败：{ex.Message}"); }
    }

    private async void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        var bound = App.Printer.BoundPrinter;
        if (bound == null) { Dialogs.Info("请先在「打印机管理」页面把打印机加入打印机池。"); return; }
        int version = _editVersion;
        await Busy.RunAsync(BtnReset, async () =>
        {
            /**后台读取驱动默认值*/
            var defaults = await Task.Run(() =>
            {
                using var session = PrinterService.OpenQueue(bound.DevicePath);
                var ticket = session?.Queue.DefaultPrintTicket
                    ?? throw new InvalidOperationException("无法读取打印机默认设置");
                return (Paper: ticket.PageMediaSize?.PageMediaSizeName, Orientation: ticket.PageOrientation,
                    Copies: ticket.CopyCount, Color: ticket.OutputColor, Duplex: ticket.Duplexing);
            });
            if (version != _editVersion || App.Printer.BoundPrinter?.DevicePath != bound.DevicePath)
            {
                Notice.Show(LblNotice, "参数或打印机已改变，请重新读取默认值", false);
                return;
            }
            string? paper = defaults.Paper switch
            {
                System.Printing.PageMediaSizeName.ISOA3 => "A3",
                System.Printing.PageMediaSizeName.ISOA4 => "A4",
                System.Printing.PageMediaSizeName.ISOA5 => "A5",
                System.Printing.PageMediaSizeName.JISB5 => "B5",
                _ => null
            };
            if (paper != null) RebuildPaperItems(paper);
            if (defaults.Orientation == System.Printing.PageOrientation.Landscape) CmbOrientation.SelectedIndex = 1;
            if (defaults.Orientation == System.Printing.PageOrientation.Portrait) CmbOrientation.SelectedIndex = 0;
            if (defaults.Copies is int copies) NumCopies.Value = RuntimeCompat.Clamp(copies, 1, 99);
            if (defaults.Color == System.Printing.OutputColor.Color) CmbColor.SelectedIndex = 1;
            if (defaults.Color is System.Printing.OutputColor.Monochrome or System.Printing.OutputColor.Grayscale) CmbColor.SelectedIndex = 0;
            CmbDuplex.SelectedIndex = defaults.Duplex switch
            {
                System.Printing.Duplexing.OneSided => 0,
                System.Printing.Duplexing.TwoSidedLongEdge => 1,
                System.Printing.Duplexing.TwoSidedShortEdge => 2,
                _ => CmbDuplex.SelectedIndex
            };
            SettingsScroll.ScrollToTop();
            Notice.Show(LblNotice, paper == null ? "未识别默认纸张，已保留当前纸张。请核对后保存" : "已读取默认值，请核对后保存");
        }, ex => Dialogs.Warn($"读取失败：{ex.Message}"));
    }

    private async System.Threading.Tasks.Task ReloadCapabilitiesAsync()
    {
        var bound = App.Printer.BoundPrinter;
        int request = ++_capabilityRequest;
        BtnReset.Visibility = bound == null ? Visibility.Collapsed : Visibility.Visible;
        if (bound == null) { LblCap.Text = "尚未设置默认打印机，可先保存打印参数"; return; }
        LblCap.Text = $"正在读取 {bound.PrinterName} 的打印能力…";
        try
        {
            /**读取失败仅提示*/
            var cap = await System.Threading.Tasks.Task.Run(() => App.Printer.GetCapabilities(bound.DevicePath));
            if (request != _capabilityRequest) return;
            LblCap.Text = cap.ReadSucceeded
                ? $"{bound.PrinterName}  ·  {(cap.SupportsDuplex ? "支持双面" : "仅单面")}  ·  {(cap.SupportsColor ? "支持彩色" : "仅黑白")}  ·  {string.Join("、", cap.SupportedPaperSizes)}"
                : "暂时无法读取打印机能力，仍可编辑参数";
        }
        catch (Exception ex)
        {
            Log.Warn("UI", $"读取打印机硬件能力失败：{ex.Message}");
            if (request == _capabilityRequest) LblCap.Text = "暂时无法读取打印机能力，仍可编辑参数";
        }
    }
}

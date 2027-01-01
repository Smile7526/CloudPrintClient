using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using CloudPrintClient.Services;

namespace CloudPrintClient.UI.Pages;

public partial class AboutPage : UserControl
{
    private DiagnosticItem[] _results = Array.Empty<DiagnosticItem>();
    private string? _report;

    public AboutPage()
    {
        InitializeComponent();
        ApplyHighResolutionIcon();
    }

    /**加载高分辨率应用图标*/
    private void ApplyHighResolutionIcon()
    {
        try
        {
            var decoder = new IconBitmapDecoder(
                new Uri("pack://application:,,,/Resources/app.ico", UriKind.Absolute),
                BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var best = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
            best.Freeze();
            AppIconImage.Source = best;
        }
        catch { }
    }

    private void AboutPage_Loaded(object sender, RoutedEventArgs e)
    {
        LblVersion.Text = "v" + UpdateService.CurrentVersion;
        var id = App.Config?.Config.ClientId;
        BtnCopyId.IsEnabled = !string.IsNullOrWhiteSpace(id);
        LblClientId.Text = BtnCopyId.IsEnabled ? id : "未生成";
        LblBuild.Text = "未知";
        try
        {
            var exe = RuntimeCompat.ProcessPath;
            if (exe != null && File.Exists(exe))
                LblBuild.Text = File.GetLastWriteTime(exe).ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch (Exception ex) { Log.Warn("UI", $"读取程序文件时间失败：{ex.Message}"); }
    }

    private async void BtnCheck_Click(object sender, RoutedEventArgs e)
    {
        await Busy.RunAsync(BtnCheck, async () =>
        {
            UpdateScroll.ScrollToTop();
            LblUpdate.Text = "正在检查更新…";
            LblUpdate.Foreground = BrushCache.Get("#53667F");
            var info = await App.Update.CheckAsync();
            if (info == null)
            {
                LblUpdate.Text = "无法获取版本信息，请检查「云服务配置」和网络连接后重试。";
                LblUpdate.Foreground = BrushCache.Get("#B42318");
            }
            else if (!info.HasUpdate)
            {
                LblUpdate.Text = $"当前已是最新版本。上次检查：{DateTime.Now:HH:mm:ss}";
                LblUpdate.Foreground = BrushCache.Get("#13754C");
            }
            else
            {
                var notes = string.IsNullOrWhiteSpace(info.ReleaseNotes) ? "" : "\n" + info.ReleaseNotes;
                LblUpdate.Text = $"发现新版本 {info.Version}{notes}";
                LblUpdate.Foreground = BrushCache.Get("#2455B8");
            }
        }, ex =>
        {
            LblUpdate.Text = "检查失败，请稍后重试。";
            LblUpdate.Foreground = BrushCache.Get("#B42318");
            Log.Warn("UI", $"检查更新失败：{ex.Message}");
        });
    }

    public void HandleForceUpdate(UpdateVersionInfo info)
    {
        Dispatcher.BeginInvoke(() =>
        {
            Dialogs.Warn($"检测到强制更新（版本 {info.Version}）。\n{info.ReleaseNotes}\n\n请尽快升级，当前版本可能存在安全风险。",
                "强制更新");
        });
    }

    private async void BtnDiagnose_Click(object sender, RoutedEventArgs e)
    {
        await Busy.RunAsync(BtnDiagnose, async () =>
        {
            ResetResults();
            Summary.Text = "正在检查网络、打印机和系统环境，可切换到其他页面等待结果。";
            Summary.Foreground = BrushCache.Get("#2455B8");
            BtnDiagnose.Content = "诊断中…";
            try
            {
                // 驱动、服务和磁盘查询可能同步等待，避免阻塞界面。
                var items = await Task.Run(() => App.Diagnostics.RunAsync());
                ShowResults(items);
            }
            catch (Exception ex)
            {
                ResetResults();
                BtnDiagnose.Content = "一键诊断";
                Summary.Text = "诊断未完成，请稍后重试。若仍然失败，请查看日志。";
                Summary.Foreground = BrushCache.Get("#B42318");
                Log.Warn("UI", $"运行诊断失败：{ex.Message}");
            }
        });
    }

    private void ResetResults()
    {
        _report = null;
        _results = Array.Empty<DiagnosticItem>();
        Results.ItemsSource = null;
        BtnCopyReport.IsEnabled = false;
        IssuesOnly.IsChecked = false;
        ReportNotice.Visibility = IssuesOnly.Visibility = ResultsScroll.Visibility = Visibility.Collapsed;
        Scope.Visibility = Visibility.Visible;
    }

    private static bool IsIssue(DiagnosticItem item) => item.Status is "fail" or "warn";

    private void ShowResults(List<DiagnosticItem> items)
    {
        if (items.Count == 0) throw new InvalidOperationException("未收到诊断结果");
        // 保留原始顺序、时间和所有条目供复制，筛选只影响屏幕显示。
        _report = DiagnosticsService.BuildReport(items);
        _results = items.OrderBy(i => i.Status switch { "fail" => 0, "warn" => 1, "pass" => 2, _ => 3 }).ToArray();
        int errors = items.Count(i => i.Status == "fail");
        int warnings = items.Count(i => i.Status == "warn");
        int passed = items.Count(i => i.Status == "pass");
        Summary.Foreground = BrushCache.Get("#53667F");
        Summary.Text = $"{DateTime.Now:HH:mm:ss} 已完成   ·   ";
        Summary.Inlines.Add(new Run($"{errors} 异常") { Foreground = errors > 0 ? BrushCache.Get("#B42318") : Summary.Foreground });
        Summary.Inlines.Add(new Run($"   {warnings} 提醒") { Foreground = warnings > 0 ? BrushCache.Get("#914B00") : Summary.Foreground });
        Summary.Inlines.Add($"   {passed} 正常   {items.Count - errors - warnings - passed} 跳过");
        BtnDiagnose.Content = "重新诊断";
        Scope.Visibility = Visibility.Collapsed;
        ResultsScroll.Visibility = Visibility.Visible;
        IssuesOnly.Visibility = errors + warnings > 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnCopyReport.IsEnabled = true;
        RefreshResults();
    }

    private void IssuesOnly_Click(object sender, RoutedEventArgs e) => RefreshResults();

    private void RefreshResults()
    {
        Results.ItemsSource = IssuesOnly.IsChecked == true ? _results.Where(IsIssue) : _results;
        ResultsScroll.ScrollToTop();
    }

    private void CopyId_Click(object sender, RoutedEventArgs e) => Copy(LblClientId.Text, IdNotice, "ID 已复制");

    private void BtnCopyReport_Click(object sender, RoutedEventArgs e)
    {
        if (_report != null) Copy(_report, ReportNotice, "完整报告已复制");
    }

    private static void Copy(string text, TextBlock notice, string message)
    {
        try
        {
            Clipboard.SetText(text);
            Notice.Show(notice, message);
        }
        catch (Exception ex)
        {
            Notice.Show(notice, "复制失败，请重试", false);
            Log.Warn("UI", $"复制到剪贴板失败：{ex.Message}");
        }
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CloudPrintClient.Models;
using CloudPrintClient.Services;

namespace CloudPrintClient.UI.Pages;

/**打印机管理页面*/
public partial class PrinterManagePage : UserControl
{
    public PrinterManagePage()
    {
        InitializeComponent();
        TableLayout.Attach(ListDivider, BtnResetLayout, GridPool, GridPrinters);
    }

    /**合并打印机状态刷新*/
    private int _poolRefreshQueued;
    /**打印机池列表签名*/
    private string? _poolSig;
    private bool _scanning;
    private bool _autoScanned;

    private void PrinterManagePage_Loaded(object sender, RoutedEventArgs e)
    {
        LoadRoutingSettings();
        LoadSelfHealSettings();
        App.Printer.StatusChanged += OnPrinterStatusChanged;
        App.Printer.BindingChanged += OnBindingChanged;
        RefreshPool();
        App.Printer.RequestStatusRefresh();

        /**首次进入自动扫描*/
        if (!_autoScanned)
        {
            _autoScanned = true;
            _ = ScanAsync(showErrorDialog: false);
        }
    }

    private void PrinterManagePage_Unloaded(object sender, RoutedEventArgs e)
    {
        App.Printer.StatusChanged -= OnPrinterStatusChanged;
        App.Printer.BindingChanged -= OnBindingChanged;
    }

    private void OnBindingChanged() => QueuePoolRefresh();

    private void OnPrinterStatusChanged(PrinterStatusInfo status) => QueuePoolRefresh();

    /**UI线程合并刷新*/
    private void QueuePoolRefresh()
    {
        if (Interlocked.Exchange(ref _poolRefreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _poolRefreshQueued, 0);
            if (IsLoaded) RefreshPool();
        }));
    }

    /**路由策略*/

    private bool _routingLoading;

    private void LoadRoutingSettings()
    {
        var r = App.Config.Config.PrinterRouting;
        _routingLoading = true;
        try
        {
            ChkAutoRoute.IsChecked = r.AutoRoute;
            ChkFailover.IsChecked = r.FailoverEnabled;
            ChkBusy.IsChecked = r.FailoverOnBusy;
            ChkBusy.IsEnabled = r.FailoverEnabled;
        }
        finally { _routingLoading = false; }
    }

    private void ChkRouting_Changed(object sender, RoutedEventArgs e)
    {
        if (_routingLoading || !IsLoaded) return;
        ChkBusy.IsEnabled = ChkFailover.IsChecked == true;
        var r = App.Config.Config.PrinterRouting;
        bool changed = r.AutoRoute != ChkAutoRoute.IsChecked || r.FailoverEnabled != ChkFailover.IsChecked
                       || r.FailoverOnBusy != ChkBusy.IsChecked;
        r.AutoRoute = ChkAutoRoute.IsChecked == true;
        r.FailoverEnabled = ChkFailover.IsChecked == true;
        r.FailoverOnBusy = ChkBusy.IsChecked == true;
        /**保存不触发重连*/
        if (changed) App.Config.Save(raiseSavedEvent: false);
    }

    /**自动自愈*/

    /**卡住判定时长选项*/
    private static readonly (string Text, int Value)[] StuckOptions =
    {
        ("不清理卡住作业", 0), ("5 分钟无进展", 5), ("10 分钟无进展", 10), ("15 分钟无进展", 15), ("30 分钟无进展", 30)
    };

    private bool _selfHealLoading;

    private void LoadSelfHealSettings()
    {
        var s = App.Config.Config.SelfHeal;
        _selfHealLoading = true;
        try
        {
            ChkQueueClean.IsChecked = s.QueueAutoClean;
            ChkSpoolerRestart.IsChecked = s.SpoolerAutoRestart;
            ChkNetworkDiagnose.IsChecked = s.NetworkDiagnose;
            CmbStuckMinutes.ItemsSource = StuckOptions.Select(o => o.Text).ToList();
            var match = StuckOptions.FirstOrDefault(o => o.Value == s.StuckJobMinutes);
            /**兼容自定义时长*/
            if (match.Text == null)
            {
                CmbStuckMinutes.ItemsSource = StuckOptions.Select(o => o.Text).Append($"{s.StuckJobMinutes} 分钟无进展").ToList();
                CmbStuckMinutes.SelectedIndex = StuckOptions.Length;
            }
            else
                CmbStuckMinutes.SelectedIndex = Array.FindIndex(StuckOptions, o => o.Value == s.StuckJobMinutes);
        }
        finally { _selfHealLoading = false; }
    }

    private void ChkSelfHeal_Changed(object sender, RoutedEventArgs e)
    {
        if (_selfHealLoading || !IsLoaded) return;   /**加载时不保存*/
        var s = App.Config.Config.SelfHeal;
        s.QueueAutoClean = ChkQueueClean.IsChecked == true;
        s.SpoolerAutoRestart = ChkSpoolerRestart.IsChecked == true;
        s.NetworkDiagnose = ChkNetworkDiagnose.IsChecked == true;
        App.Config.Save(raiseSavedEvent: false);
    }

    private void CmbStuckMinutes_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_selfHealLoading || !IsLoaded || CmbStuckMinutes.SelectedIndex < 0) return;
        int value = CmbStuckMinutes.SelectedIndex < StuckOptions.Length
            ? StuckOptions[CmbStuckMinutes.SelectedIndex].Value
            : App.Config.Config.SelfHeal.StuckJobMinutes;
        if (value == App.Config.Config.SelfHeal.StuckJobMinutes) return;
        App.Config.Config.SelfHeal.StuckJobMinutes = value;
        App.Config.Save(raiseSavedEvent: false);
    }

    /**手动清理打印队列*/
    private async void BtnCleanQueueNow_Click(object sender, RoutedEventArgs e)
    {
        var printers = App.Printer.ConfiguredPrinters;
        if (printers.Count == 0) { Dialogs.Info("请先把至少一台打印机加入打印机池。"); return; }
        string? selected = SelectedPoolItem?.DevicePath;
        if (selected != null) printers = printers.Where(p => string.Equals(p.DevicePath, selected, StringComparison.OrdinalIgnoreCase)).ToList();

        var list = printers;
        await Busy.RunAsync(BtnCleanQueueNow, async () =>
        {
            var results = await Task.Run(() => list.Select(p => App.Printer.CleanQueueJobs(p.DevicePath, p.PrinterName, "手动检查", manual: true)).ToList());
            Dialogs.Show(string.Join(Environment.NewLine + Environment.NewLine, results.Select(r => r.Summary)),
                "打印队列检查结果", MessageBoxButton.OK,
                results.Any(r => r.Removed > 0) ? MessageBoxImage.Warning : MessageBoxImage.Information);
        });
    }

    /**打印机扫描*/

    private void BtnScan_Click(object sender, RoutedEventArgs e) => _ = ScanAsync(showErrorDialog: true);

    /**扫描并刷新打印机*/
    private async Task ScanAsync(bool showErrorDialog)
    {
        if (_scanning) return;
        _scanning = true;
        BtnScan.IsEnabled = false;
        LblScanStatus.Text = "正在扫描打印机…";
        if (GridPrinters.Items.Count == 0)
        {
            EmptyPrinters.Text = LblScanStatus.Text;
            EmptyPrinters.Visibility = Visibility.Visible;
        }
        try
        {
            if (showErrorDialog) App.Printer.RequestStatusRefresh();
            var list = await App.Printer.ScanAsync();
            /**扫描后恢复选中项*/
            string? selectedPath = (GridPrinters.SelectedItem as ScanPrinterItem)?.DevicePath;
            var items = list.Select(d => new ScanPrinterItem(d)).ToList();
            GridPrinters.ItemsSource = items;
            RefreshPool();
            if (selectedPath != null)
                GridPrinters.SelectedItem = items.FirstOrDefault(i => string.Equals(i.DevicePath, selectedPath, StringComparison.OrdinalIgnoreCase));

            LblScanStatus.Text = list.Count == 0
                ? "未发现打印机：请确认打印机已连接并已安装驱动，或已添加到 Windows"
                : $"发现 {list.Count} 台打印机";
            EmptyPrinters.Text = "未发现可用的打印机";
            EmptyPrinters.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateScanButtons();
        }
        catch (Exception ex)
        {
            Log.Warn("UI", $"扫描打印机失败：{ex.Message}");
            LblScanStatus.Text = $"扫描失败：{ex.Message}";
            EmptyPrinters.Text = "扫描失败，点击「扫描打印机」重试";
            if (GridPrinters.Items.Count == 0) EmptyPrinters.Visibility = Visibility.Visible;
            if (showErrorDialog) Dialogs.Warn($"扫描失败：{ex.Message}");
        }
        finally
        {
            _scanning = false;
            BtnScan.IsEnabled = true;
        }
    }

    /**同步池内状态快照*/
    private void SyncScannedRows(List<PoolPrinterItem> pool)
    {
        if (GridPrinters.ItemsSource is not List<ScanPrinterItem> items) return;
        foreach (var it in items)
            it.Sync(pool.FirstOrDefault(p => string.Equals(p.DevicePath, it.DevicePath, StringComparison.OrdinalIgnoreCase)));
        UpdateScanButtons();
    }

    /**更新加入池按钮状态*/
    private void UpdateScanButtons()
        => BtnAddToPool.IsEnabled = GridPrinters.SelectedItem is ScanPrinterItem { InPoolText: "" };

    private void GridPrinters_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateScanButtons();

    private void GridPrinters_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        /**双击加入打印机池*/
        if (GetRowItem(e) is ScanPrinterItem { InPoolText: "" } item)
            _ = AddToPoolAsync(item);
    }

    private async void BtnAddToPool_Click(object sender, RoutedEventArgs e)
    {
        if (GridPrinters.SelectedItem is ScanPrinterItem item) await AddToPoolAsync(item);
    }

    private async Task AddToPoolAsync(ScanPrinterItem item)
    {
        /**禁用按钮防重入*/
        if (!BtnAddToPool.IsEnabled) return;
        BtnAddToPool.IsEnabled = false;
        try
        {
            bool first = App.Printer.ConfiguredPrinters.Count == 0;
            await App.Printer.BindAsync(item);
            RefreshPool();
            LblScanStatus.Text = first
                ? $"已加入打印机池并设为默认打印机：{item.PrinterName}"
                : $"已加入打印机池（备用打印机）：{item.PrinterName}";
        }
        catch (Exception ex)
        {
            Dialogs.Error($"加入打印机池失败：{ex.Message}");
            UpdateScanButtons();
        }
    }

    /**打印机池*/

    private PoolPrinterItem? SelectedPoolItem => GridPool.SelectedItem as PoolPrinterItem;

    /**重建打印机池列表*/
    private void RefreshPool()
    {
        try
        {
            var items = App.Printer.ConfiguredPrinters
                .Select(p => PoolPrinterItem.From(p, App.Printer.GetLastStatus(p.DevicePath)))
                .ToList();
            SyncScannedRows(items);
            string sig = string.Join("\n", items.Select(i => $"{i.DevicePath}|{i.PrinterName}|{i.RoleText}|{i.StatusKind}|{i.RouteText}"));
            if (sig == _poolSig) return;
            _poolSig = sig;

            string? selected = SelectedPoolItem?.DevicePath;
            GridPool.ItemsSource = items;
            if (selected != null)
                GridPool.SelectedItem = items.FirstOrDefault(i => string.Equals(i.DevicePath, selected, StringComparison.OrdinalIgnoreCase));
            EmptyPool.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdatePoolButtons();
        }
        catch (Exception ex)
        {
            /**刷新失败仅记录日志*/
            Log.Warn("UI", $"刷新打印机池列表失败：{ex.Message}");
        }
    }

    /**按选中项更新按钮*/
    private void UpdatePoolButtons()
    {
        var item = SelectedPoolItem;
        BtnEditRoute.IsEnabled = item != null;
        BtnRemove.IsEnabled = item != null;
        BtnSetDefault.IsEnabled = item != null && !item.IsDefault;
    }

    private void GridPool_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdatePoolButtons();

    private void GridPool_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        /**双击编辑路由属性*/
        if (GetRowItem(e) is PoolPrinterItem)
            BtnEditRoute_Click(sender, e);
    }

    /**查找事件所在行数据*/
    private static object? GetRowItem(MouseButtonEventArgs e)
    {
        DependencyObject? dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not DataGridRow)
            dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
        return dep is DataGridRow row ? row.Item : null;
    }

    private void BtnSetDefault_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedPoolItem;
        if (item == null) { Dialogs.Info("请先在打印机池中选择一台打印机。"); return; }
        if (item.IsDefault) return;
        try
        {
            App.Printer.SetDefaultAsync(item.DevicePath);
            RefreshPool();
        }
        catch (Exception ex) { Dialogs.Error($"设置失败：{ex.Message}"); }
    }

    private void BtnEditRoute_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedPoolItem;
        if (item == null) { Dialogs.Info("请先在打印机池中选择一台打印机。"); return; }
        var printer = App.Printer.FindPrinter(item.DevicePath);
        if (printer == null) return;

        var dialog = new PrinterRouteWindow(printer) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        try
        {
            App.Printer.UpdateRoutingAsync(printer.DevicePath, target => dialog.ApplyTo(target), $"更新路由属性: {printer.PrinterName}");
            RefreshPool();
        }
        catch (Exception ex) { Dialogs.Error($"保存失败：{ex.Message}"); }
    }

    private async void BtnRemove_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedPoolItem;
        if (item == null) { Dialogs.Info("请先在打印机池中选择一台打印机。"); return; }
        if (!Dialogs.Confirm(
                $"确定把「{item.PrinterName}」移出打印机池吗？\n\n移出后任务不会再交给这台打印机出纸。",
                "移出打印机池", danger: true))
            return;
        try
        {
            await App.Printer.RemoveAsync(item.DevicePath, "用户手动移出打印机池");
            RefreshPool();
        }
        catch (Exception ex) { Dialogs.Error($"移出失败：{ex.Message}"); }
    }

    private async void BtnTestPrint_Click(object sender, RoutedEventArgs e)
    {
        /**未选中则用默认打印机*/
        var printer = (SelectedPoolItem != null ? App.Printer.FindPrinter(SelectedPoolItem.DevicePath) : null) ?? App.Printer.BoundPrinter;
        if (printer == null)
        {
            Dialogs.Warn("请先把至少一台打印机加入打印机池，再打印测试页。");
            return;
        }

        await Busy.RunAsync(BtnTestPrint, async () =>
        {
            var result = await App.Print.PrintTestPageAsync(printer.DevicePath);
            if (result.Status == "success")
                Dialogs.Info($"测试页已提交打印。\n打印机：{result.PrinterName}\n\n若打印机正常，稍后应输出一张含系统信息的测试页。");
            else
                Dialogs.Error($"测试打印失败：{result.ErrorMsg}");
        }, ex => Dialogs.Error($"测试打印失败：{ex.Message}"));
    }

    private void BtnSetSystemDefault_Click(object sender, RoutedEventArgs e)
    {
        var printer = (SelectedPoolItem != null ? App.Printer.FindPrinter(SelectedPoolItem.DevicePath) : null) ?? App.Printer.BoundPrinter;
        if (printer == null)
        {
            Dialogs.Warn("请先把至少一台打印机加入打印机池。");
            return;
        }
        try
        {
            App.Printer.SetAsSystemDefault(printer.DevicePath);
            Dialogs.Info($"已设置系统默认打印机：{printer.PrinterName}");
        }
        catch (Exception ex)
        {
            Dialogs.Warn($"设置系统默认打印机失败：{ex.Message}");
        }
    }
}

/**扫描结果行*/
public sealed class ScanPrinterItem : PrinterDevice, System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public string StatusKind { get; private set; }
    private readonly string _scannedKind;
    private readonly bool _scannedOnline;

    public ScanPrinterItem(PrinterDevice device)
    {
        PrinterName = device.PrinterName;
        DevicePath = device.DevicePath;
        PrinterIp = device.PrinterIp;
        _scannedOnline = IsOnline = device.IsOnline;
        IsNetwork = device.IsNetwork;
        ScanStatus = device.ScanStatus;
        _scannedKind = StatusKind = ScanStatus != null ? PoolPrinterItem.Classify(ScanStatus) : IsOnline ? "online" : "offline";
    }

    /**池内角色文本*/
    public string InPoolText { get; private set; } = "";

    public void Sync(PoolPrinterItem? item)
    {
        string role = item?.RoleText ?? "";
        if (role != InPoolText)
        {
            InPoolText = role;
            PropertyChanged?.Invoke(this, new(nameof(InPoolText)));
        }
        bool online = item?.IsOnline ?? _scannedOnline;
        if (IsOnline != online)
        {
            IsOnline = online;
            PropertyChanged?.Invoke(this, new(nameof(IsOnline)));
        }
        string kind = item?.StatusKind ?? _scannedKind;
        if (kind != StatusKind)
        {
            StatusKind = kind;
            PropertyChanged?.Invoke(this, new(nameof(StatusKind)));
        }
    }
}

/**打印机池列表行*/
public sealed class PoolPrinterItem
{
    public string DevicePath { get; init; } = "";
    public string PrinterName { get; init; } = "";
    public bool IsDefault { get; init; }
    public bool IsOnline { get; init; }
    public string RoleText => IsDefault ? "默认" : "备用";
    /**打印机状态分类*/
    public string StatusKind { get; init; } = "unknown";
    public string RouteText { get; init; } = "";

    public static PoolPrinterItem From(PrinterBindConfig p, PrinterStatusInfo? status)
        => new()
        {
            DevicePath = p.DevicePath,
            PrinterName = p.PrinterName,
            IsDefault = p.IsDefault,
            IsOnline = status?.IsOnline == true,
            RouteText = p.RoutingSummary,
            StatusKind = Classify(status)
        };

    internal static string Classify(PrinterStatusInfo? s)
    {
        if (s == null) return "checking";
        if (s.IsUnknown) return "unknown";
        if (s.HasError || s.IsOutOfPaper || s.IsPaperJammed || s.IsDoorOpened) return "fault";
        if (!s.IsOnline) return "offline";
        return s.IsBusy ? "busy" : "online";
    }
}

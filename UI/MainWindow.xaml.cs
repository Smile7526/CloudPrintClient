using System.ComponentModel;
using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using CloudPrintClient.Models;
using CloudPrintClient.Services;
using CloudPrintClient.UI.Pages;
using Hardcodet.Wpf.TaskbarNotification;
using Application = System.Windows.Application;

namespace CloudPrintClient.UI;

/**主窗口与托盘常驻*/
public partial class MainWindow : Window
{
    private System.Threading.Timer? _wsTimer;
    private System.Drawing.Icon? _trayIcon; /**托盘原生图标，退出时释放*/

    /**有任务时托盘图标呼吸闪动*/
    private System.Windows.Threading.DispatcherTimer? _breathTimer;
    private readonly System.Collections.Generic.List<System.Drawing.Icon> _breathFrames = new();
    private int _breathIndex;
    /**设备变更消息，监听打印机热插拔*/
    private const int WM_DEVICECHANGE = 0x0219;

    public MainWindow(ConfigLoadStatus loadStatus)
    {
        InitializeComponent();
        Title = TrayIcon.ToolTipText = $"云打印客户端 v{UpdateService.CurrentVersion}";

        ApplyApplicationIcon();

        /**状态栏不显示设备标识与版本*/

        /**托盘双击手动判定：500毫秒内两次点击*/
        DateTime lastTrayClick = DateTime.MinValue;
        TrayIcon.MouseLeftButtonDown += (s, args) =>
        {
            if ((DateTime.UtcNow - lastTrayClick).TotalMilliseconds < 500) ShowFromTray();
            lastTrayClick = DateTime.UtcNow;
        };

        /**配置损坏自动重置，签名失败弹窗*/
        if (loadStatus == ConfigLoadStatus.CorruptedReset)
        {
            MessageBox.Show(this, "配置文件损坏，已重置为默认配置。", "云打印客户端", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        RestoreWindowState();
        EnsurePageCreated(MainTabs.SelectedIndex);   /**仅创建当前选中页*/
        ChkAutoStart.IsChecked = AutoStartService.IsEnabled();

        Loaded += OnLoaded;
        LocationChanged += (_, _) => SaveWindowStateDebounced();
        SizeChanged += (_, _) => SaveWindowStateDebounced();
    }

    /**签名失败时选择重置、退出或重签*/
    internal static Models.DeviceFingerprintReportData ResolveSignature(ConfigService config)
    {
        var issue = config.PendingSignatureIssue ?? throw new InvalidOperationException("缺少签名告警信息");
        string reason = issue.Reason == "signatureFileMissing" ? "配置签名文件丢失或损坏" : "配置签名校验失败";
        var choice = MessageBox.Show(
            $"{reason}。配置可能被修改或来自其他电脑。\n\n" +
            "是：保留配置并重新签名（仅限已核对来源的配置）。\n" +
            "否：重置为默认配置，仅保留客户端 ID。\n" +
            "取消：直接退出，不修改配置。",
            "云打印客户端 - 配置完整性告警", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        string action = "exit";
        if (choice is MessageBoxResult.Yes or MessageBoxResult.No)
        {
            bool trust = choice == MessageBoxResult.Yes;
            if (MessageBox.Show(trust ? "已核对服务器地址、下载授权和打印设置，确认信任并重新签名？"
                    : "重置将删除 Token、代理凭据、下载鉴权头和打印机绑定。确认重置？",
                trust ? "信任并重新签名" : "重置配置", MessageBoxButton.OKCancel,
                MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK)
            {
                if (trust) config.RecomputeSignature();
                else config.ResetAfterSignatureFail();
                action = trust ? "resign" : "reset";
            }
        }
        return new Models.DeviceFingerprintReportData
        {
            Reason = issue.Reason, FingerprintDigest = issue.FingerprintDigest, UserAction = action
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        /**初始化异常只记录提示不退出*/
        try
        {
            await InitUiAsync();
        }
        catch (Exception ex)
        {
            Log.Error("UI", "主窗口初始化异常（客户端继续运行）", ex: ex);
            try { ShowAppBalloon("界面初始化异常", $"部分界面功能可能不可用：{ex.Message}"); } catch { }
        }
    }

    /**初始化界面、订阅事件并启动服务*/
    private async Task InitUiAsync()
    {
        App.UiContext = SynchronizationContext.Current;

        /**注册全局热键，失败提示修改配置*/
        App.Hotkey.HotkeyPressed += ShowFromTray;
        if (!App.Hotkey.Register(App.Config?.Config.Hotkey))
        {
            ShowAppBalloon("全局热键注册失败",
                $"热键「{App.Config?.Config.Hotkey}」可能已被其他程序占用。\n请在「云服务配置」页修改热键配置后重新启动程序。");
        }

        App.Update.OptionalUpdateAvailable += info =>
            App.RunOnUi(() => ShowAppBalloon("发现新版本",
                $"版本 {info.Version} 可用：{info.ReleaseNotes}\n请到【关于与更新】页面查看版本信息，联系管理员手动升级。"));

        App.Update.ForceUpdateRequired += info => App.RunOnUi(() => EnsureAboutPage().HandleForceUpdate(info));

        App.Cloud.StateChanged += s => App.RunOnUi(() => UpdateStatusBar(s));
        App.Cloud.FailureChanged += () => App.RunOnUi(() => UpdateStatusBar(App.Cloud.State));
        UpdateStatusBar(App.Cloud.State);
        RefreshModeLabel();

        /**刷新底部任务状态标签*/
        App.Tasks.CurrentTaskChanged += _ => App.RunOnUi(RefreshTaskLabel);
        RefreshTaskLabel();

        App.Tasks.CurrentTaskChanged += _ => App.RunOnUi(UpdateTrayBreathing);
        App.Tasks.QueueViewChanged += () => App.RunOnUi(() => { RefreshTaskLabel(); UpdateTrayBreathing(); });
        UpdateTrayBreathing();

        /**队列阻塞时立即告警提醒用户*/
        App.Tasks.QueueBlocked += taskId => App.RunOnUi(() =>
        {
            RefreshTaskLabel();
            if (App.Tasks.StorageFault)
            {
                ShowAppBalloon("打印队列已阻塞", "任务数据库异常，已停止接单。请核对作业、修复数据库后重启。");
                return;
            }
            int hardMinutes = App.Config?.Config.PrintHardTimeoutMinutes ?? 30;
            ShowAppBalloon("打印队列已阻塞",
                $"任务 {taskId} 打印线程超过 {hardMinutes} 分钟未返回，队列已停止消费。请到【任务队列】页处理。");
            NotifyAlert("queueBlocked", "打印队列已阻塞",
                $"任务 {taskId} 的打印线程疑似卡死在打印机驱动中（已上报 PRINT_HUNG）。\n" +
                "队列已停止消费以保护打印顺序。请检查打印机与 Print Spooler，" +
                "清理残留作业后到【任务队列】页点击「强制恢复」。");
        });

        /**展示上报积压，便于观测投递*/
        StartOutboxIndicator();

        /**绑定变化时刷新打印机状态*/
        App.Printer.BindingChanged += () => App.RunOnUi(UpdatePrinterStatus);
        UpdatePrinterStatus();

        /**Token失效提示并跳到云服务配置页*/
        App.Cloud.TokenInvalidDetected += () => App.RunOnUi(() =>
        {
            ShowAppBalloon("Token 鉴权失败",
                "云服务 Token 无效或已过期，长连接已断开。请到【云服务配置】页重新填写 Token。");
            NavigateTo("cloud");
        });

        /**新任务弹自定义提醒，不依赖系统通知*/
        App.Tasks.TaskAccepted += task => App.RunOnUi(() => ShowTaskReceivedToast(task));

        /**挂钩设备变更消息监听热插拔*/
        var hwndSource = PresentationSource.FromVisual(this) as HwndSource;
        hwndSource?.AddHook(WndProc);
        /**句柄就绪后设置原生任务栏图标*/
        if (hwndSource != null) ApplyNativeWindowIcons(hwndSource.Handle);

        if (_exiting) return;
        await App.StartServicesAsync();
        if (_exiting) return;
    }

    /**按Tag切换页面，避免硬编码下标*/
    private void NavigateTo(string tag)
    {
        for (int i = 0; i < MainTabs.Items.Count; i++)
        {
            if (MainTabs.Items[i] is System.Windows.Controls.TabItem { Tag: string t } && t == tag)
            {
                MainTabs.SelectedIndex = i;
                return;
            }
        }
    }

    /**设备变更时重新校验绑定打印机*/
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DEVICECHANGE)
        {
            App.Printer?.OnDeviceChanged();
        }
        else if (msg == WM_DPICHANGED)
        {
            try
            {
                int dpi = (int)(wParam.ToInt64() & 0xFFFF);
                double scale = dpi > 0 ? dpi / 96.0 : System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
                Dispatcher.BeginInvoke(new Action(() => ApplyNativeWindowIcons(hwnd, scale)));
            }
            catch { }
        }
        return IntPtr.Zero;
    }

    /**状态映射为文字与颜色*/
    private static (string Text, string Color) Describe(ConnState s) => s switch
    {
        ConnState.Connected => ("已连接", "#22C55E"),
        ConnState.PollingMode when App.Cloud.IsFallbackPolling => ("轮询中（WS 降级）", "#F59E0B"),
        ConnState.PollingMode => ("已连接（轮询）", "#22C55E"),
        ConnState.Connecting => ("连接中…", "#F59E0B"),
        ConnState.Failed => ("连接失败", "#EF4444"),
        _ => ("未连接", "#9CA3AF")
    };

    /**刷新云服务状态标签与颜色*/
    private void UpdateStatusBar(ConnState s)
    {
        RefreshModeLabel();
        var cloud = App.Cloud;
        var (text, color) = Describe(s);
        /**鉴权失败需人工处理，单独标明*/
        if (s == ConnState.Failed && cloud?.IsAuthFailed == true) text = "鉴权失败（Token 无效）";
        else if (s == ConnState.Failed && !string.IsNullOrEmpty(cloud?.LastErrorTitle)) text = $"连接失败（{cloud!.LastErrorTitle}）";
        else if (s == ConnState.Disconnected && !string.IsNullOrEmpty(cloud?.LastErrorTitle)) text = $"未连接（{cloud!.LastErrorTitle}）";
        var brush = BrushCache.Get(color);
        LblCloudState.Text = $"云服务：{text}";
        LblCloudState.ToolTip = string.IsNullOrEmpty(cloud?.LastErrorDetail) ? null : cloud!.LastErrorDetail;
        LblCloudState.Foreground = brush;
        StatusDot.Fill = brush;

        /**连接成功气泡每分钟最多一次*/
        if (s == ConnState.Connected
            && (DateTime.UtcNow - _lastConnectedBalloonUtc).TotalSeconds >= 60)
        {
            _lastConnectedBalloonUtc = DateTime.UtcNow;
            ShowAppBalloon("云打印客户端", "云服务已连接");
        }
    }
    private DateTime _lastConnectedBalloonUtc = DateTime.MinValue;

    /**底部左段显示连接模式*/
    private void RefreshModeLabel()
    {
        LblMode.Text = CloudConnectionService.RequiresHttpPolling ? "HTTP 轮询（兼容）"
            : App.Cloud.IsWebSocketMode && !App.Cloud.IsFallbackPolling ? "WebSocket" : "HTTP 轮询";
    }

    /**底部中段刷新任务状态*/
    private void RefreshTaskLabel()
    {
        var tasks = App.Tasks;
        if (tasks == null) return;
        /**状态未变不重复刷新界面*/
        var current = tasks.CurrentJob;
        var (text, color) = tasks.IsBlocked ? ("异常", "#EF4444")
            : current != null ? (current.StageText, current.IsRetryDelay ? "#B45309" : "#2D6CDF")
            : tasks.IsPaused ? ("已暂停", "#B45309")
            : tasks.PendingCount > 0 ? ($"待打印 {tasks.PendingCount}", "#2D6CDF")
            : ("空闲", "#646A73");
        if (LblTask.Text != text)
        {
            LblTask.Text = text;
            LblTask.Foreground = BrushCache.Get(color);
        }
    }

    private void UpdatePrinterStatus()
    {
        var bound = App.Printer?.BoundPrinter;
        int standby = App.Printer?.StandbyPrinters.Count ?? 0;
        LblPrinter.Text = bound == null
            ? "打印机：未绑定"
            : standby == 0 ? $"打印机：{bound.PrinterName}" : $"打印机：{bound.PrinterName}（备用 {standby} 台）";
    }

    /**从托盘恢复窗口并激活*/
    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        EnsureOnScreen();   /**坐标失效时拉回可见区域*/
        Activate();
    }

    /**窗口落在屏外时拉回主屏居中*/
    private void EnsureOnScreen()
    {
        try
        {
            if (double.IsNaN(Left) || double.IsNaN(Top)) return;
            if (IsWindowRectVisible(Left, Top, ActualWidth > 0 ? ActualWidth : Width, Height)) return;

            Log.Warn("UI", $"窗口当前坐标 ({Left},{Top}) 不可见，已拉回主屏居中");
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Left = double.NaN; Top = double.NaN;
        }
        catch { }
    }

    /**标记真实退出并关闭窗口*/
    public void ExitApplication()
    {
        App.RealExit = true;
        Close();
    }

    /**退出时异步播放警告音*/
    private static void PlayExitWarningSound()
    {
        try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
    }

    /**统一气泡入口，优先应用图标*/
    private void ShowAppBalloon(string title, string message)
    {
        try
        {
            if (_trayIcon != null)
                TrayIcon.ShowBalloonTip(title, message, _trayIcon, false);
            else
                TrayIcon.ShowBalloonTip(title, message, BalloonIcon.Info);
        }
        catch { }
    }

    /**有任务才呼吸，幂等启停防句柄泄漏*/
    private void UpdateTrayBreathing()
    {
        if (_exiting) return;
        bool busy = App.Tasks != null && (App.Tasks.CurrentTask != null || App.Tasks.PendingCount > 0);
        if (busy) StartTrayBreathing(); else StopTrayBreathing();
    }

    private void StartTrayBreathing()
    {
        if (_breathTimer != null) return; /**已在呼吸则直接返回*/
        BuildBreathFrames();
        if (_breathFrames.Count == 0) return; /**无图标则放弃呼吸*/
        _breathTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        _breathTimer.Tick += (_, _) =>
        {
            if (_breathFrames.Count == 0) { StopTrayBreathing(); return; }
            _breathIndex = (_breathIndex + 1) % _breathFrames.Count;
            try { TrayIcon.Icon = _breathFrames[_breathIndex]; } catch { }
        };
        _breathTimer.Start();
    }

    private void StopTrayBreathing()
    {
        _breathTimer?.Stop();
        _breathTimer = null;
        if (_trayIcon != null)
        {
            try { TrayIcon.Icon = _trayIcon; } catch { }
        }
        foreach (var f in _breathFrames)
        {
            try { f.Dispose(); } catch { }
        }
        _breathFrames.Clear();
        _breathIndex = 0;
    }

    /**生成透明度渐变的呼吸帧*/
    private void BuildBreathFrames()
    {
        foreach (var f in _breathFrames) { try { f.Dispose(); } catch { } }
        _breathFrames.Clear();
        if (_trayIcon == null) return;

        using var src = _trayIcon.ToBitmap();
        double[] alphas = { 1.0, 0.85, 0.70, 0.55, 0.40, 0.55, 0.70, 0.85 };
        foreach (double a in alphas)
        {
            try
            {
                var bmp = new System.Drawing.Bitmap(src.Width, src.Height);
                using var g = System.Drawing.Graphics.FromImage(bmp);
                var cm = new System.Drawing.Imaging.ColorMatrix(new float[][]
                {
                    new float[] { 1, 0, 0, 0, 0 },
                    new float[] { 0, 1, 0, 0, 0 },
                    new float[] { 0, 0, 1, 0, 0 },
                    new float[] { 0, 0, 0, (float)a, 0 },
                    new float[] { 0, 0, 0, 0, 1 }
                });
                using var ia = new System.Drawing.Imaging.ImageAttributes();
                ia.SetColorMatrix(cm);
                g.DrawImage(src, new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height),
                    0, 0, bmp.Width, bmp.Height, System.Drawing.GraphicsUnit.Pixel, ia);

                /**克隆图标并销毁临时句柄防泄漏*/
                IntPtr hicon = bmp.GetHicon();
                try
                {
                    using var tmp = System.Drawing.Icon.FromHandle(hicon);
                    _breathFrames.Add((System.Drawing.Icon)tmp.Clone());
                }
                finally
                {
                    DestroyIcon(hicon);
                }
            }
            catch { /**单帧失败跳过*/ }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /**提示音最多每1.5秒一次*/
    private DateTime _lastTaskSoundUtc = DateTime.MinValue;

    /**新任务弹窗提醒并节流提示音*/
    private void ShowTaskReceivedToast(CloudPrintTask task)
    {
        try
        {
            /**节流提示音，避免连响*/
            if ((DateTime.UtcNow - _lastTaskSoundUtc).TotalSeconds > 1.5)
            {
                _lastTaskSoundUtc = DateTime.UtcNow;
                try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
            }
            TaskToastWindow.ShowToast(task, () =>
            {
                ShowFromTray();
                NavigateTo("queue");   /**跳转任务队列页*/
            });
        }
        catch { }
    }

    /**按告警类型决定弹窗或气泡*/
    public void NotifyAlert(string key, string title, string message)
    {
        switch (key)
        {
            case "tokenInvalid":
            case "signatureFail":
                ShowAppBalloon(title, message);
                MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Error);
                break;
            case "queueBlocked":
                /**队列阻塞必须弹窗提醒*/
                ShowAppBalloon(title, message);
                MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Error);
                break;
            default:
                ShowAppBalloon(title, message);
                break;
        }
    }

    /**从内嵌ico设置窗口与托盘图标*/
    private void ApplyApplicationIcon()
    {
        try
        {
            /**优先内嵌ico，单帧会致任务栏图标失效*/
            var resource = Application.GetResourceStream(
                new Uri("pack://application:,,,/Resources/app.ico", UriKind.Absolute));
            if (resource != null)
            {
                using (resource.Stream)
                {
                    var ms = new MemoryStream();
                    resource.Stream.CopyTo(ms);

                    /**按系统DPI生成清晰托盘图标*/
                    _iconPng = DecodeLargestIconPng(ms.ToArray());
                    if (_iconPng != null)
                    {
                        _trayIcon = CreateSizedIcon(_iconPng, GetTrayIconPx());
                        TrayIcon.Icon = _trayIcon;
                    }
                }

                /**取最大帧作窗口图标保证缩放质量*/
                var decoder = new IconBitmapDecoder(
                    new Uri("pack://application:,,,/Resources/app.ico", UriKind.Absolute),
                    BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var best = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
                best.Freeze();
                Icon = best;
                return;
            }
        }
        catch { }

        /**回退方案：提取EXE图标*/
        try
        {
            string? exePath = RuntimeCompat.ProcessPath;
            _trayIcon = string.IsNullOrEmpty(exePath)
                ? null
                : System.Drawing.Icon.ExtractAssociatedIcon(exePath);

            if (_trayIcon != null)
            {
                /**托盘使用原生Icon最稳定*/
                TrayIcon.Icon = _trayIcon;

                /**窗口图标由HICON转换*/
                var source = Imaging.CreateBitmapSourceFromHIcon(
                    _trayIcon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                Icon = source;
            }
        }
        catch
        {
            /**再失败则回退内嵌ICO统一图标*/
            try
            {
                var iconStream = Application.GetResourceStream(
                    new Uri("pack://application:,,,/Resources/app.ico", UriKind.Absolute));
                if (iconStream != null)
                {
                    _trayIcon = new System.Drawing.Icon(iconStream.Stream);
                    TrayIcon.Icon = _trayIcon;
                }
            }
            catch { }
            try
            {
                Icon = new BitmapImage(new Uri("pack://application:,,,/Resources/app.ico", UriKind.Absolute));
            }
            catch { }
        }
    }

    /**任务栏原生图标消息*/

    private const int WM_SETICON = 0x0080;
    private const int ICON_SMALL = 0;   /**小图标：标准DPI任务栏与标题栏*/
    private const int ICON_BIG = 1;     /**大图标：高DPI任务栏与AltTab*/

    /**任务栏小图标，取自内嵌ico*/
    private System.Drawing.Icon? _iconSmall;
    /**任务栏大图标，取自内嵌ico*/
    private System.Drawing.Icon? _iconBig;
    /**最高分辨率图标PNG缓存*/
    private byte[]? _iconPng;
    private int _iconSmallPx;
    private int _iconBigPx;
    private const int WM_DPICHANGED = 0x02E0;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    /**句柄创建后设置原生任务栏图标*/
    private void ApplyNativeWindowIcons(IntPtr hwnd)
    {
        try { ApplyNativeWindowIcons(hwnd, System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX); }
        catch { }
    }

    /**按窗口DPI缩放原生图标*/
    private void ApplyNativeWindowIcons(IntPtr hwnd, double scale)
    {
        try
        {
            if (_iconPng == null) return;
            int smallPx = Math.Max(16, (int)Math.Round(16 * scale));
            int bigPx = Math.Max(32, (int)Math.Round(32 * scale));
            if (_iconSmall == null || _iconBig == null || _iconSmallPx != smallPx || _iconBigPx != bigPx)
            {
                var small = CreateSizedIcon(_iconPng, smallPx);
                var big = CreateSizedIcon(_iconPng, bigPx);
                var oldSmall = _iconSmall;
                var oldBig = _iconBig;
                _iconSmall = small;
                _iconBig = big;
                _iconSmallPx = smallPx;
                _iconBigPx = bigPx;
                oldSmall?.Dispose();
                oldBig?.Dispose();
            }
            if (_iconSmall != null)
                SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, _iconSmall.Handle);
            if (_iconBig != null)
                SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_BIG, _iconBig.Handle);
        }
        catch { }
    }

    /**提取图标最高分辨率帧为PNG*/
    private static byte[]? DecodeLargestIconPng(byte[] icoBytes)
    {
        try
        {
            using var stream = new MemoryStream(icoBytes);
            var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var best = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(best));
            using var png = new MemoryStream();
            encoder.Save(png);
            return png.ToArray();
        }
        catch { return null; }
    }

    /**按目标像素生成清晰图标*/
    private static System.Drawing.Icon CreateSizedIcon(byte[] pngBytes, int size)
    {
        using var stream = new MemoryStream(pngBytes);
        using var master = new System.Drawing.Bitmap(stream);
        using var bmp = new System.Drawing.Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.Clear(System.Drawing.Color.Transparent);
            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
            g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            g.DrawImage(master, new System.Drawing.Rectangle(0, 0, size, size));
        }
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = System.Drawing.Icon.FromHandle(hIcon);
            return (System.Drawing.Icon)tmp.Clone();
        }
        finally { DestroyIcon(hIcon); }
    }

    /**获取系统托盘图标目标像素*/
    private static int GetTrayIconPx()
    {
        try
        {
            using var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero);
            return Math.Max(16, (int)Math.Round(16 * g.DpiX / 96.0));
        }
        catch { return 16; }
    }

    /**退出时先让界面消失再由后台收尾*/
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (App.RealExit)
        {
            if (_exiting) return;   /**收尾阶段再次关闭直接放行*/
            _exiting = true;
            e.Cancel = true;        /**取消本次关闭，待后台收尾后关闭*/

            App.ExitStep("保存窗口位置", SaveWindowState);
            App.ExitStep("停止窗口定时器", () => _wsTimer?.Dispose());
            App.ExitStep("停止上报定时器", () => _outboxTimer?.Dispose());
            App.ExitStep("停止托盘动画", StopTrayBreathing);
            App.ExitStep("隐藏托盘", () => TrayIcon.Visibility = Visibility.Collapsed);
            App.ExitStep("隐藏窗口", Hide);
            App.ExitStep("释放托盘", () => TrayIcon.Dispose());
            App.ExitStep("释放托盘图标", () => _trayIcon?.Dispose());
            App.ExitStep("释放小图标", () => _iconSmall?.Dispose());
            App.ExitStep("释放大图标", () => _iconBig?.Dispose());
            App.BeginShutdown(() => Application.Current.Shutdown());
            return;
        }

        SaveWindowState();
        /**关闭仅隐藏到托盘，退出走菜单*/
        e.Cancel = true;
        Hide();
        /**到托盘提示仅首次显示*/
        if (!_trayHintShown)
        {
            _trayHintShown = true;
            ShowAppBalloon("云打印客户端", "客户端已最小化到托盘，将继续接收云打印任务。");
        }
    }
    private bool _trayHintShown;

    /**是否已进入退出收尾*/
    private bool _exiting;

    /**托盘菜单事件*/

    private void TrayIcon_TrayLeftMouseDoubleClick(object sender, RoutedEventArgs e) => ShowFromTray();
    private void MiOpen_Click(object sender, RoutedEventArgs e) => ShowFromTray();
    private void MiRestart_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "确定重启客户端吗？", "云打印客户端", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            App.RequestGracefulRestart();   /**优雅收尾后再启动新进程*/
    }
    private void MiLog_Click(object sender, RoutedEventArgs e) { ShowFromTray(); NavigateTo("log"); }
    private void MiQueue_Click(object sender, RoutedEventArgs e) { ShowFromTray(); NavigateTo("queue"); }
    private void MiHelp_Click(object sender, RoutedEventArgs e) { ShowFromTray(); NavigateTo("help"); }
    private bool _testPageInFlight;
    private async void MiTest_Click(object sender, RoutedEventArgs e)
    {
        /**标志位防连点重复打印测试页*/
        if (_testPageInFlight) return;
        _testPageInFlight = true;
        try
        {
            var result = await App.Print.PrintTestPageAsync();
            ShowAppBalloon("云打印客户端", result.Status == "success"
                ? $"测试页已提交到 {result.PrinterName}"
                : $"测试页打印失败：{result.ErrorMsg}");
        }
        catch (Exception ex)
        {
            Log.Warn("UI", $"托盘测试页打印失败：{ex.Message}");
            ShowAppBalloon("云打印客户端", $"测试页打印失败: {ex.Message}");
        }
        finally { _testPageInFlight = false; }
    }
    /**退出菜单需二次确认*/
    private void MiExit_Click(object sender, RoutedEventArgs e)
    {
        PlayExitWarningSound();   /**确认前即播放提示音*/
        var result = MessageBox.Show(this,
            "确定要退出云打印客户端吗？\n退出后客户端将无法接收云打印任务。",
            "退出确认",
            MessageBoxButton.OKCancel, MessageBoxImage.Question,
            MessageBoxResult.Cancel);   /**默认焦点在取消防误退*/
        if (result != MessageBoxResult.OK) return;
        ExitApplication();
    }

    private void ChkAutoStart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            AutoStartService.SetEnabled(ChkAutoStart.IsChecked == true);
            App.Config.Config.AutoStart = ChkAutoStart.IsChecked == true;
            App.Config.Save(raiseSavedEvent: false);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"设置开机自启失败：{ex.Message}", "云打印客户端", MessageBoxButton.OK, MessageBoxImage.Warning);
            ChkAutoStart.IsChecked = AutoStartService.IsEnabled();
        }
    }

    /**页面按需创建节省内存*/

    /**已创建页面缓存，未访问为空*/
    private readonly UserControl?[] _pages = new UserControl?[7];

    /**首次访问时才创建页面实例*/
    private void EnsurePageCreated(int index)
    {
        if (index < 0 || index >= MainTabs.Items.Count) return;
        if (_pages[index] != null) return;
        if (MainTabs.Items[index] is not System.Windows.Controls.TabItem item) return;

        UserControl page = (item.Tag as string) switch
        {
            "cloud" => new CloudConfigPage(),
            "printer" => new PrinterManagePage(),
            "param" => new PrintParamPage(),
            "queue" => new TaskQueuePage(),
            "log" => new LogViewPage(),
            "help" => new HelpPage(),
            "about" => new AboutPage(),
            _ => new CloudConfigPage()
        };
        _pages[index] = page;
        item.Content = page;
        Log.Debug("UI", $"已按需创建页面：{item.Header}");
    }

    /**强制升级需提前创建关于页*/
    private AboutPage EnsureAboutPage()
    {
        for (int i = 0; i < MainTabs.Items.Count; i++)
        {
            if (MainTabs.Items[i] is System.Windows.Controls.TabItem { Tag: "about" })
            {
                EnsurePageCreated(i);
                if (_pages[i] is AboutPage page) return page;
            }
        }
        /**兜底返回临时实例，不写入缓存*/
        return new AboutPage();
    }

    private void MainTabs_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        EnsurePageCreated(MainTabs.SelectedIndex);
        SaveWindowStateDebounced();
    }

    /**窗口状态记忆*/

    private void RestoreWindowState()
    {
        var ws = App.Config.Config.WindowState;

        /**尺寸低于下限视为无效*/
        bool sizeValid = ws.Width >= 760 && ws.Height >= 520;

        /**多显示器变更后校验窗口仍可见*/
        bool positionValid = sizeValid && IsWindowRectVisible(ws.Left, ws.Top, ws.Width, ws.Height);

        if (sizeValid && positionValid)
        {
            Left = ws.Left; Top = ws.Top; Width = ws.Width; Height = ws.Height;
            if (ws.SelectedTab >= 0 && ws.SelectedTab < MainTabs.Items.Count)
                MainTabs.SelectedIndex = ws.SelectedTab;
        }
        else if (sizeValid)
        {
            /**坐标失效时沿用尺寸并居中主屏*/
            Log.Warn("UI", $"保存的窗口坐标 ({ws.Left},{ws.Top}) 已不在任何显示器可见区域内，已回退为居中显示");
            Width = ws.Width; Height = ws.Height;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Left = double.NaN; Top = double.NaN;
            if (ws.SelectedTab >= 0 && ws.SelectedTab < MainTabs.Items.Count)
                MainTabs.SelectedIndex = ws.SelectedTab;
        }
        else
        {
            Width = 960; Height = 660;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Left = double.NaN; Top = double.NaN;
        }
    }

    /**判断窗口是否与虚拟屏足够重叠*/
    private static bool IsWindowRectVisible(double left, double top, double width, double height)
    {
        /**至少露出120×40可操作区域*/
        const double MinVisibleW = 120;
        const double MinVisibleH = 40;

        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vRight = vLeft + SystemParameters.VirtualScreenWidth;
        double vBottom = vTop + SystemParameters.VirtualScreenHeight;

        double overlapW = Math.Min(left + width, vRight) - Math.Max(left, vLeft);
        double overlapH = Math.Min(top + height, vBottom) - Math.Max(top, vTop);

        return overlapW >= MinVisibleW && overlapH >= MinVisibleH;
    }

    private void SaveWindowStateDebounced()
    {
        if (_exiting) return;
        if (_wsTimer == null)
            _wsTimer = new System.Threading.Timer(_ => App.RunOnUi(SaveWindowState), null, 1000, Timeout.Infinite);
        else
            _wsTimer.Change(1000, Timeout.Infinite);
    }

    private void SaveWindowState()
    {
        if (App.Config?.Config == null) return;
        try
        {
            if (WindowState != WindowState.Minimized && Width >= 760 && Height >= 520)
            {
                var ws = App.Config.Config.WindowState;
                ws.Left = (int)Left; ws.Top = (int)Top; ws.Width = (int)Width; ws.Height = (int)Height;
                ws.SelectedTab = MainTabs.SelectedIndex;
                App.Config.Save(raiseSavedEvent: false);
            }
        }
        catch { }
    }

    /**每5秒刷新积压，超100条告警一次*/
    private void StartOutboxIndicator()
    {
        _outboxTimer = new System.Threading.Timer(_ => App.RunOnUi(() =>
        {
            try
            {
                int pending = App.Report?.PendingCount ?? 0;
                /**数量未变不重设角标*/
                if (pending == _lastOutboxPending) return;
                _lastOutboxPending = pending;
                if (pending > 0)
                {
                    LblOutbox.Text = $"积压 {pending}";
                    LblOutbox.Foreground = BrushCache.Get("#FFFFFF");
                    BacklogBadge.Background = BrushCache.Get("#F59E0B");
                    BtnBacklog.ToolTip = $"有 {pending} 条上报事件待投递（已持久化），点击查看积压详情并可清理";
                }
                else
                {
                    LblOutbox.Text = "上报正常";
                    LblOutbox.Foreground = BrushCache.Get("#646A73");
                    BacklogBadge.Background = BrushCache.Get("#F2F3F5");
                    BtnBacklog.ToolTip = "上报正常（无积压）";
                }
                /**自愈：解除阻塞后刷新状态*/
                RefreshTaskLabel();

                if (pending > 100 && !_outboxWarned)
                {
                    _outboxWarned = true;
                    ShowAppBalloon("事件上报积压",
                        $"已有 {pending} 条事件待投递（已持久化，不会丢失）。请检查云服务连接与 Token 是否正常。");
                }
                else if (pending < 20)
                {
                    _outboxWarned = false;
                }
            }
            catch { }
        }), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }
    private System.Threading.Timer? _outboxTimer;
    private bool _outboxWarned;
    /**上次积压数，负一表示未刷新*/
    private int _lastOutboxPending = -1;

    /**积压详情窗口单例，关闭即清除*/
    private OutboxWindow? _outboxWindow;

    private void BtnBacklog_Click(object sender, RoutedEventArgs e)
    {
        if (_outboxWindow != null)
        {
            _outboxWindow.Activate();
            return;
        }
        _outboxWindow = new OutboxWindow { Owner = this };
        _outboxWindow.Closed += (_, _) => _outboxWindow = null;
        _outboxWindow.Show();
    }

}

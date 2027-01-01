using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CloudPrintClient.Models;
using CloudPrintClient.Services;
using Microsoft.Win32;
using Application = System.Windows.Application;

namespace CloudPrintClient.UI.Pages;

/**云服务器配置页面*/
public partial class CloudConfigPage : System.Windows.Controls.UserControl
{
    private bool _loading = true; /**加载时抑制事件*/
    private bool _syncingToken;   /**同步令牌时不保存*/

    private int _editVersion;
    private Models.AppConfig? _loadedConfig;
    private bool _hasIncompleteEdits;

    public CloudConfigPage() => InitializeComponent();

    private void CloudConfigPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_hasIncompleteEdits || !ReferenceEquals(_loadedConfig, App.Config.Config)) LoadFromConfig();
        else
        {
            string level = App.Config.Config.LogLevel;
            _loading = true;
            try { CmbLogLevel.SelectedItem = CmbLogLevel.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Content, level)); }
            finally { _loading = false; }
        }
        ValidateAll();
    }

    private void CloudConfigPage_Unloaded(object sender, RoutedEventArgs e)
    {
        /**离开时清除明文*/
        _syncingToken = true;
        try
        {
            TxtTokenPlain.Clear();
            TxtTokenPlain.Visibility = Visibility.Collapsed;
            TxtToken.Visibility = Visibility.Visible;
            BtnToggleToken.Content = "显示";
        }
        finally { _syncingToken = false; }
    }

    private void Page_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.S || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        BtnSave.Focus();
        BtnSave_Click(BtnSave, e);
    }

    private void Hotkey_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading || string.IsNullOrWhiteSpace(TxtHotkey.Text)) return;
        App.Config.Config.Hotkey = TxtHotkey.Text.Trim();
        App.Config.SaveDebounced();
    }

    private void OnFieldChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _syncingToken) return;
        _editVersion++;
        LblToolbarStatus.Visibility = Visibility.Collapsed;
        if (sender == TxtServer && HintServer.Visibility == Visibility.Visible) ValidateServer();
        if (sender == TxtProxyAddr && HintProxyAddr.Visibility == Visibility.Visible) ValidateProxy();
        if (sender == TxtToken) ValidateToken();
        if (!CanApply(focusError: false)) return;
        SaveToConfig();
        App.Config.SaveDebounced();
    }

    private void CmbMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UpdateMode();
        OnFieldChanged(sender, e);
    }

    private bool IsIntranetDeployment => CmbDeployment.SelectedIndex == 1;
    private string SelectedDeploymentMode => IsIntranetDeployment
        ? CloudServerConfig.DeploymentIntranet : CloudServerConfig.DeploymentPublic;

    private void CmbDeployment_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UpdateDeploymentUi();
        ValidateServer();
        OnFieldChanged(sender, e);
    }

    private void UpdateDeploymentUi()
    {
        bool intranet = IsIntranetDeployment;
        DeploymentHint.Text = intranet
            ? "HTTP/WS 仅限可信内网，HTTPS/WSS 仍严格校验证书。"
            : "仅允许 HTTPS/WSS，严格校验服务器证书。";
        LblOrigins.Text = intranet ? "额外下载源（可选）" : "额外 HTTPS 下载源（可选）";
        TxtOrigins.ToolTip = intranet
            ? "例如 http://files.intranet:8080 或 https://files.example.com，不含路径"
            : "例如 https://files.example.com:8443，不含路径";
    }

    private void UpdateMode()
    {
        NumPoll.IsEnabled = CmbMode.SelectedIndex == 1;
        ModeHint.Text = CloudConnectionService.RequiresHttpPolling
            ? "此系统使用 HTTP 轮询，请确认服务端已启用 /api/client/poll。"
            : NumPoll.IsEnabled ? "按设置的间隔向云端查询新任务。" : "保持长连接，实时接收云端任务。";
    }

    private void LoadFromConfig()
    {
        _loading = true;
        try
        {
            _loadedConfig = App.Config.Config;
            _hasIncompleteEdits = false;
            SaveHint.Text = "停止输入 2 秒后自动保存";
            var cfg = App.Config.Config.CloudServerConfig;
            TxtServer.Text = cfg.ServerAddr;
            NumPort.Value = RuntimeCompat.Clamp(cfg.Port, 1, 65535);
            CmbDeployment.SelectedIndex = cfg.IsIntranetDeployment ? 1 : 0;
            UpdateDeploymentUi();
            TxtTokenPlain.Visibility = Visibility.Collapsed;
            TxtToken.Visibility = Visibility.Visible;
            TxtTokenPlain.Clear();
            BtnToggleToken.Content = "显示";
            TxtToken.Password = cfg.Token;
            /**下载鉴权配置*/
            TxtDownloadAuth.Password = cfg.DownloadAuthHeader;
            TxtOrigins.Text = string.Join(", ", cfg.DownloadAllowedOrigins ?? Array.Empty<string>());
            ValidateDownloadOrigins();
            CmbMode.IsEnabled = !CloudConnectionService.RequiresHttpPolling;
            CmbMode.SelectedIndex = CloudConnectionService.RequiresHttpPolling || string.Equals(cfg.ConnectMode, "HttpPolling", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            UpdateMode();
            NumPoll.Value = RuntimeCompat.Clamp(cfg.PollInterval / 1000, 1, 3600);
            ChkProxy.IsChecked = cfg.ProxyConfig.Enabled;
            TxtProxyAddr.Text = cfg.ProxyConfig.Address;
            NumProxyPort.Value = RuntimeCompat.Clamp(cfg.ProxyConfig.Port, 0, 65535);
            TxtProxyUser.Text = cfg.ProxyConfig.Username;
            TxtProxyPass.Password = cfg.ProxyConfig.Password;
            /**客户端行为设置*/
            TxtHotkey.Text = App.Config.Config.Hotkey;
            var levels = new[] { "Debug", "Info", "Warn", "Error" };
            CmbLogLevel.SelectedIndex = Array.IndexOf(levels, App.Config.Config.LogLevel);
            if (CmbLogLevel.SelectedIndex < 0) CmbLogLevel.SelectedIndex = 1;

            /**同步日志输出级别*/
            Log.SetLevel(App.Config.Config.LogLevel);
        }
        finally
        {
            /**确保复位加载标记*/
            _loading = false;
        }
    }

    private void SaveToConfig()
    {
        var previous = App.Config.Config.CloudServerConfig;
        var cfg = new Models.CloudServerConfig { ConnectMode = previous.ConnectMode };
        cfg.DeploymentMode = SelectedDeploymentMode;
        if (!string.IsNullOrWhiteSpace(TxtServer.Text)) cfg.ServerAddr = TxtServer.Text.Trim();
        cfg.Port = (int)NumPort.Value;
        if (!string.IsNullOrWhiteSpace(previous.ServerAddr) &&
            !string.Equals(previous.HttpBaseUrl, cfg.HttpBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            _syncingToken = true;
            try { TxtToken.Clear(); TxtTokenPlain.Clear(); TxtDownloadAuth.Clear(); TxtOrigins.Clear(); }
            finally { _syncingToken = false; }
            Notice.Show(LblToolbarStatus, "服务器源已变更，请重新填写 Token 和下载授权。");
        }
        cfg.Token = TxtToken.Password;
        cfg.DownloadAuthHeader = TxtDownloadAuth.Password.Trim();
        cfg.DownloadAllowedOrigins = DownloadOrigins();
        if (!CloudConnectionService.RequiresHttpPolling)
            cfg.ConnectMode = CmbMode.SelectedIndex == 1 ? "HttpPolling" : "WebSocket";
        cfg.PollInterval = (int)NumPoll.Value * 1000;
        cfg.ProxyConfig.Enabled = ChkProxy.IsChecked == true;
        cfg.ProxyConfig.Address = TxtProxyAddr.Text.Trim();
        cfg.ProxyConfig.Port = (int)NumProxyPort.Value;
        cfg.ProxyConfig.Username = TxtProxyUser.Text.Trim();
        cfg.ProxyConfig.Password = TxtProxyPass.Password;
        App.Config.Config.CloudServerConfig = cfg;
        /**保存热键配置*/
        if (!string.IsNullOrWhiteSpace(TxtHotkey.Text)) App.Config.Config.Hotkey = TxtHotkey.Text.Trim();
    }

    /**运行时切换日志级别*/
    private void CmbLogLevel_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loading) return;
        string level = ((CmbLogLevel.SelectedItem as ComboBoxItem)?.Content as string)?.Trim() ?? "Info";
        if (string.IsNullOrEmpty(level)) level = "Info";
        App.Config.Config.LogLevel = level;
        Log.SetLevel(level);
        /**立即保存不触发重连*/
        App.Config.Save(raiseSavedEvent: false);
        /**记录回读日志级别*/
        Log.Info("Config", $"日志级别已切换为 {level}（运行时生效，组件回读={Log.GetLevel()}）");
    }

    private void ChkProxy_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        /**补全默认代理端口*/
        if (ChkProxy.IsChecked == true && !(NumProxyPort.Value > 0)) NumProxyPort.Value = 8080;
        ValidateProxy();
        OnFieldChanged(sender, e);
        if (ChkProxy.IsChecked == true)
        {
            PanelProxyFields.UpdateLayout();
            PanelProxyFields.BringIntoView();
            TxtProxyAddr.Focus();
        }
    }

    private string[] DownloadOrigins() => TxtOrigins.Text.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(v => v.Trim().TrimEnd('/')).Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private void BtnToggleToken_Click(object sender, RoutedEventArgs e)
    {
        bool show = TxtTokenPlain.Visibility != Visibility.Visible;
        _syncingToken = true;   /**同步回写不保存*/
        try
        {
            if (show)
            {
                TxtTokenPlain.Text = TxtToken.Password;
                TxtToken.Visibility = Visibility.Collapsed;
                TxtTokenPlain.Visibility = Visibility.Visible;
            }
            else
            {
                TxtTokenPlain.Clear();
                TxtTokenPlain.Visibility = Visibility.Collapsed;
                TxtToken.Visibility = Visibility.Visible;
            }
        }
        finally { _syncingToken = false; }

        BtnToggleToken.Content = show ? "隐藏" : "显示";

        /**焦点移到可见输入框*/
        if (show)
        {
            TxtTokenPlain.Focus();
            TxtTokenPlain.CaretIndex = TxtTokenPlain.Text.Length;
        }
        else
        {
            TxtToken.Focus();
        }
    }

    /**明文同步回掩码框*/
    private void TxtTokenPlain_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingToken || _loading) return;
        if (TxtToken.Password != TxtTokenPlain.Text) TxtToken.Password = TxtTokenPlain.Text;
    }

    /**输入校验*/

    private static Brush? _errorBrush, _hintBrush;
    private static Brush ErrorBrush => _errorBrush ??= (Brush?)Application.Current?.TryFindResource("StatusRedBrush")
        ?? BrushCache.Get("#EF4444");
    private static Brush HintBrush => _hintBrush ??= (Brush?)Application.Current?.TryFindResource("TextSecondaryBrush")
        ?? BrushCache.Get("#8F959E");

    private static bool IsValidPort(double v) => !double.IsNaN(v) && v >= 1 && v <= 65535 && v == Math.Floor(v);

    /**设置字段校验状态*/
    private static void SetFieldError(Control input, TextBlock hint, string? error, Control? mirror = null)
    {
        bool bad = !string.IsNullOrEmpty(error);
        Apply(input);
        if (mirror != null) Apply(mirror);
        void Apply(Control c)
        {
            if (bad) c.BorderBrush = ErrorBrush;
            else c.ClearValue(Control.BorderBrushProperty);
        }

        string text = bad ? error! : hint.Tag as string ?? "";
        hint.Text = text;
        hint.Foreground = bad ? ErrorBrush : HintBrush;
        hint.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string? AddressError(string address, bool proxy, bool allowInsecure)
    {
        string host = address.Trim();
        if (host.Length == 0) return proxy ? "请填写代理服务器地址" : "请填写服务器地址";
        if (!proxy)
        {
            bool hasScheme = System.Text.RegularExpressions.Regex.IsMatch(host, @"^(https?|wss?)://",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (host.Contains("://", StringComparison.Ordinal) && !hasScheme)
                return "配置错误：仅支持 http/https/ws/wss 协议";
            if (!allowInsecure && !(host.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                                    host.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)))
                return "协议不匹配：公网部署要求 https:// 或 wss:// 开头的服务器地址";
            host = System.Text.RegularExpressions.Regex.Replace(host, @"^(https?|wss?)://", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase).TrimEnd('/');
        }
        if (host.StartsWith("[") && host.EndsWith("]") && Uri.CheckHostName(host) == UriHostNameType.IPv6)
            return null;
        if (host.Contains(":")) return "配置错误：端口请单独填写，IPv6 地址请用方括号包裹";
        return Uri.CheckHostName(host) == UriHostNameType.Unknown ? "配置错误：请填写 IP 或域名，不要包含路径或空格" : null;
    }

    private void ValidateServer() => SetFieldError(TxtServer, HintServer, AddressError(TxtServer.Text, false, IsIntranetDeployment));

    private void ValidatePort() => SetFieldError(NumPort, HintPort, IsValidPort(NumPort.Value) ? null : "端口范围为 1-65535");

    private void ValidateToken() => SetFieldError(TxtToken, HintToken,
        TxtToken.Password.Length == 0 ? "Token 为空，服务端开启鉴权时将无法连接" : null, TxtTokenPlain);

    private void ValidateProxy()
    {
        if (ChkProxy.IsChecked != true)
        {
            /**代理未启用不校验*/
            SetFieldError(TxtProxyAddr, HintProxyAddr, null);
            SetFieldError(NumProxyPort, HintProxyPort, null);
            return;
        }
        SetFieldError(TxtProxyAddr, HintProxyAddr,
            AddressError(TxtProxyAddr.Text, true, false));
        SetFieldError(NumProxyPort, HintProxyPort, IsValidPort(NumProxyPort.Value) ? null : "端口范围为 1-65535");
    }

    private void ValidateAll()
    {
        ValidateServer();
        ValidatePort();
        ValidateToken();
        ValidateProxy();
    }

    private bool ValidateDownloadOrigins()
    {
        bool intranet = IsIntranetDeployment;
        bool valid = DownloadOrigins().All(o => OriginPolicy.IsOrigin(o, intranet));
        CertHint.Foreground = valid ? HintBrush : ErrorBrush;
        CertHint.Text = valid
            ? (intranet ? "支持 HTTP/HTTPS。只向同源地址发送凭据。"
                        : "只向同源 HTTPS 地址发送凭据，所有来源均需可信证书。")
            : (intranet ? "请填写完整的 HTTP/HTTPS 源，不含路径、凭据和通配符。"
                        : "请填写完整的 HTTPS 源，不含路径、凭据和通配符。");
        return valid;
    }

    /**校验后写入运行配置*/
    private bool CanApply(bool focusError = true)
    {
        bool intranet = IsIntranetDeployment;
        bool invalidOrigin = !ValidateDownloadOrigins();
        bool proxy = ChkProxy.IsChecked == true;
        Control? invalid = AddressError(TxtServer.Text, false, intranet) != null ? TxtServer
            : invalidOrigin ? TxtOrigins
            : !IsValidPort(NumPort.Value) ? NumPort
            : proxy && AddressError(TxtProxyAddr.Text, true, false) != null ? TxtProxyAddr
            : proxy && !IsValidPort(NumProxyPort.Value) ? NumProxyPort : null;
        if (focusError) ValidateAll();
        _hasIncompleteEdits = invalid != null;
        SaveHint.Text = _hasIncompleteEdits ? "地址或端口不完整，连接配置未保存" : "停止输入 2 秒后自动保存";
        if (invalid == null) return true;
        if (focusError)
        {
            LblToolbarStatus.Visibility = Visibility.Collapsed;
            invalid.BringIntoView();
            invalid.Focus();
        }
        return false;
    }

    private void TxtServer_LostFocus(object sender, RoutedEventArgs e) { if (!_loading) ValidateServer(); }
    private void NumPort_LostFocus(object sender, RoutedEventArgs e) { if (!_loading) ValidatePort(); }
    private void TxtToken_LostFocus(object sender, RoutedEventArgs e) { if (!_loading) ValidateToken(); }
    private void TxtProxyAddr_LostFocus(object sender, RoutedEventArgs e) { if (!_loading) ValidateProxy(); }
    private void NumProxyPort_LostFocus(object sender, RoutedEventArgs e) { if (!_loading) ValidateProxy(); }

    /**快捷操作*/

    /**回车测试连接*/
    private void Field_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var button = sender == TxtProxyAddr || sender == NumProxyPort ? BtnTestProxy : BtnTest;
        if (!button.IsEnabled) return;
        button.Focus();
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    /**结果提示*/

    /**显示测试结果提示*/
    private void ShowTestResult(string headline, string detail, bool ok)
    {
        string firstLine = (detail ?? "").Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "";
        string text = !ok && !string.IsNullOrEmpty(firstLine)
            ? firstLine.Trim()
            : string.IsNullOrEmpty(firstLine) || firstLine.Trim() == headline ? headline : $"{headline}：{firstLine.Trim()}";
        Notice.Show(LblToolbarStatus, text, ok, seconds: 20);
        LblToolbarStatus.ToolTip = string.IsNullOrEmpty(detail) ? text : $"{headline}\n{detail}";
    }

    private async Task RunTestAsync(Button button, Func<Task<(bool Ok, string Detail)>> test, string success, string failure)
    {
        if (!button.IsEnabled || !CanApply()) return;
        int version = ++_editVersion;
        object original = button.Content;
        LblToolbarStatus.Visibility = Visibility.Collapsed;
        button.Content = "测试中…";
        try
        {
            await Busy.RunAsync(button, async () =>
            {
                var (ok, detail) = await test();
                if (version == _editVersion) ShowTestResult(ok ? success : failure, detail, ok);
            }, ex => { if (version == _editVersion) ShowTestResult(failure, ex.Message, false); });
        }
        finally { button.Content = original; }
    }

    /**测试代理连接*/
    private async void BtnTestProxy_Click(object sender, RoutedEventArgs e)
    {
        if (ChkProxy.IsChecked != true) return;
        await RunTestAsync(BtnTestProxy, () => App.Cloud.TestProxyAsync(
            TxtProxyAddr.Text.Trim(), (int)NumProxyPort.Value, TxtProxyUser.Text.Trim(), TxtProxyPass.Password),
            "代理测试通过", "代理测试失败");
    }

    private async void BtnTest_Click(object sender, RoutedEventArgs e)
    {
        await RunTestAsync(BtnTest, () => App.Cloud.TestConnectionAsync(
            TxtServer.Text.Trim(), (int)NumPort.Value, TxtToken.Password, SelectedDeploymentMode), "连接成功", "连接失败");
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (!CanApply()) return;
        try
        {
            SaveToConfig();
            App.Config.Save();
            Notice.Show(LblToolbarStatus, "配置已保存");
        }
        catch (Exception ex) { Dialogs.Error($"配置保存失败：{ex.Message}"); }
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        /**配置文件名含版本日期*/
        var dlg = new SaveFileDialog
        {
            Filter = "云打印客户端配置备份|*.cpcfg",
            FileName = $"云打印配置_v{UpdateService.CurrentVersion}_{DateTime.Now:yyyyMMdd_HHmm}.cpcfg"
        };
        if (dlg.ShowDialog(owner) != true) return;
        try
        {
            /**导出当前运行配置*/
            App.Config.Export(dlg.FileName);
            Notice.Show(LblToolbarStatus, "已导出配置，不含 Token、代理密码和下载鉴权头");
        }
        catch (Exception ex)
        {
            Dialogs.Error($"导出失败：{ex.Message}");
        }
    }

    private void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var dlg = new OpenFileDialog { Filter = "云打印客户端配置备份|*.cpcfg" };
        if (dlg.ShowDialog(owner) != true) return;
        if (!Dialogs.Confirm("导入将覆盖现有配置，包括打印参数和打印机绑定。导入后需重新填写 Token 等凭据。是否继续？",
                "导入配置", danger: true)) return;
        if (App.Config.Import(dlg.FileName, out string error))
        {
            LoadFromConfig();
            ValidateAll();
            _editVersion++;
            SettingsScroll.ScrollToTop();
            TxtToken.Focus();
            Notice.Show(LblToolbarStatus, "配置已导入，请重新填写 Token 等凭据", seconds: 8);
        }
        else
        {
            Dialogs.Error($"配置导入失败：{error}");
        }
    }
}

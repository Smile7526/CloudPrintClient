using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using CloudPrintClient.Models;
using CloudPrintClient.Utils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CloudPrintClient.Services;

public enum ConnState
{
    Disconnected,
    Connecting,
    Connected,    /**WebSocket长连接*/
    PollingMode,  /**WS降级轮询，恢复后切回*/
    Failed
}

/**WS断开原因细分*/
public static class DisconnectReason
{
    /**网络不可达或超时*/
    public const string Network = "network";
    /**服务端主动关闭连接*/
    public const string ServerClose = "serverClose";
    /**鉴权失败：握手401/403或1008*/
    public const string AuthRejected = "authRejected";
    /**对端重置TCP连接*/
    public const string PeerReset = "peerReset";
    /**心跳假死：连续3次无pong*/
    public const string HeartbeatTimeout = "heartbeatTimeout";
    /**程序退出主动断开*/
    public const string AppExit = "appExit";
}

/**连接失败分类，供测试连接与重连判断*/
public enum ConnectionFailureKind
{
    None,
    ProtocolMismatch,
    CertificateError,
    PortUnreachable,
    TokenInvalid,
    Timeout,
    Network,
    Configuration,
    Server
}

internal sealed record ConnectionFailureInfo(ConnectionFailureKind Kind, string Title, string Detail, bool Fatal);

/**云连接管理：WS优先并轮询降级*/
public class CloudConnectionService : IDisposable
{
    private static readonly int[] BackoffMs = { 2000, 5000, 10000, 15000, 20000, 30000 };
    private const int HeartbeatIntervalSec = 30;
    private const int MaxMissedPongs = 3;
    /**WS连续失败3次降级轮询*/
    private const int WsFallbackThreshold = 3;
    /**降级期间每60秒探测WS*/
    private const int WsProbeIntervalSec = 60;
    /**鉴权失败后每5分钟重试*/
    private const int AuthRetryIntervalSec = 300;
    /**WS建连超时15秒*/
    private const int WsConnectTimeoutSec = 15;
    /**WS发送超时15秒防持锁*/
    private const int WsSendTimeoutSec = 15;
    /**单条消息上限4MB防OOM*/
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    /**轮询退避上限60秒*/
    private const int PollBackoffCapMs = 60_000;

    private readonly ConfigService _config;
    private readonly object _stateLock = new();
    /**生命周期锁，防启停竞态*/
    private readonly object _lifecycleLock = new();
    /**旧HttpClient延迟释放*/
    private readonly List<HttpClient> _retiredHttpClients = new();

    private WebSocket? _ws;
    private bool _disposed;
    private NetworkAddressChangedEventHandler? _addressChanged;
    private NetworkAvailabilityChangedEventHandler? _availabilityChanged;

    // 只在生命周期锁内使用。取消令牌区分启动代次，socket 引用区分同一代内的多次重连。
    private bool Current(CancellationToken ct) => _running && !ct.IsCancellationRequested && _cts?.Token == ct;
    private bool CurrentPoll(CancellationToken ct) => _running && !ct.IsCancellationRequested && _pollCts?.Token == ct;
    private bool Owns(WebSocket ws, CancellationToken ct) => Current(ct) && ReferenceEquals(ws, _ws);

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _pollCts;
    private System.Threading.Timer? _wsProbeTimer;
    private HttpClient? _http;
    private readonly SemaphoreSlim _wsSendLock = new(1, 1);
    private int _backoffIndex;
    private CancellationTokenSource? _reconnectGate; /**网络恢复取消退避立即重连*/
    private bool _networkWasDown;
    private volatile bool _running;
    private bool _wsPongSinceLastPing;
    private int _missedPongs;
    private int _wsFailCount;          /**WS连续失败计数，成功清零*/
    private volatile bool _fallbackPolling; /**是否处于轮询降级模式*/
    private string _lastDisconnectReason = DisconnectReason.Network;
    /**轮询连续失败计数*/
    private int _pollFailStreak;
    /**鉴权失败标记，成功后复位*/
    private volatile bool _authFailed;
    /**Token失效每轮只通知一次*/
    private int _tokenNotified;
    private bool _fatalFailure;

    public ConnState State { get; private set; } = ConnState.Disconnected;
    /**当前是否鉴权失败*/
    public bool IsAuthFailed => _authFailed;
    /**是否因协议、证书或配置错误停止自动重连*/
    public bool IsFatalFailure => _fatalFailure;
    /**最近一次连接失败分类标题*/
    public string LastErrorTitle { get; private set; } = "";
    /**最近一次连接失败详情*/
    public string LastErrorDetail { get; private set; } = "";
    public event Action<ConnState>? StateChanged;
    public event Action? FailureChanged;
    /**收到云端打印任务*/
    public event Action<CloudPrintTask>? TaskReceived;
    /**非法报文：原文与可提取taskId*/
    public event Action<string, string>? InvalidMessageReceived;
    /**连接变更事件，供云端上报*/
    public event Action<ConnectionReportData>? ConnectionEvent;
    /**Token失效通知，引导重配*/
    public event Action? TokenInvalidDetected;
    /**首次连接成功，触发任务对齐*/
    public event Action? ConnectedEstablished;
    /**仅网络类异常触发自愈诊断*/
    public event Action<string>? NetworkFaultDetected;
    /**网络恢复事件，记录链路状态*/
    public event Action? NetworkRestored;

    /**仅WS退避，轮询不受影响*/
    public void NudgeReconnect()
    {
        lock (_lifecycleLock) if (_running && !_disposed && !_fatalFailure) InterruptBackoff();
    }

    private void SetFailure(ConnectionFailureKind kind, string title, string detail)
    {
        LastErrorTitle = title;
        LastErrorDetail = detail;
        if (kind is ConnectionFailureKind.ProtocolMismatch or ConnectionFailureKind.CertificateError or ConnectionFailureKind.Configuration)
            _fatalFailure = true;
        try { FailureChanged?.Invoke(); } catch { }
    }

    private bool ClearFailure()
    {
        bool had = LastErrorTitle.Length > 0 || LastErrorDetail.Length > 0;
        LastErrorTitle = "";
        LastErrorDetail = "";
        return had;
    }

    /**取消旧退避门并换新门*/
    private void InterruptBackoff()
    {
        lock (_gateLock)
        {
            try { _reconnectGate?.Cancel(); } catch { }
            try { _reconnectGate?.Dispose(); } catch { }
            _reconnectGate = new CancellationTokenSource();
        }
    }
    private readonly object _gateLock = new();

    public CloudConnectionService(ConfigService config)
    {
        _config = config;
        _reconnectGate = new CancellationTokenSource();
    }

    private void SetState(ConnState s)
    {
        bool changed;
        lock (_stateLock) { changed = State != s; State = s; }
        if (changed)
        {
            Log.Info("Cloud", $"云服务连接状态: {s}");
            StateChanged?.Invoke(s);
        }
    }

    /**上报连接状态与断开原因*/
    private void RaiseConnectionEvent(string state, string reason, string errorCode = "")
    {
        ConnectionEvent?.Invoke(new ConnectionReportData { State = state, Reason = reason, ErrorCode = errorCode });
    }

    /**鉴权失败：长间隔重试且仅通知一次*/
    private void HandleAuthFailure(string source)
    {
        _authFailed = true;
        _lastDisconnectReason = DisconnectReason.AuthRejected;
        if (Interlocked.Exchange(ref _tokenNotified, 1) == 0)
        {
            SetFailure(ConnectionFailureKind.TokenInvalid, "Token 无效",
                "Token 无效或已过期（HTTP 401/403 或 WebSocket 1008），请到「云服务配置」更新 Token 并保存。");
            Log.Error("Cloud", $"鉴权失败（{source}）：Token 无效或已过期，已改为每 {AuthRetryIntervalSec / 60} 分钟静默重试，等待用户更新 Token");
            RaiseConnectionEvent("disconnected", DisconnectReason.AuthRejected, ErrorCode.TOKEN_INVALID);
            TokenInvalidDetected?.Invoke();
        }
        else
        {
            Log.Warn("Cloud", $"鉴权仍然失败（{source}）：继续静默等待用户更新 Token（不再重复通知 UI，避免刷屏）");
        }
    }

    /**对外接口*/

    /**按配置启动WS或轮询*/
    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_running || _disposed || App.RealExit) return;

            /**未配置服务器地址则跳过*/
            var cfg = _config.Config.CloudServerConfig;
            var addr = cfg.ServerAddr;
            if (string.IsNullOrWhiteSpace(addr))
            {
                SetFailure(ConnectionFailureKind.Configuration, "服务器未配置",
                    "配置错误：服务器地址未配置，请在「云服务配置」填写并保存。");
                Log.Warn("Cloud", "服务器地址未配置，跳过云服务连接（请在「云服务配置」页面填写服务器地址）");
                SetState(ConnState.Disconnected);
                return;
            }
            _fatalFailure = false;
            ClearFailure();
            var configError = ValidateConnectionConfiguration(cfg);
            if (configError != null)
            {
                var mismatch = configError.StartsWith("协议不匹配", StringComparison.Ordinal);
                SetFailure(mismatch ? ConnectionFailureKind.ProtocolMismatch : ConnectionFailureKind.Configuration,
                    mismatch ? "协议不匹配" : "配置错误", configError);
                Log.Error("Cloud", configError);
                SetState(ConnState.Failed);
                return;
            }

            /**配置变更后复位鉴权状态*/
            _authFailed = false;
            Interlocked.Exchange(ref _tokenNotified, 0);
            _pollFailStreak = 0;

            RebuildHttpClient(TimeSpan.FromSeconds(30));
            _running = true;
            _wsFailCount = _backoffIndex = 0;
            _lastDisconnectReason = DisconnectReason.Network;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            _addressChanged = (sender, e) =>
            {
                lock (_lifecycleLock) if (Current(ct)) OnNetworkAddressChanged(sender, e);
            };
            _availabilityChanged = (sender, e) =>
            {
                lock (_lifecycleLock) if (Current(ct)) OnNetworkAvailabilityChanged(sender, e);
            };
            NetworkChange.NetworkAddressChanged += _addressChanged;
            NetworkChange.NetworkAvailabilityChanged += _availabilityChanged;

            if (IsWebSocketMode) _ = Task.Run(() => RunWebSocketLoopAsync(ct), ct);
            else StartPolling(isFallback: false);
        }
    }

    /**配置变更后重启连接*/
    public void Restart()
    {
        lock (_lifecycleLock)
        {
            Stop();
            Start();
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            _running = false;
            _fallbackPolling = false;
            try { NetworkChange.NetworkAddressChanged -= _addressChanged; } catch { }
            try { NetworkChange.NetworkAvailabilityChanged -= _availabilityChanged; } catch { }
            StopHeartbeat(null);
            StopPolling();   /**轮询需显式取消循环任务*/
            _wsProbeTimer?.Dispose(); _wsProbeTimer = null;
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            /**循环各自持令牌，取消源延后释放*/
            CloseWebSocket();
            SetState(ConnState.Disconnected);
        }
    }

    /**旧系统直接用轮询，免反复探测*/
    public static bool RequiresHttpPolling =>
#if NETFRAMEWORK
        Environment.OSVersion.Version < new Version(6, 2);
#else
        false;
#endif

    public bool IsFallbackPolling => _fallbackPolling;
    public bool IsWebSocketMode => !RequiresHttpPolling &&
        !string.Equals(_config.Config.CloudServerConfig.ConnectMode, "HttpPolling", StringComparison.OrdinalIgnoreCase);

    /**供上报服务推送JSON的长连接通道*/
    public async Task<bool> SendTextAsync(string json)
    {
        WebSocket? ws;
        lock (_lifecycleLock) ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open) return false;
        return await SendFrameAsync(ws, json, "业务上报");
    }

    /**WS发送串行化，超时防持锁*/
    private async Task<bool> SendFrameAsync(WebSocket ws, string json, string purpose)
    {
        try
        {
            CancellationToken ct;
            lock (_lifecycleLock)
            {
                if (!_running || _cts == null || !ReferenceEquals(_ws, ws)) return false;
                ct = _cts.Token;
            }
            await _wsSendLock.WaitAsync(ct);
            try
            {
                lock (_lifecycleLock) if (!Owns(ws, ct)) return false;
                using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sendCts.CancelAfter(TimeSpan.FromSeconds(WsSendTimeoutSec));
                var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendCts.Token);
                lock (_lifecycleLock) if (!Owns(ws, ct)) return false;
                Log.Debug("Cloud", $"WS 发送文本帧（{purpose}）: {bytes.Length} 字节");
                return true;
            }
            finally { _wsSendLock.Release(); }
        }
        catch (Exception ex)
        {
            Log.Warn("Cloud", $"WebSocket 发送失败（{purpose}）: {ex.Message}");
            return false;
        }
    }

    /**测试HTTP连通、鉴权与协议*/
    public async Task<(bool Ok, string Detail)> TestConnectionAsync(string serverAddr, int port, string token,
        string? deploymentMode = null)
    {
        var mode = deploymentMode == null
            ? _config.Config.CloudServerConfig.DeploymentMode
            : (string.Equals(deploymentMode, CloudServerConfig.DeploymentIntranet, StringComparison.OrdinalIgnoreCase)
                ? CloudServerConfig.DeploymentIntranet : CloudServerConfig.DeploymentPublic);
        var endpoint = new CloudServerConfig
        {
            DeploymentMode = mode,
            ServerAddr = serverAddr.Trim(),
            Port = port,
            Token = token
        };
        var configError = ValidateConnectionConfiguration(endpoint);
        if (configError != null) return (false, configError);
        try
        {
            using var http = BuildHttpClient(TimeSpan.FromSeconds(10), allowAutoRedirect: false);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{endpoint.HttpBaseUrl}/api/client/ping");
            OriginPolicy.Authorize(endpoint, req);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);

            /**重定向到登录页说明非设备接口*/
            if ((int)resp.StatusCode is >= 300 and < 400)
            {
                string loc = resp.Headers.Location?.ToString() ?? "(未提供 Location)";
                return (false,
                    $"协议不匹配：/api/client/ping 返回重定向 HTTP {((int)resp.StatusCode)}，而非设备接口响应。\n" +
                    $"跳转目标：{loc}\n" +
                    "这通常表示该地址是「需浏览器登录」的后台系统，未开放客户端所需的设备接口。" +
                    "请确认部署协议、设备接口路径及反向代理未跳转登录页。");
            }

            return resp.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    => (false, "Token 无效：服务器鉴权失败（HTTP 401/403），请核对或更新 Token。"),
                HttpStatusCode.NotFound
                    => (false, "协议不匹配：服务器未提供设备接口 /api/client/ping（HTTP 404），请核对部署地址和端口。"),
                _ when resp.Content.Headers.ContentType?.MediaType?.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0
                    => (false, "协议不匹配：接口返回网页而不是设备接口响应，请检查地址、协议和反向代理。"),
                _ when resp.IsSuccessStatusCode
                    => (true, !endpoint.IsIntranetDeployment
                        ? "连接成功\n公网部署：已使用 HTTPS/WSS 并严格校验证书。"
                        : endpoint.Secure
                            ? "连接成功\n内网部署：已使用 HTTPS/WSS 并严格校验证书。"
                            : "连接成功\n内网部署：当前使用 HTTP/WS 明文传输，仅限可信内网使用。"),
                _ when (int)resp.StatusCode >= 500
                    => (false, $"服务端异常：服务器返回 HTTP {(int)resp.StatusCode}，请稍后重试或联系管理员。"),
                _ => (false, $"协议不匹配：服务器返回异常状态码 HTTP {(int)resp.StatusCode}。")
            };
        }
        catch (OperationCanceledException)
        {
            return (false, "连接超时：10 秒内未收到服务器响应，请检查端口是否可达、防火墙或代理设置。");
        }
        catch (Exception ex)
        {
            return (false, DescribeFailure(ex).Detail);
        }
    }

    /**测试代理连通性，返回失败详情*/
    public async Task<(bool Ok, string Detail)> TestProxyAsync(string proxyAddr, int proxyPort, string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(proxyAddr) || proxyPort <= 0)
            return (false, "代理地址/端口未填写");
        try
        {
            var handler = new HttpClientHandler { Proxy = new WebProxy($"http://{proxyAddr}:{proxyPort}") { Credentials = string.IsNullOrEmpty(username) ? null : new NetworkCredential(username, password ?? "") }, UseProxy = true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            var cfg = _config.Config.CloudServerConfig;
            using var resp = await http.GetAsync($"{cfg.HttpBaseUrl}/api/client/ping");
            return (true, $"代理连通（目标返回 HTTP {(int)resp.StatusCode}）");
        }
        catch (TaskCanceledException) { return (false, "连接超时：代理连接超时（8s），请检查代理地址/端口"); }
        catch (Exception ex) { return (false, $"代理测试失败——{DescribeFailure(ex).Detail}"); }
    }

    /**断网暂停，恢复立即重连*/
    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        bool available = NetworkInterface.GetIsNetworkAvailable();
        if (!available)
        {
            bool first = !_networkWasDown;
            _networkWasDown = true;
            Log.Info("Cloud", "网络已断开，暂停心跳/轮询，等待网络恢复");
            SetState(ConnState.Disconnected);
            if (first) NetworkFaultDetected?.Invoke(DisconnectReason.Network);
            return;
        }
        if (_networkWasDown)
        {
            _networkWasDown = false;
            Log.Info("Cloud", "网络已恢复，立即触发重连");
            _backoffIndex = 0;
            InterruptBackoff();
            NetworkRestored?.Invoke();
            if (_fallbackPolling || !IsWebSocketMode)
            {
                if (_running && !_fatalFailure) Restart(); /**降级或轮询模式重启连接*/
            }
        }
    }

    /**网卡变化：断开通知、恢复重连*/
    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        try
        {
            if (!e.IsAvailable)
            {
                if (_networkWasDown) return;
                _networkWasDown = true;
                Log.Warn("Cloud", "网络接口已断开（网线拔出 / Wi-Fi 断开），等待网络恢复");
                SetState(ConnState.Disconnected);
                NetworkFaultDetected?.Invoke("networkInterfaceDown");
                return;
            }
            if (!_networkWasDown) return;
            _networkWasDown = false;
            _backoffIndex = 0;
            Log.Info("Cloud", "网络接口已恢复，立即触发重连");
            InterruptBackoff();
            NetworkRestored?.Invoke();
            if (_fallbackPolling || !IsWebSocketMode)
            {
                if (_running && !_fatalFailure) Restart();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Cloud", $"网络可用性变更处理异常: {ex.Message}");
        }
    }

    /**WebSocket长连接*/

    private async Task RunWebSocketLoopAsync(CancellationToken ct)
    {
        var cfg = _config.Config.CloudServerConfig;
        while (_running && !ct.IsCancellationRequested)
        {
            ClientWebSocket? ws = null;
            bool connectedOnce = false;
            bool stopRetry = false;
            try
            {
                lock (_lifecycleLock)
                {
                    if (!Current(ct)) return;
                    SetState(ConnState.Connecting);
                }
                ws = new ClientWebSocket();
                ApplyProxy(ws.Options);
                ApplyAuthorization(ws, cfg);
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(60);

                var uri = new Uri($"{cfg.WebSocketUrl}?clientId={Uri.EscapeDataString(_config.Config.ClientId)}");
                /**建连超时15秒避免TCP黑洞*/
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(WsConnectTimeoutSec));
                    await ws.ConnectAsync(uri, connectCts.Token);
                }

                ct.ThrowIfCancellationRequested();
                lock (_lifecycleLock)
                {
                    if (!Current(ct)) return;
                    _ws = ws;
                    _lastDisconnectReason = DisconnectReason.Network;
                    connectedOnce = true;
                    _wsFailCount = 0;
                    _backoffIndex = 0;
                    _wsPongSinceLastPing = true;
                    _missedPongs = 0;
                    _fallbackPolling = false;
                    _authFailed = false;
                    ClearFailure();
                    Interlocked.Exchange(ref _tokenNotified, 0);   /**连接成功重置Token失效通知*/
                    SetState(ConnState.Connected);
                    if (!Owns(ws, ct)) return;
                    Log.Info("Cloud", $"WebSocket 已连接: {cfg.WebSocketUrl}");
                    Log.Debug("Cloud", $"WS 会话参数: clientId={_config.Config.ClientId} 心跳={HeartbeatIntervalSec}s 代理={(cfg.ProxyConfig.Enabled ? "启用" : "关闭")}");
                    RaiseConnectionEvent("connected", "");
                    if (!Owns(ws, ct)) return;
                    ConnectedEstablished?.Invoke();
                    if (!Owns(ws, ct)) return;
                    StartHeartbeat(ws);

                }
                await ReceiveLoopAsync(ws, ct);
            }
            catch (WebSocketException wsex) when (IsAuthFailure(wsex))
            {
                /**握手401/403需重填Token*/
                if (ct.IsCancellationRequested) break;
                lock (_lifecycleLock)
                {
                    if (!Current(ct)) return;
                    HandleAuthFailure("WS 握手被拒绝");
                    if (Current(ct)) SetState(ConnState.Failed);
                }
                try { await Task.Delay(TimeSpan.FromSeconds(AuthRetryIntervalSec), ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                continue;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                /**分类断开原因，心跳原因不覆盖*/
                lock (_lifecycleLock)
                {
                    if (!Current(ct)) return;
                    if (_lastDisconnectReason != DisconnectReason.HeartbeatTimeout)
                        _lastDisconnectReason = ClassifyException(ex, _lastDisconnectReason);
                    var failure = DescribeFailure(ex);
                    SetFailure(failure.Kind, failure.Title, failure.Detail);
                    if (failure.Fatal)
                    {
                        _fatalFailure = true;
                        Log.Error("Cloud", $"WebSocket 协议/证书/配置错误，已停止自动重连: {failure.Detail}");
                        if (Current(ct)) SetState(ConnState.Failed);
                        stopRetry = true;
                    }
                    else
                    {
                        Log.Warn("Cloud", $"WebSocket 连接/接收异常（{_lastDisconnectReason}）: {ex.Message}");
                    }

                    /**非101握手拒绝需排障指引*/
                    if (!failure.Fatal && IsHandshakeRejected(ex))
                    {
                        Log.Error("Cloud",
                            "WebSocket 握手被拒绝：服务端对 /ws/client 返回的不是 101 Switching Protocols。" +
                            "请依次确认：① 服务端已实现 WebSocket 端点并暴露在 /ws/client 路径；" +
                            "② 该路径未被登录拦截/重定向（可 curl -i 验证，期望返回 101 而非 302/200）；" +
                            "③ 反向代理（Nginx/IIS）已开启 WebSocket 透传（Upgrade/Connection 头）。");
                    }
                    /**网络异常交由自愈诊断定位*/
                    if (!failure.Fatal && _lastDisconnectReason != DisconnectReason.AuthRejected)
                        NetworkFaultDetected?.Invoke(_lastDisconnectReason);

                    if (!failure.Fatal && Current(ct)) SetState(ConnState.Failed);
                }
            }
            finally
            {
                /**只回收本连接的心跳*/
                lock (_lifecycleLock)
                {
                    if (ws != null && Owns(ws, ct))
                    {
                        StopHeartbeat(ws);
                        _ws = null;
                        if (connectedOnce) RaiseConnectionEvent("disconnected", _lastDisconnectReason);
                    }
                }
                try { ws?.Dispose(); } catch { }
            }
            if (stopRetry) break;

            bool rejected;
            int delay;
            lock (_lifecycleLock)
            {
                if (!Current(ct)) return;
                rejected = _lastDisconnectReason == DisconnectReason.AuthRejected;
                delay = BackoffMs[Math.Min(_backoffIndex, BackoffMs.Length - 1)];
                if (rejected)
                {
                    HandleAuthFailure("服务端以策略违规（1008）关闭连接");
                    if (Current(ct)) SetState(ConnState.Failed);
                }
                else
                {
                    _backoffIndex++;
                    if (++_wsFailCount >= WsFallbackThreshold && IsWebSocketMode)
                    {
                        _fallbackPolling = true;
                        RaiseConnectionEvent("polling", "wsFallback");
                        if (!Current(ct)) return;
                        StartPolling(isFallback: true);
                        if (Current(ct)) StartWsProbe(ct);
                        return;
                    }
                }
            }
            if (rejected)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(AuthRetryIntervalSec), ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                continue;
            }

            /**指数退避重连，可被恢复打断*/
            Log.Info("Cloud", $"{delay / 1000}s 后重连 WebSocket");
            try
            {
                CancellationToken gate;
                lock (_gateLock) gate = _reconnectGate?.Token ?? CancellationToken.None;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, gate);
                await Task.Delay(delay, linked.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Log.Info("Cloud", "重连退避被打断，立即重连");
            }
            catch (OperationCanceledException) { break; }
            /**退避门被并发释放时继续重连*/
            catch (ObjectDisposedException) when (!ct.IsCancellationRequested)
            {
                Log.Info("Cloud", "重连退避被打断（网络恢复），立即重连");
            }
            catch (ObjectDisposedException) { break; }
        }
    }

    /**异常转断开原因分类*/
    private static string ClassifyException(Exception ex, string fallback)
    {
        if (ex is WebSocketException wse)
        {
            if (wse.InnerException is System.Net.Sockets.SocketException se)
            {
                if (se.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionReset)
                    return DisconnectReason.PeerReset;
                return DisconnectReason.Network;
            }
            if (wse.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
                return DisconnectReason.PeerReset;
            return DisconnectReason.Network;
        }
        if (ex is OperationCanceledException or TimeoutException)
            return DisconnectReason.Network;
        return fallback;
    }

    /**校验部署模式与服务器协议配置*/
    internal static string? ValidateConnectionConfiguration(CloudServerConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.ServerAddr)) return "配置错误：服务器地址未配置";
        if (cfg.Port < 1 || cfg.Port > 65535) return "配置错误：端口范围应为 1-65535";
        string address = cfg.ServerAddr.Trim();
        bool knownScheme = address.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || address.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)
            || address.StartsWith("wss://", StringComparison.OrdinalIgnoreCase);
        if (address.Contains("://", StringComparison.Ordinal) && !knownScheme)
            return "配置错误：仅支持 http/https/ws/wss 协议";
        if (cfg.IsPublicDeployment && !cfg.Secure)
            return "协议不匹配：公网部署仅支持 HTTPS/WSS 地址或主机名（自动使用 HTTPS/WSS）";
        if (cfg.Host.IndexOfAny(new[] { '/', '\\', '?', '#', '@' }) >= 0 || cfg.Host.Any(char.IsWhiteSpace))
            return "配置错误：服务器地址格式无效，请只填写 IP 或域名（不带路径）";
        if (!Uri.TryCreate(cfg.HttpBaseUrl, UriKind.Absolute, out var baseUri)
            || string.IsNullOrEmpty(baseUri.Host) || baseUri.AbsolutePath != "/")
            return "配置错误：服务器地址格式无效，请只填写 IP 或域名（公网需 https:// 或 wss:// 前缀）";
        if (!string.IsNullOrEmpty(cfg.Token) && cfg.Token.Any(char.IsControl))
            return "配置错误：Token 包含非法控制字符";
        return null;
    }

    /**将网络异常分类为明确原因*/
    internal static ConnectionFailureInfo DescribeFailure(Exception ex)
    {
        string all = ex.ToString();
        string lower = all.ToLowerInvariant();
        if (FindInner<System.Security.Authentication.AuthenticationException>(ex) != null
            || FindInner<WebException>(ex)?.Status is WebExceptionStatus.TrustFailure or WebExceptionStatus.SecureChannelFailure
            || ContainsAny(lower, "certificate", "trust relationship", "证书"))
            return new(ConnectionFailureKind.CertificateError, "证书异常",
                "证书异常：TLS 证书校验失败，请安装受信任证书或检查证书链、主机名和系统时间。", true);
        if ((ex is WebSocketException && IsHandshakeRejected(ex))
            || ContainsAny(lower, "status code '101'", "unexpected packet format", "handshake failed",
                "response ended prematurely", "ssl connection could not be established"))
            return new(ConnectionFailureKind.ProtocolMismatch, "协议不匹配",
                "协议不匹配：服务端返回的不是预期协议或接口，请核对部署模式、http/https/wss 协议、端口及设备接口路径。", true);
        var socket = FindInner<System.Net.Sockets.SocketException>(ex);
        if (socket != null)
        {
            if (socket.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused)
                return new(ConnectionFailureKind.PortUnreachable, "端口不可达",
                    "端口不可达：目标端口拒绝连接，请确认服务已启动、端口正确且防火墙放行。", false);
            if (socket.SocketErrorCode is System.Net.Sockets.SocketError.HostNotFound
                or System.Net.Sockets.SocketError.TryAgain or System.Net.Sockets.SocketError.NoData)
                return new(ConnectionFailureKind.PortUnreachable, "域名解析失败",
                    "域名解析失败：无法解析服务器主机名，请检查 DNS 或服务器地址。", false);
            if (socket.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut)
                return new(ConnectionFailureKind.Timeout, "连接超时",
                    "连接超时：目标端口无响应，请检查网络、防火墙或代理。", false);
            return new(ConnectionFailureKind.PortUnreachable, "端口不可达",
                $"端口不可达：{socket.SocketErrorCode}，请检查网络和服务器端口。", false);
        }
        var web = FindInner<WebException>(ex);
        if (web != null)
        {
            if (web.Status == WebExceptionStatus.NameResolutionFailure)
                return new(ConnectionFailureKind.PortUnreachable, "域名解析失败",
                    "域名解析失败：无法解析服务器主机名，请检查 DNS 或服务器地址。", false);
            if (web.Status == WebExceptionStatus.ConnectFailure)
                return new(ConnectionFailureKind.PortUnreachable, "端口不可达",
                    "端口不可达：目标端口拒绝连接，请确认服务已启动、端口正确且防火墙放行。", false);
            if (web.Status == WebExceptionStatus.Timeout)
                return new(ConnectionFailureKind.Timeout, "连接超时",
                    "连接超时：目标端口无响应，请检查网络、防火墙或代理。", false);
        }
        if (ex is OperationCanceledException or TimeoutException)
            return new(ConnectionFailureKind.Timeout, "连接超时",
                "连接超时：在限定时间内未收到服务器响应，请检查端口可达性、防火墙或代理。", false);
        if (ex is HttpRequestException hre)
        {
            int? status = GetHttpStatus(hre);
            if (status == 401 || status == 403)
                return new(ConnectionFailureKind.TokenInvalid, "Token 无效",
                    "Token 无效：服务器鉴权失败（HTTP 401/403），请更新 Token。", false);
            if (status.HasValue)
            {
                int code = status.Value;
                if ((code >= 300 && code < 400) || code == 404 || code == 405)
                    return new(ConnectionFailureKind.ProtocolMismatch, "协议不匹配",
                        $"协议不匹配：服务器返回 HTTP {code}，请核对设备接口路径、协议和反向代理。", true);
                if (code >= 500)
                    return new(ConnectionFailureKind.Server, "服务端异常",
                        $"服务端异常：服务器返回 HTTP {code}，请稍后重试或联系管理员。", false);
            }
        }
        if (ex is InvalidOperationException or UriFormatException)
            return new(ConnectionFailureKind.Configuration, "配置错误",
                $"配置错误：{ex.Message}", true);
        return new(ConnectionFailureKind.Network, "网络异常",
            $"网络异常：{ex.Message}", false);
    }

    private static T? FindInner<T>(Exception? ex) where T : Exception
    {
        for (var cur = ex; cur != null; cur = cur.InnerException)
            if (cur is T match) return match;
        return null;
    }

    private static bool ContainsAny(string text, params string[] values)
        => values.Any(v => text.Contains(v, StringComparison.OrdinalIgnoreCase));

    /**兼容旧框架提取HTTP状态码*/
    private static int? GetHttpStatus(HttpRequestException ex)
    {
#if !NETFRAMEWORK
        if (ex.StatusCode.HasValue) return (int)ex.StatusCode.Value;
#else
        if (ex.InnerException is WebException { Response: HttpWebResponse resp })
            return (int)resp.StatusCode;
#endif
        var match = System.Text.RegularExpressions.Regex.Match(ex.Message ?? "", @"\b([1-5]\d\d)\b");
        return match.Success && int.TryParse(match.Groups[1].Value, out int code) ? code : null;
    }

    /**识别握手401/403鉴权失败*/
    private static bool IsAuthFailure(WebSocketException wsex)
    {
        string msg = (wsex.Message ?? "").ToLowerInvariant();
        bool byMessage = msg.Contains("'401'") || msg.Contains("'403'")
            || msg.Contains("401 unauthorized") || msg.Contains("403 forbidden")
            || msg.Contains("unauthorized") || msg.Contains("forbidden");
        if (byMessage) return true;
#if NETFRAMEWORK
        if (FindInner<WebException>(wsex)?.Response is HttpWebResponse resp)
            return (int)resp.StatusCode is 401 or 403;
#endif
        return false;
    }

    /**识别非101握手拒绝*/
    private static bool IsHandshakeRejected(Exception ex)
    {
        if (ex is not WebSocketException) return false;
        string msg = (ex.Message ?? "").ToLowerInvariant();
        if (msg.Contains("when status code '101' was expected")
            || msg.Contains("status code '101'")) return true;
#if NETFRAMEWORK
        if (FindInner<WebException>(ex)?.Response is HttpWebResponse resp)
            return (int)resp.StatusCode != 101;
#endif
        return false;
    }

    /**降级期间每60秒探测WS恢复*/
    private void StartWsProbe(CancellationToken ct)
    {
        int probing = 0;
        _wsProbeTimer?.Dispose();
        _wsProbeTimer = new System.Threading.Timer(async _ =>
        {
            if (ct.IsCancellationRequested || _fatalFailure || !_running || !_fallbackPolling || !IsWebSocketMode ||
                Interlocked.Exchange(ref probing, 1) != 0) return;
            try
            {
                var cfg = _config.Config.CloudServerConfig;
                using var probe = new ClientWebSocket();
                ApplyProxy(probe.Options);
                ApplyAuthorization(probe, cfg);
                var uri = new Uri($"{cfg.WebSocketUrl}?clientId={Uri.EscapeDataString(_config.Config.ClientId)}");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                await probe.ConnectAsync(uri, cts.Token);
                lock (_lifecycleLock)
                {
                    if (!Current(ct) || !_fallbackPolling || _fatalFailure) return;
                    Log.Info("Cloud", "WS 探测成功，切回 WebSocket 长连接");
                    StopPolling();
                    _wsProbeTimer?.Dispose();
                    _wsProbeTimer = null;
                    _fallbackPolling = false;
                    _wsFailCount = _backoffIndex = 0;
                    SetState(ConnState.Connecting);
                    _ = Task.Run(() => RunWebSocketLoopAsync(ct), ct);
                }
            }
            catch { /**探测失败继续轮询等下周期*/ }
            finally { Interlocked.Exchange(ref probing, 0); }
        }, null, TimeSpan.FromSeconds(WsProbeIntervalSec), TimeSpan.FromSeconds(WsProbeIntervalSec));
    }

    private async Task ReceiveLoopAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            ct.ThrowIfCancellationRequested();
            lock (_lifecycleLock)
            {
                if (!Owns(ws, ct)) return;
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    /**Close状态1008视为鉴权失败*/
                    _lastDisconnectReason = result.CloseStatus == WebSocketCloseStatus.PolicyViolation
                        ? DisconnectReason.AuthRejected
                        : DisconnectReason.ServerClose;
                    Log.Warn("Cloud", $"服务端关闭了 WebSocket 连接（closeStatus={result.CloseStatus}）");
                    return;
                }

                /**丢弃二进制帧防误报失败*/
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    if (result.EndOfMessage)
                        Log.Debug("Cloud", $"忽略二进制帧 {result.Count} 字节（本协议仅使用文本帧）");
                    continue;
                }

                ms.Write(buffer, 0, result.Count);
                if (ms.Length > MaxMessageBytes)
                {
                    /**消息超4MB断开防OOM*/
                    _lastDisconnectReason = DisconnectReason.PeerReset;
                    Log.Error("Cloud", $"WS 单条消息超过 {MaxMessageBytes / 1024 / 1024}MB 上限，主动断开连接（疑似异常服务端）");
                    try { ws.Abort(); } catch { }
                    return;
                }
                if (!result.EndOfMessage) continue;

                if (ms.Length == 0) continue;
                string text = System.Text.Encoding.UTF8.GetString(ms.ToArray());
                Log.Debug("Cloud", $"WS 收到文本帧: {ms.Length} 字节");
                ms.SetLength(0); /**收齐整条消息后再清空缓冲*/
                HandleMessage(text);
            }
        }
    }

    private void HandleMessage(string text)
    {
        var obj = Json.TryParseObject(text);
        if (obj == null)
        {
            Log.Error("Cloud", "收到非法报文（JSON 解析失败），已丢弃");
            InvalidMessageReceived?.Invoke(text, "");
            return;
        }

        string type = obj.Value<string>("type") ?? "";
        if (type == "pong")
        {
            _wsPongSinceLastPing = true;
            return;
        }
        if (type == "ping")
        {
            /**回应服务端探测*/
            _ = SendTextAsync("{\"type\":\"pong\"}");
            return;
        }

        /**缺data按非法报文处理*/
        if (type == "printTask" && obj["data"] == null)
        {
            Log.Error("Cloud", "printTask 报文缺少 data 字段，已丢弃");
            InvalidMessageReceived?.Invoke(text, "");
            return;
        }

        JToken? taskToken = type == "printTask" ? obj["data"]! : (obj["taskId"] != null ? obj : null);
        if (taskToken == null)
        {
            Log.Warn("Cloud", "收到未知类型消息，忽略");
            return;
        }

        try
        {
            var task = taskToken.ToObject<CloudPrintTask>(Newtonsoft.Json.JsonSerializer.Create(Json.Settings));
            if (task == null || string.IsNullOrEmpty(task.TaskId))
                throw new JsonException("缺少 taskId");
            Log.Info("Cloud", $"收到打印任务 {task.TaskId} ({task.FileName})", task.TaskId);
            TaskReceived?.Invoke(task);
        }
        catch (Exception ex)
        {
            Log.Error("Cloud", $"打印任务报文格式非法，已丢弃: {ex.Message}");
            InvalidMessageReceived?.Invoke(text, (taskToken as JObject)?["taskId"]?.ToString() ?? "");
        }
    }

    private void StartHeartbeat(ClientWebSocket owner)
    {
        /**新连接先停旧心跳防泄漏*/
        StopHeartbeat(null);
        /**心跳会话与连接绑定*/
        var session = new HeartbeatSession { Ws = owner };
        session.Timer = new System.Threading.Timer(_ => HeartbeatTick(owner), null,
            TimeSpan.FromSeconds(HeartbeatIntervalSec), TimeSpan.FromSeconds(HeartbeatIntervalSec));
        _heartbeat = session;
    }

    /**仅停所属连接心跳，空则停当前*/
    private void StopHeartbeat(ClientWebSocket? owner)
    {
        var session = _heartbeat;
        if (session == null) return;
        if (owner != null && !ReferenceEquals(session.Ws, owner)) return;   /**属于另一连接，不能停*/
        StopHeartbeatSession(session);
    }

    private static void StopHeartbeatSession(HeartbeatSession session)
    {
        session.Stopped = true;
        try { session.Timer?.Dispose(); } catch { }
    }

    /**单连接心跳会话*/
    private sealed class HeartbeatSession
    {
        public ClientWebSocket Ws { get; init; } = null!;
        public System.Threading.Timer? Timer { get; set; }
        public volatile bool Stopped;
    }

    private HeartbeatSession? _heartbeat;

    /**每30秒ping，发送须await*/
    private void HeartbeatTick(ClientWebSocket ws) => _ = HeartbeatTickAsync(ws);

    private async Task HeartbeatTickAsync(ClientWebSocket ws)
    {
        /**旧会话回调直接退出*/
        try
        {
            HeartbeatSession? session;
            lock (_lifecycleLock)
            {
                session = _heartbeat;
                if (!_running || session == null || session.Stopped || !ReferenceEquals(session.Ws, ws)
                    || !ReferenceEquals(_ws, ws) || ws.State != WebSocketState.Open) return;
                _missedPongs = _wsPongSinceLastPing ? 0 : _missedPongs + 1;
                _wsPongSinceLastPing = false;
            }
            await SendFrameAsync(ws, "{\"type\":\"ping\"}", "心跳");
            lock (_lifecycleLock)
            {
                if (!_running || session.Stopped || !ReferenceEquals(_heartbeat, session) || !ReferenceEquals(ws, _ws)) return;
                if (!_wsPongSinceLastPing && _missedPongs >= MaxMissedPongs)
                {
                    _lastDisconnectReason = DisconnectReason.HeartbeatTimeout;
                    ws.Abort();
                }
            }
        }
        catch (Exception ex) { Log.Warn("Cloud", $"心跳发送失败: {ex.Message}"); }
    }

    private void CloseWebSocket()
    {
        var ws = _ws;
        _ws = null;
        try { ws?.Dispose(); } catch { }
    }

    /**HTTP轮询（配置与降级共用）*/

    /**幂等停止轮询循环*/
    private void StopPolling()
    {
        try { _pollCts?.Cancel(); } catch { }
        try { _pollCts?.Dispose(); } catch { }
        _pollCts = null;
    }

    /**串行轮询，失败退避，连败2次置失败*/
    private void StartPolling(bool isFallback)
    {
        /**先停上一轮轮询循环*/
        StopPolling();
        _pollCts = new CancellationTokenSource();
        _pollFailStreak = 0;

        int interval = RuntimeCompat.Clamp(_config.Config.CloudServerConfig.PollInterval, 1000, 3600000);
        var ct = _pollCts.Token;
        SetState(ConnState.Connecting);
        _ = Task.Run(() => PollLoopAsync(interval, ct), ct);
        Log.Info("Cloud", $"HTTP 轮询模式启动（{(isFallback ? "WS 降级" : "用户配置")}），间隔 {interval / 1000.0:F1}s（失败自动退避至最多 {PollBackoffCapMs / 1000}s）");
    }

    /**轮询结果：成功、失败、鉴权失败、协议中止*/
    private enum PollResult { Ok, Failed, AuthFailed, Fatal }

    private async Task PollLoopAsync(int baseIntervalMs, CancellationToken ct)
    {
        int delayMs = baseIntervalMs;
        while (!ct.IsCancellationRequested && _running)
        {
            var result = await PollOnceAsync(ct);
            if (ct.IsCancellationRequested) break;

            bool stop = false;
            lock (_lifecycleLock)
            {
                if (!CurrentPoll(ct)) break;
                switch (result)
                {
                    case PollResult.Ok:
                        _pollFailStreak = 0;
                        delayMs = baseIntervalMs;
                        break;
                    case PollResult.AuthFailed:
                        /**鉴权失败改长间隔静默重试*/
                        _pollFailStreak = 0;
                        delayMs = AuthRetryIntervalSec * 1000;
                        break;
                    case PollResult.Fatal:
                        _wsProbeTimer?.Dispose();
                        _wsProbeTimer = null;
                        stop = true;
                        break;
                    default:
                        _pollFailStreak++;
                        delayMs = Math.Min(baseIntervalMs * (1 << Math.Min(_pollFailStreak, 6)), Math.Max(baseIntervalMs, PollBackoffCapMs));
                        Log.Warn("Cloud", $"轮询连续失败 {_pollFailStreak} 次，下次 {delayMs / 1000.0:F1}s 后重试");
                        break;
                }

            }
            if (stop) break;
            try { await Task.Delay(delayMs, ct); }
            catch (OperationCanceledException) { break; }
        }
        Log.Debug("Cloud", "HTTP 轮询循环已退出");
    }

    /**轮询请求携带在线心跳字段*/
    private async Task<PollResult> PollOnceAsync(CancellationToken ct)
    {
        if (!_running) return PollResult.Failed;
        try
        {
            var cfg = _config.Config.CloudServerConfig;
            HttpClient http;
            lock (_lifecycleLock)
            {
                if (!CurrentPoll(ct)) return PollResult.Failed;
                RebuildHttpClientIfNeeded();
                http = _http!;
            }
            var body = Json.Serialize(new
            {
                clientId = _config.Config.ClientId,
                clientStatus = "online",
                timestamp = DateTime.UtcNow
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{cfg.HttpBaseUrl}/api/client/poll")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
            OriginPolicy.Authorize(cfg, req);

            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token);
            ct.ThrowIfCancellationRequested();
            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
            {
                /**Token失效统一走鉴权失败处理*/
                lock (_lifecycleLock)
                {
                    if (!CurrentPoll(ct)) return PollResult.Failed;
                    HandleAuthFailure("HTTP 轮询鉴权被拒绝");
                    if (CurrentPoll(ct)) SetState(ConnState.Failed);
                }
                return PollResult.AuthFailed;
            }
            if ((int)resp.StatusCode is >= 300 and < 400)
            {
                lock (_lifecycleLock)
                {
                    if (!CurrentPoll(ct)) return PollResult.Failed;
                    SetFailure(ConnectionFailureKind.ProtocolMismatch, "协议不匹配",
                        $"协议不匹配：/api/client/poll 返回重定向 HTTP {(int)resp.StatusCode}，请检查设备接口和反向代理配置。");
                    SetState(ConnState.Failed);
                }
                return PollResult.Fatal;
            }
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                lock (_lifecycleLock)
                {
                    if (!CurrentPoll(ct)) return PollResult.Failed;
                    SetFailure(ConnectionFailureKind.ProtocolMismatch, "协议不匹配",
                        $"协议不匹配：轮询接口不可用（HTTP {(int)resp.StatusCode}），请确认服务端已实现 POST /api/client/poll。");
                    SetState(ConnState.Failed);
                }
                return PollResult.Fatal;
            }
            if (!resp.IsSuccessStatusCode)
            {
                int statusCode = (int)resp.StatusCode;
                lock (_lifecycleLock)
                {
                    if (!CurrentPoll(ct)) return PollResult.Failed;
                    SetFailure(ConnectionFailureKind.Server, "服务端异常",
                        $"服务端异常：轮询接口返回 HTTP {statusCode}，请稍后重试或联系管理员。");
                }
                Log.Warn("Cloud", $"HTTP 轮询失败: 服务端返回 HTTP {statusCode}");
                return PollResult.Failed;
            }
            string? json = await LimitedRead.ReadStringAsync(resp.Content, ct: requestTimeout.Token);
            ct.ThrowIfCancellationRequested();
            if (json == null || Json.TryParseObject(json)?["tasks"] is not JArray tasks)
            {
                lock (_lifecycleLock)
                {
                    if (!CurrentPoll(ct)) return PollResult.Failed;
                    SetFailure(ConnectionFailureKind.ProtocolMismatch, "协议不匹配",
                        "协议不匹配：轮询响应不是包含 tasks 数组的 JSON，请检查设备接口协议与部署路径。");
                    SetState(ConnState.Failed);
                }
                return PollResult.Fatal;
            }
            bool cleared;
            lock (_lifecycleLock)
            {
                if (!CurrentPoll(ct)) return PollResult.Failed;
                _authFailed = false;
                cleared = ClearFailure();
                Interlocked.Exchange(ref _tokenNotified, 0);
                if (State != ConnState.PollingMode)
                {
                    SetState(ConnState.PollingMode);
                    if (CurrentPoll(ct)) ConnectedEstablished?.Invoke();
                }

            }
            if (cleared) { try { FailureChanged?.Invoke(); } catch { } }
            foreach (var token in tasks)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var task = token.ToObject<CloudPrintTask>(Newtonsoft.Json.JsonSerializer.Create(Json.Settings));
                    if (task != null && !string.IsNullOrEmpty(task.TaskId))
                    {
                        Log.Info("Cloud", $"轮询拉取到打印任务 {task.TaskId}", task.TaskId);
                        lock (_lifecycleLock) if (CurrentPoll(ct)) TaskReceived?.Invoke(task);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("Cloud", $"轮询任务报文非法: {ex.Message}");
                }
            }
            return PollResult.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;   /**退出或重启的取消不算失败*/
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return PollResult.Failed;
            var failure = DescribeFailure(ex);
            lock (_lifecycleLock)
            {
                if (!CurrentPoll(ct)) return PollResult.Failed;
                if (failure.Fatal)
                {
                    SetFailure(failure.Kind, failure.Title, failure.Detail);
                    Log.Error("Cloud", $"HTTP 轮询协议/证书/配置错误，已停止自动重试: {failure.Detail}");
                    if (CurrentPoll(ct)) SetState(ConnState.Failed);
                    return PollResult.Fatal;
                }
                if (!_authFailed) SetFailure(failure.Kind, failure.Title, failure.Detail);
                /**连续失败2次才置失败*/
                if (!_authFailed && _pollFailStreak + 1 >= 2 && State != ConnState.Failed)
                {
                    if (CurrentPoll(ct)) SetState(ConnState.Failed);
                    /**连续失败才触发诊断*/
                    NetworkFaultDetected?.Invoke("pollFailed");
                }
            }
            Log.Warn("Cloud", $"HTTP 轮询失败: {ex.Message}");
            return PollResult.Failed;
        }
    }

    /**HTTP与代理*/

    /**旧HttpClient退休后延迟释放*/
    private void RebuildHttpClient(TimeSpan timeout)
    {
        var old = _http;
        _http = BuildHttpClient(timeout, allowAutoRedirect: false);
        if (old == null) return;

        lock (_retiredHttpClients) _retiredHttpClients.Add(old);
        _ = Task.Delay(TimeSpan.FromSeconds(90)).ContinueWith(_ =>
        {
            try
            {
                lock (_retiredHttpClients)
                    if (!_retiredHttpClients.Remove(old)) return;
                old.Dispose();
            }
            catch { }
        });
    }

    private void RebuildHttpClientIfNeeded()
    {
        if (_http == null) _http = BuildHttpClient(TimeSpan.FromSeconds(30), allowAutoRedirect: false);
    }

    /**构建可禁重定向的代理HTTP客户端*/
    public HttpClient BuildHttpClient(TimeSpan timeout, bool allowAutoRedirect = false)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            MaxAutomaticRedirections = 5
        };
        var proxy = _config.Config.CloudServerConfig.ProxyConfig;
        if (proxy is { Enabled: true, Address.Length: > 0 } && proxy.Port > 0)
        {
            var uri = new Uri($"http://{proxy.Address}:{proxy.Port}");
            var webProxy = new WebProxy(uri);
            if (!string.IsNullOrEmpty(proxy.Username))
                webProxy.Credentials = new NetworkCredential(proxy.Username, proxy.Password ?? "");
            handler.Proxy = webProxy;
            handler.UseProxy = true;
        }
        return new HttpClient(handler) { Timeout = timeout };
    }

    private static void ApplyAuthorization(ClientWebSocket socket, CloudServerConfig cfg)
    {
        if (string.IsNullOrEmpty(cfg.Token)) return;
        var uri = new Uri(cfg.WebSocketUrl);
        var target = uri.Scheme switch
        {
            "wss" => new UriBuilder(uri) { Scheme = "https" }.Uri,
            "ws" when cfg.IsIntranetDeployment => new UriBuilder(uri) { Scheme = "http" }.Uri,
            _ => throw new InvalidOperationException("Token 仅允许发送至配置的同源 HTTPS/WSS 或内网 HTTP/WS 地址")
        };
        socket.Options.SetRequestHeader("Authorization", OriginPolicy.Bearer(cfg, target, cfg.Token));
    }

    private void ApplyProxy(ClientWebSocketOptions options)
    {
        var cfg = _config.Config.CloudServerConfig;

        var proxy = cfg.ProxyConfig;
        if (proxy is { Enabled: true, Address.Length: > 0 } && proxy.Port > 0)
        {
            var webProxy = new WebProxy(new Uri($"http://{proxy.Address}:{proxy.Port}"));
            if (!string.IsNullOrEmpty(proxy.Username))
                webProxy.Credentials = new NetworkCredential(proxy.Username, proxy.Password ?? "");
            options.Proxy = webProxy;
        }
    }


    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            _cts?.Dispose();
            _cts = null;
        }
        _http?.Dispose();
        lock (_retiredHttpClients)
        {
            foreach (var client in _retiredHttpClients) { try { client.Dispose(); } catch { } }
            _retiredHttpClients.Clear();
        }
        _reconnectGate?.Dispose();
        GC.SuppressFinalize(this);
    }
}

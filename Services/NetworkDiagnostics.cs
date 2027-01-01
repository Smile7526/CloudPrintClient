using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using CloudPrintClient.Models;

namespace CloudPrintClient.Services;

/**一次网络诊断的完整结果*/
public sealed class NetworkDiagnosis
{
    /**逐项检测结果，顺序即排查顺序*/
    public List<DiagnosticItem> Items { get; } = new();
    /**链路是否正常，忽略业务状态*/
    public bool NetworkOk { get; set; }
    /**结论与处理建议*/
    public string Conclusion { get; set; } = "";
    public string Target { get; set; } = "";

    /**多行文本，用于日志与上报*/
    public string ToText()
        => Conclusion + Environment.NewLine + string.Join(Environment.NewLine, Items.Select(i => $"[{i.Status}] {i.Name}: {i.Detail}"));
}

/**分层网络诊断，只读不改配置*/
public static class NetworkDiagnostics
{
    private const int PingTimeoutMs = 1000;
    private const int DnsTimeoutMs = 3000;
    private const int TcpTimeoutMs = 3000;
    private const int HttpTimeoutMs = 5000;
    private const int ProxyHttpTimeoutMs = 8000;

    /**按类型与关键字识别虚拟网卡*/
    private static bool IsVirtualNic(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp
            or NetworkInterfaceType.Loopback or NetworkInterfaceType.Unknown)
            return true;
        string text = (nic.Name + " " + nic.Description).ToLowerInvariant();
        return _virtualKeywords.Any(k => text.Contains(k));
    }

    private static readonly string[] _virtualKeywords =
        { "virtual", "wintun", "tap-", "tun ", "vpn", "hyper-v", "vmware", "virtualbox", "mihomo", "clash", "loopback" };

    public static async Task<NetworkDiagnosis> RunAsync(CloudServerConfig cfg)
    {
        var d = new NetworkDiagnosis { Target = cfg.HttpBaseUrl };
        string host = cfg.Host;
        bool hostIsIp = IPAddress.TryParse(host, out var hostIp);

        /**检测已连接IPv4网卡*/
        string? localIp = null;
        IPAddress? gateway = null;
        var nics = new List<string>();
        try
        {
            /**物理网卡优先取IP与网关*/
            var orderedNics = NetworkInterface.GetAllNetworkInterfaces()
                .OrderBy(n => IsVirtualNic(n) ? 1 : 0);
            foreach (var nic in orderedNics)
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                var v4 = props.UnicastAddresses
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address))
                    .Select(u => u.Address).FirstOrDefault();
                if (v4 == null) continue;
                localIp ??= v4.ToString();
                var gw = props.GatewayAddresses
                    .Select(g => g.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (gateway == null && gw != null) gateway = gw;
                nics.Add($"{nic.Name} {v4}");
            }
        }
        catch (Exception ex)
        {
            d.Items.Add(new DiagnosticItem { Name = "本机网卡", Status = "fail", Detail = $"读取网卡信息失败: {ex.Message}" });
        }
        if (d.Items.Count == 0)
        {
            d.Items.Add(new DiagnosticItem
            {
                Name = "本机网卡",
                Status = localIp == null ? "fail" : "pass",
                Detail = localIp == null ? "没有已连接并获取到 IPv4 地址的网卡（请检查网线 / Wi-Fi / DHCP）" : string.Join("；", nics)
            });
        }

        /**网关通说明局域网正常*/
        if (gateway == null)
            d.Items.Add(new DiagnosticItem { Name = "网关连通", Status = "skip", Detail = "未获取到默认网关（可能是点对点 / 虚拟网卡环境）" });
        else
        {
            string result;
            try
            {
                using var ping = new Ping();
                PingReply? reply = null;
                /**网关可能丢包，重试一次*/
                for (int i = 0; i < 2 && reply?.Status != IPStatus.Success; i++)
                    reply = await ping.SendPingAsync(gateway, PingTimeoutMs);
                result = reply?.Status == IPStatus.Success
                    ? $"网关 {gateway} 可达（{reply.RoundtripTime}ms）"
                    : $"网关 {gateway} 不可达（{reply?.Status}），请检查本机到路由器 / 交换机的连接";
                d.Items.Add(new DiagnosticItem { Name = "网关连通", Status = reply?.Status == IPStatus.Success ? "pass" : "warn", Detail = result });
            }
            catch (Exception ex)
            {
                d.Items.Add(new DiagnosticItem { Name = "网关连通", Status = "warn", Detail = $"网关 {gateway} Ping 失败: {ex.Message}" });
            }
        }

        IPAddress[]? resolved = null;
        string dnsError = "";
        string tcpError = "";
        if (string.IsNullOrWhiteSpace(host))
        {
            d.Items.Add(new DiagnosticItem { Name = "DNS 解析", Status = "fail", Detail = "服务器地址未配置" });
            dnsError = "服务器地址未配置，请到「云服务配置」页填写";
        }
        else if (hostIsIp)
        {
            resolved = new[] { hostIp! };
            d.Items.Add(new DiagnosticItem { Name = "DNS 解析", Status = "pass", Detail = $"服务器地址为 IP（{host}），无需域名解析" });
        }
        else
        {
            try
            {
                var lookup = Dns.GetHostAddressesAsync(host);
                var done = await Task.WhenAny(lookup, Task.Delay(DnsTimeoutMs));
                if (done != lookup)
                {
                    d.Items.Add(new DiagnosticItem { Name = "DNS 解析", Status = "fail", Detail = $"域名 {host} 解析超时（{DnsTimeoutMs}s），DNS 服务器无响应" });
                    dnsError = $"域名 {host} 解析超时：请检查本机 DNS 服务器设置是否可达";
                }
                else
                {
                    var all = await lookup;
                    /**IPv4优先，映射后去重*/
                    resolved = all.Select(a => a.MapToIPv4()).Distinct().ToArray();
                    if (resolved.Length == 0)
                        throw new SocketException((int)SocketError.HostNotFound);
                    string servers = string.Join(",", NetworkInterface.GetAllNetworkInterfaces()
                        .Where(n => n.OperationalStatus == OperationalStatus.Up)
                        .SelectMany(n => n.GetIPProperties().DnsAddresses)
                        .Where(a => a.AddressFamily == AddressFamily.InterNetwork).Distinct().Select(a => a.ToString()));
                    d.Items.Add(new DiagnosticItem
                    {
                        Name = "DNS 解析",
                        Status = "pass",
                        Detail = $"{host} → {string.Join(",", resolved.Select(a => a.ToString()))}" + (servers.Length > 0 ? $"（DNS 服务器 {servers}）" : "")
                    });
                }
            }
            catch (SocketException ex)
            {
                string why = ex.SocketErrorCode switch
                {
                    SocketError.HostNotFound => "域名不存在或未在 DNS 服务器登记",
                    SocketError.TryAgain => "DNS 服务器暂时无法解析（无响应或递归查询失败）",
                    SocketError.TimedOut => "DNS 查询超时",
                    _ => ex.SocketErrorCode.ToString()
                };
                d.Items.Add(new DiagnosticItem { Name = "DNS 解析", Status = "fail", Detail = $"域名 {host} 解析失败：{why}" });
                dnsError = $"域名 {host} 解析失败（{why}）：请检查服务器地址拼写，或本机 DNS 能否解析该域名";
            }
            catch (Exception ex)
            {
                d.Items.Add(new DiagnosticItem { Name = "DNS 解析", Status = "fail", Detail = $"域名 {host} 解析异常: {ex.Message}" });
                dnsError = $"域名 {host} 解析异常（{ex.Message}）";
            }
        }

        /**检测服务器端口TCP连通*/
        bool tcpOk = false;
        if (resolved != null && resolved.Length > 0)
        {
            string? lastError = null;
            foreach (var addr in resolved)
            {
                var ip = addr.MapToIPv4();
                try
                {
                    using var tcp = new TcpClient();
                    var connect = tcp.ConnectAsync(ip, cfg.Port);
                    var done = await Task.WhenAny(connect, Task.Delay(TcpTimeoutMs));
                    if (done != connect)
                    {
                        lastError = $"{ip}:{cfg.Port} 连接超时（{TcpTimeoutMs}s）：地址不可达或被防火墙丢包";
                        continue;
                    }
                    await connect;
                    tcpOk = true;
                    d.Items.Add(new DiagnosticItem { Name = "端口连通", Status = "pass", Detail = $"{ip}:{cfg.Port} 可建立 TCP 连接" });
                    break;
                }
                catch (SocketException ex)
                {
                    lastError = ex.SocketErrorCode == SocketError.ConnectionRefused
                        ? $"{ip}:{cfg.Port} 连接被拒绝：该端口没有服务监听（请确认端口填写正确、服务端已启动）"
                        : $"{ip}:{cfg.Port} 连接失败：{ex.SocketErrorCode}";
                }
                catch (Exception ex)
                {
                    lastError = $"{ip}:{cfg.Port} 连接异常: {ex.Message}";
                }
            }
            if (!tcpOk)
            {
                d.Items.Add(new DiagnosticItem { Name = "端口连通", Status = "fail", Detail = lastError ?? "无法连接服务器端口" });
                tcpError = lastError ?? "无法连接服务器端口";
            }
        }
        else if (dnsError.Length == 0)
            d.Items.Add(new DiagnosticItem { Name = "端口连通", Status = "skip", Detail = "服务器地址无法解析，跳过" });

        /**直连Ping接口，不走代理*/
        bool httpFailed = false;
        if (tcpOk)
        {
            try
            {
                using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(HttpTimeoutMs) };
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{cfg.HttpBaseUrl}/api/client/ping");
                OriginPolicy.Authorize(cfg, req);
                using var resp = await http.SendAsync(req);
                string status = (int)resp.StatusCode switch
                {
                    401 or 403 => "服务器可达，但 Token 鉴权失败（请更新 Token）",
                    404 => "服务器可达（未提供 /api/client/ping，不影响）",
                    >= 300 and < 400 => $"服务器把接口重定向到 {resp.Headers.Location}（可能是登录页，未开放设备接口）",
                    _ when resp.IsSuccessStatusCode => "服务器接口正常响应",
                    _ => $"服务器返回异常状态码 {(int)resp.StatusCode}"
                };
                d.Items.Add(new DiagnosticItem { Name = "HTTP 接口", Status = resp.IsSuccessStatusCode || (int)resp.StatusCode == 404 ? "pass" : "warn", Detail = status });
            }
            catch (Exception ex)
            {
                /**端口通但无HTTP响应原因*/
                httpFailed = true;
                d.Items.Add(new DiagnosticItem { Name = "HTTP 接口", Status = "warn", Detail = $"服务器端口可连接，但 HTTP 请求没有得到响应（{ex.Message}）；请检查是否有代理软件 / 防火墙拦截，以及服务端进程是否正常" });
            }
        }
        else
            d.Items.Add(new DiagnosticItem { Name = "HTTP 接口", Status = "skip", Detail = "端口不通，跳过" });

        /**检测代理端口与转发可用*/
        bool proxyOk = true;
        var proxy = cfg.ProxyConfig;
        if (proxy is { Enabled: true })
        {
            proxyOk = false;
            if (string.IsNullOrWhiteSpace(proxy.Address) || proxy.Port <= 0)
                d.Items.Add(new DiagnosticItem { Name = "代理可用性", Status = "fail", Detail = "已启用代理但地址 / 端口未填写" });
            else
            {
                try
                {
                    var proxyUri = new Uri($"http://{proxy.Address}:{proxy.Port}");
                    var proxyHost = proxyUri.Host;
                    var addresses = IPAddress.TryParse(proxyHost, out var pIp)
                        ? new[] { pIp }
                        : await Dns.GetHostAddressesAsync(proxyHost);
                    var target = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                        ?? addresses.FirstOrDefault();
                    if (target == null) throw new SocketException((int)SocketError.HostNotFound);
                    using var tcp = new TcpClient();
                    var connect = tcp.ConnectAsync(target, proxy.Port);
                    var done = await Task.WhenAny(connect, Task.Delay(TcpTimeoutMs));
                    if (done != connect) throw new TimeoutException($"代理 {proxy.Address}:{proxy.Port} 连接超时");
                    await connect;

                    var handler = new HttpClientHandler
                    {
                        Proxy = new WebProxy(proxyUri)
                        {
                            Credentials = string.IsNullOrEmpty(proxy.Username) ? null : new NetworkCredential(proxy.Username, proxy.Password ?? "")
                        },
                        UseProxy = true
                    };
                    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(ProxyHttpTimeoutMs) };
                    using var resp = await http.GetAsync($"{cfg.HttpBaseUrl}/api/client/ping");
                    proxyOk = true;
                    d.Items.Add(new DiagnosticItem { Name = "代理可用性", Status = "pass", Detail = $"代理 {proxy.Address}:{proxy.Port} 可用（经代理访问服务器返回 HTTP {(int)resp.StatusCode}）" });
                }
                catch (Exception ex)
                {
                    d.Items.Add(new DiagnosticItem { Name = "代理可用性", Status = "fail", Detail = $"代理 {proxy.Address}:{proxy.Port} 不可用: {ex.Message}" });
                }
            }
        }
        else
            d.Items.Add(new DiagnosticItem { Name = "代理可用性", Status = "skip", Detail = "未启用代理" });

        /**按顺序取首个失败环节*/
        d.NetworkOk = localIp != null && dnsError.Length == 0 && tcpOk && proxyOk;
        d.Conclusion = !d.NetworkOk
            ? dnsError.Length > 0 ? dnsError
              : tcpError.Length > 0 ? tcpError
              : localIp == null ? "本机没有可用的网络连接，请检查网线 / Wi-Fi"
              : "代理不可用，请检查代理服务地址、端口与认证信息"
            : httpFailed
                ? "网络可连接到服务器端口，但服务端没有返回 HTTP 响应：请检查服务端进程是否正常，以及是否有代理软件 / 防火墙拦截"
                : $"网络链路正常（本机 {localIp} → {host}:{cfg.Port}{(proxy is { Enabled: true } ? "（经代理）" : "")}），连接将自动恢复；若仍连不上，请检查服务端状态与 Token";
        return d;
    }
}

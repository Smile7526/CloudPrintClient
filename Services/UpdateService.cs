using CloudPrintClient.Utils;
using Newtonsoft.Json;

namespace CloudPrintClient.Services;

/**版本检查接口响应*/
public class UpdateVersionInfo
{
    public bool HasUpdate { get; set; }
    public bool ForceUpdate { get; set; }
    public string Version { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string Signature { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
}

/**只检查版本，不下载或执行安装包*/
public class UpdateService
{
    private readonly ConfigService _config;
    private readonly CloudConnectionService _cloud;
    /**读取客户端程序集版本，避免测试宿主*/
    private static readonly Version ClientVersion = typeof(UpdateService).Assembly.GetName().Version!;
    public static string CurrentVersion { get; } = ClientVersion.ToString(3);

    public static bool IsNewerVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value!.Trim();
        if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase)) text = text.Substring(1);
        if (text.Any(c => c != '.' && (c < '0' || c > '9'))) return false;
        return Version.TryParse(text, out var target) && target.Build >= 0 && target > ClientVersion;
    }

    /**发现可选更新，提示托盘气泡*/
    public event Action<UpdateVersionInfo>? OptionalUpdateAvailable;
    /**发现强制更新，弹窗阻断*/
    public event Action<UpdateVersionInfo>? ForceUpdateRequired;

    public UpdateService(ConfigService config, CloudConnectionService cloud, TaskQueueService? tasks = null)
    {
        _config = config;
        _cloud = cloud;
    }

    public async Task<UpdateVersionInfo?> CheckAsync()
    {
        try
        {
            var cfg = _config.Config.CloudServerConfig;
            if (string.IsNullOrEmpty(cfg.Host)) return null;
            if (!OriginPolicy.IsOrigin(cfg.HttpBaseUrl, cfg.IsIntranetDeployment))
            {
                Log.Warn("Update", "当前部署模式与服务器协议不匹配，跳过版本检查");
                return null;
            }
            using var http = _cloud.BuildHttpClient(TimeSpan.FromSeconds(15));
            string url = $"{cfg.HttpBaseUrl}/api/client/version?clientId={Uri.EscapeDataString(_config.Config.ClientId)}&currentVersion={CurrentVersion}";
            using var resp = await http.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn("Update", $"版本检查失败: HTTP {(int)resp.StatusCode}");
                return null;
            }
            /**限长读取防OOM，超长忽略本次*/
            string? body = await LimitedRead.ReadStringAsync(resp.Content, 64 * 1024);
            if (body == null)
            {
                Log.Warn("Update", "版本检查响应体异常（超长），已忽略本次检查结果");
                return null;
            }
            var info = Json.Deserialize<UpdateVersionInfo>(body);
            if (info == null) return null;

            /**版本不高于本地则忽略，不降级*/
            if (info.HasUpdate && !IsNewerVersion(info.Version))
            {
                Log.Warn("Update", "服务端返回的目标版本无效或不高于本地，忽略此次升级");
                info.HasUpdate = info.ForceUpdate = false;
                return info;
            }
            if (info.HasUpdate)
            {
                Log.Info("Update", $"发现新版本 {info.Version}（force={info.ForceUpdate}）: {info.ReleaseNotes}");
                if (info.ForceUpdate) ForceUpdateRequired?.Invoke(info);
                else OptionalUpdateAvailable?.Invoke(info);
            }
            else
            {
                Log.Info("Update", "当前已是最新版本");
            }
            return info;
        }
        catch (Exception ex)
        {
            Log.Warn("Update", $"版本检查异常: {ex.Message}");
            return null;
        }
    }

    // 保留兼容方法，但无论 forceUpdate、摘要或 URL 如何，均不下载或启动进程。
    public Task<string> DownloadAndInstallAsync(UpdateVersionInfo info, IProgress<double>? progress = null) =>
        Task.FromResult("自动安装已禁用：尚未实现可信发布者签名验证，请通过管理员核验后手动升级。");
}

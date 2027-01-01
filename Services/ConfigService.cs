using CloudPrintClient.Models;
using CloudPrintClient.Utils;
using Newtonsoft.Json;

namespace CloudPrintClient.Services;

/**配置JSON序列化设置*/
public static class ConfigJson
{
    public static readonly JsonSerializerSettings Settings = new()
    {
        Formatting = Formatting.Indented,
        ObjectCreationHandling = ObjectCreationHandling.Replace
    };
}

public enum ConfigLoadStatus
{
    Loaded,
    CreatedDefault,
    CorruptedReset,
    /**签名失败待用户确认*/
    SignatureFail
}

/**签名失败详情*/
public class SignatureFailInfo
{
    /**失败原因标识*/
    public string Reason { get; set; } = "";
    /**机器指纹摘要*/
    public string FingerprintDigest { get; set; } = "";
}

/**配置持久化服务*/
public class ConfigService
{
    private readonly object _lock = new();
    private readonly string _configPath;
    private readonly string _sigPath;

    public ConfigService() : this(AppPaths.ConfigFile, AppPaths.ConfigSigFile) { }

    internal ConfigService(string configPath, string sigPath)
    {
        _configPath = configPath;
        _sigPath = sigPath;
    }

    private System.Threading.Timer? _debounceTimer;
    private volatile bool _debouncePending;

    public AppConfig Config { get; private set; } = new();
    /**配置保存完成事件*/
    public event Action? ConfigSaved;

    /**待处理签名问题*/
    public SignatureFailInfo? PendingSignatureIssue { get; private set; }

    public ConfigLoadStatus Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_configPath))
            {
                Config = AppConfig.CreateDefault();
                SaveLocked();
                Log.Info("Config", $"首次启动，生成默认配置。ClientId={Config.ClientId}");
                return ConfigLoadStatus.CreatedDefault;
            }

            string raw;
            try { raw = File.ReadAllText(_configPath); }
            catch (Exception ex)
            {
                Log.Error("Config", "配置文件读取失败，重置默认", ex: ex);
                Config = AppConfig.CreateDefault();
                SaveLocked();
                return ConfigLoadStatus.CorruptedReset;
            }

            /**先解析以取得ClientId*/
            AppConfig? parsed = null;
            try { parsed = JsonConvert.DeserializeObject<AppConfig>(raw, ConfigJson.Settings); }
            catch { }

            if (parsed == null || string.IsNullOrEmpty(parsed.ClientId))
            {
                Log.Error("Config", "配置文件损坏（JSON 非法或缺少 ClientId），重置默认");
                Config = AppConfig.CreateDefault();
                SaveLocked();
                return ConfigLoadStatus.CorruptedReset;
            }

            /**签名失败交由用户确认*/
            bool sigFileExists = File.Exists(_sigPath);
            /**读取失败按签名丢失*/
            string sig = sigFileExists ? (ReadTextQuietly(_sigPath)?.Trim() ?? "") : "";
            bool sigMissing = !sigFileExists || string.IsNullOrWhiteSpace(sig);
            bool signatureOk = !sigMissing && SecurityHelper.VerifySignature(raw, parsed.ClientId, sig);

            if (!signatureOk && TryRecoverInterruptedSave(raw, parsed.ClientId))
            {
                signatureOk = true;
                Log.Warn("Config", "检测到上次保存配置被中断（签名文件未更新），已用配套签名自动修复，无需人工处理");
            }

            if (!signatureOk)
            {
                Log.Error("Config", sigMissing
                    ? "配置签名文件（app.json.sig）丢失或为空"
                    : "配置文件签名校验失败（可能硬件变更、被篡改或复制到其他机器）");
                PendingSignatureIssue = new SignatureFailInfo
                {
                    Reason = sigMissing ? "signatureFileMissing" : "signatureMismatch",
                    FingerprintDigest = SecurityHelper.FingerprintDigest()
                };
                Config = parsed;
                return ConfigLoadStatus.SignatureFail;
            }

            bool repaired = PrepareForUse(parsed);

            Config = parsed;
            if (repaired) SaveLocked(); /**修复后立即落盘*/
            Log.Info("Config", "配置加载成功" + (repaired ? "（已自动修复历史数据异常）" : ""));
            return ConfigLoadStatus.Loaded;
        }
    }

    /**修复历史遗留配置*/
    internal static bool PrepareForUse(AppConfig parsed, bool requireCredentials = false)
    {
        string Decode(string stored)
        {
            var value = SecurityHelper.DecryptValue(stored);
            if (requireCredentials && !string.IsNullOrEmpty(stored) && string.IsNullOrEmpty(value))
                throw new InvalidDataException("凭据无法解密，请使用原 Windows 账户或重置配置。");
            return value;
        }
        parsed.CloudServerConfig ??= new CloudServerConfig();
        var cloud = parsed.CloudServerConfig;
        cloud.ProxyConfig ??= new ProxyConfig();
        cloud.Token = Decode(cloud.Token);
        cloud.ProxyConfig.Password = Decode(cloud.ProxyConfig.Password);
        cloud.DownloadAuthHeader = Decode(cloud.DownloadAuthHeader);
        return NormalizeConfig(parsed);
    }

    public static bool NormalizeConfig(AppConfig cfg)
    {
        bool changed = false;
        if (cfg.CloudServerConfig == null)
        {
            cfg.CloudServerConfig = new CloudServerConfig();
            changed = true;
        }
        var cloud = cfg.CloudServerConfig;
        string mode = string.Equals(cloud.DeploymentMode, CloudServerConfig.DeploymentIntranet, StringComparison.OrdinalIgnoreCase)
            ? CloudServerConfig.DeploymentIntranet : CloudServerConfig.DeploymentPublic;
        if (!string.Equals(cloud.DeploymentMode, mode, StringComparison.Ordinal))
        {
            cloud.DeploymentMode = mode;
            changed = true;
        }
        if (cloud.AllowUntrustedCertificate)
        {
            cloud.AllowUntrustedCertificate = false;
            changed = true;
        }
        bool allowHttp = mode == CloudServerConfig.DeploymentIntranet;
        var cleanedOrigins = (cloud.DownloadAllowedOrigins ?? Array.Empty<string>())
            .Select(o => (o ?? "").Trim().TrimEnd('/'))
            .Where(o => o.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(o => OriginPolicy.IsOrigin(o, allowHttp))
            .ToArray();
        if (cloud.DownloadAllowedOrigins == null || !cleanedOrigins.SequenceEqual(cloud.DownloadAllowedOrigins, StringComparer.Ordinal))
        {
            cloud.DownloadAllowedOrigins = cleanedOrigins;
            changed = true;
        }

        /**纸张列表判空去重*/
        if (cfg.CustomPaperSizes == null)
        {
            cfg.CustomPaperSizes = new List<CustomPaperSize>();
            changed = true;
        }
        var papers = cfg.CustomPaperSizes;
        if (papers.Count > 1)
        {
            var dedup = new List<CustomPaperSize>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = papers.Count - 1; i >= 0; i--) /**倒序遍历保留末条*/
            {
                var p = papers[i];
                if (string.IsNullOrWhiteSpace(p.Name)) { changed = true; continue; }
                if (!seen.Add(p.Name.Trim())) { changed = true; continue; }
                dedup.Insert(0, p);
            }
            if (changed)
            {
                Log.Warn("Config", $"检测到自定义纸张列表存在重复项（{papers.Count} → {dedup.Count} 条），已自动去重：" +
                                   "这是 v2.2 旧版反序列化缺陷导致的历史数据");
                cfg.CustomPaperSizes = dedup;
            }
        }

        /**升级旧默认纸张*/
        if (cfg.CustomPaperSizes.Count == 1
            && string.Equals(cfg.CustomPaperSizes[0].Name, AppConfig.LegacyDefaultPaperName, StringComparison.OrdinalIgnoreCase))
        {
            Log.Warn("Config", $"检测到仍是旧默认纸张 {AppConfig.LegacyDefaultPaperName}，已升级为新的默认纸张集：" +
                               string.Join(" / ", AppConfig.CreateDefault().CustomPaperSizes.Select(p => p.Name)));
            cfg.CustomPaperSizes = AppConfig.CreateDefault().CustomPaperSizes;
            changed = true;
        }

        /**收敛文件保留天数*/
        if (cfg.PrintFileRetentionDays < 0 || cfg.PrintFileRetentionDays > 365)
        {
            int clamped = RuntimeCompat.Clamp(cfg.PrintFileRetentionDays, 0, 365);
            Log.Warn("Config", $"打印文件保留天数越界（{cfg.PrintFileRetentionDays}），已收敛为 {clamped}（合法范围 0-365）");
            cfg.PrintFileRetentionDays = clamped;
            changed = true;
        }

        /**收敛卡住判定时长*/
        if (cfg.SelfHeal == null)
        {
            cfg.SelfHeal = new SelfHealConfig();
            changed = true;
        }
        if (cfg.SelfHeal.StuckJobMinutes < 0 || cfg.SelfHeal.StuckJobMinutes > 120)
        {
            int clamped = RuntimeCompat.Clamp(cfg.SelfHeal.StuckJobMinutes, 0, 120);
            Log.Warn("Config", $"卡住作业判定时长越界（{cfg.SelfHeal.StuckJobMinutes} 分钟），已收敛为 {clamped}（合法范围 0-120）");
            cfg.SelfHeal.StuckJobMinutes = clamped;
            changed = true;
        }

        /**整理打印机池配置*/
        if (NormalizePrinterPool(cfg))
            changed = true;

        return changed;
    }

    /**整理打印机池*/
    public static bool NormalizePrinterPool(AppConfig cfg)
    {
        bool changed = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<PrinterBindConfig>();
        foreach (var p in cfg.PrinterBind)
        {
            if (string.IsNullOrWhiteSpace(p.DevicePath) || !seen.Add(p.DevicePath.Trim())) { changed = true; continue; }
            p.DevicePath = p.DevicePath.Trim();
            p.ColorMode = p.ColorMode?.Trim() ?? "";
            p.Duplex = p.Duplex?.Trim() ?? "";
            if (p.Priority < 0 || p.Priority > 99) { p.Priority = RuntimeCompat.Clamp(p.Priority, 0, 99); changed = true; }
            kept.Add(p);
        }
        if (kept.Count != cfg.PrinterBind.Count) { changed = true; cfg.PrinterBind = kept; }

        int defaults = kept.Count(p => p.IsDefault);
        if (kept.Count > 0 && defaults != 1)
        {
            foreach (var p in kept) p.IsDefault = false;
            kept[0].IsDefault = true;
            changed = true;
        }
        return changed;
    }

    /**签名失败后重置配置*/
    public void ResetAfterSignatureFail()
    {
        lock (_lock)
        {
            var reset = AppConfig.CreateDefault();
            reset.ClientId = Config.ClientId;
            SaveSnapshot(reset);
            Config = reset;
            PendingSignatureIssue = null;
        }
        Log.Warn("Config", "用户确认重置：配置已恢复默认并重新签名（Token/代理密码/打印机绑定已清空）");
    }

    /**立即保存并签名*/
    public void Save(bool raiseSavedEvent = true)
    {
        lock (_lock) { SaveLocked(); }
        if (raiseSavedEvent) ConfigSaved?.Invoke();
    }

    /**防抖保存配置*/
    public void SaveDebounced()
    {
        lock (_lock)
        {
            if (_closing) return;
            _debouncePending = true;
            _debounceTimer ??= new System.Threading.Timer(_ =>
            {
                try
                {
                    lock (_lock)
                    {
                        if (!_debouncePending || _closing) return;
                        SaveLocked();
                        _debouncePending = false;
                    }
                    ConfigSaved?.Invoke();
                }
                catch (Exception ex) { Log.Error("Config", "防抖保存失败", ex: ex); }
            });
            _debounceTimer.Change(2000, Timeout.Infinite);
        }
    }

    private bool _closing;
    internal void StopSaving()
    {
        lock (_lock)
        {
            _closing = true;
            _debounceTimer?.Dispose();
            if (_debouncePending) SaveLocked();
            _debouncePending = false;
        }
    }

    /**静默读取文本文件*/
    private static string? ReadTextQuietly(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex)
        {
            Log.Warn("Config", $"读取文件失败（按不存在处理）: {Path.GetFileName(path)} - {ex.Message}");
            return null;
        }
    }

    /**恢复中断保存的签名*/
    private bool TryRecoverInterruptedSave(string raw, string clientId)
    {
        string sigTmp = _sigPath + ".tmp";
        try
        {
            string? pendingSig = ReadTextQuietly(sigTmp)?.Trim();
            if (string.IsNullOrWhiteSpace(pendingSig)) return false;
            if (!SecurityHelper.VerifySignature(raw, clientId, pendingSig!)) return false;

            ReplaceOrMove(sigTmp, _sigPath);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Config", $"修复被中断的配置保存失败: {ex.Message}");
            return false;
        }
    }

    private static void ReplaceOrMove(string source, string destination)
    {
        if (File.Exists(destination))
            File.Replace(source, destination, null);
        else
            File.Move(source, destination);
    }

    private static AppConfig CloneConfig(AppConfig config) =>
        JsonConvert.DeserializeObject<AppConfig>(JsonConvert.SerializeObject(config, ConfigJson.Settings), ConfigJson.Settings)
            ?? throw new InvalidDataException("无法复制配置");

    private void SaveLocked()
    {
        if (PendingSignatureIssue != null) throw new InvalidOperationException("配置尚未通过签名确认");
        SaveSnapshot(Config);
    }

    private void SaveSnapshot(AppConfig source)
    {
        var snapshot = CloneConfig(source);
        var cloud = snapshot.CloudServerConfig;
        cloud.Token = SecurityHelper.EncryptValue(cloud.Token ?? "");
        cloud.ProxyConfig.Password = SecurityHelper.EncryptValue(cloud.ProxyConfig.Password ?? "");
        cloud.DownloadAuthHeader = SecurityHelper.EncryptValue(cloud.DownloadAuthHeader ?? "");

        string json = JsonConvert.SerializeObject(snapshot, ConfigJson.Settings);

        /**先写临时文件再替换*/
        string tmp = _configPath + ".tmp";
        File.WriteAllText(tmp, json);

        string sig = SecurityHelper.ComputeSignature(json, snapshot.ClientId);
        string sigTmp = _sigPath + ".tmp";
        File.WriteAllText(sigTmp, sig);

        ReplaceOrMove(tmp, _configPath);
        ReplaceOrMove(sigTmp, _sigPath);
    }

    /**保留配置重算签名*/
    public void RecomputeSignature()
    {
        lock (_lock)
        {
            if (PendingSignatureIssue == null) return;
            var trusted = CloneConfig(Config);
            PrepareForUse(trusted, requireCredentials: true);
            SaveSnapshot(trusted);
            Config = trusted;
            PendingSignatureIssue = null;
        }
        Log.Warn("Config", "用户选择保留配置并重算签名：当前配置已重新落盘并签发新的 HMAC 签名");
    }

    /**导出非敏感配置*/
    public void Export(string path)
    {
        lock (_lock)
        {
            var snapshot = JsonConvert.DeserializeObject<AppConfig>(JsonConvert.SerializeObject(Config, ConfigJson.Settings), ConfigJson.Settings)!;
            /**剥离导出敏感字段*/
            snapshot.CloudServerConfig.Token = "";
            snapshot.CloudServerConfig.ProxyConfig.Password = "";
            snapshot.CloudServerConfig.ProxyConfig.Username = "";
            /**清除下载鉴权头*/
            snapshot.CloudServerConfig.DownloadAuthHeader = "";
            string payload = JsonConvert.SerializeObject(snapshot, ConfigJson.Settings);
            var backup = new ConfigBackup
            {
                Payload = payload,
                Signature = SecurityHelper.ComputeSignature(payload, snapshot.ClientId),
                ExportedAt = DateTime.UtcNow
            };
            File.WriteAllText(path, JsonConvert.SerializeObject(backup, ConfigJson.Settings));
        }
        Log.Info("Config", $"配置已导出（不含 Token/代理密码等敏感字段）: {Log.Sanitize(path)}");
    }

    /**导入配置并校验*/
    public bool Import(string path, out string error)
    {
        error = "";
        try
        {
            var backup = JsonConvert.DeserializeObject<ConfigBackup>(File.ReadAllText(path), ConfigJson.Settings);
            if (backup == null || string.IsNullOrEmpty(backup.Payload)) { error = "备份文件格式不正确"; return false; }

            var parsed = JsonConvert.DeserializeObject<AppConfig>(backup.Payload, ConfigJson.Settings);
            if (parsed == null || string.IsNullOrEmpty(parsed.ClientId)) { error = "备份内容不合法"; return false; }

            /**同机导入校验签名*/
            if (parsed.ClientId == Config.ClientId && !SecurityHelper.VerifySignature(backup.Payload, parsed.ClientId, backup.Signature ?? ""))
            {
                error = "备份文件签名校验失败";
                return false;
            }

            // 备份不携带凭据，导入时也不得接收备份内附加的凭据。
            parsed.CloudServerConfig ??= new CloudServerConfig();
            parsed.CloudServerConfig.ProxyConfig ??= new ProxyConfig();
            parsed.CloudServerConfig.Token = "";
            parsed.CloudServerConfig.ProxyConfig.Username = "";
            parsed.CloudServerConfig.ProxyConfig.Password = "";
            parsed.CloudServerConfig.DownloadAuthHeader = "";
            NormalizeConfig(parsed);
            lock (_lock)
            {
                if (PendingSignatureIssue != null) throw new InvalidOperationException("须先处理签名告警");
                SaveSnapshot(parsed);
                Config = parsed;
            }
            ConfigSaved?.Invoke();
            Log.Info("Config", "配置导入成功（Token/代理凭据/下载鉴权头需手动补填）");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error("Config", "配置导入失败", ex: ex);
            return false;
        }
    }
}

public class ConfigBackup
{
    public string Payload { get; set; } = "";
    public string? Signature { get; set; }
    public DateTime ExportedAt { get; set; }
}

using Newtonsoft.Json;

namespace CloudPrintClient.Models;

/**应用配置根对象*/
public class AppConfig
{
    public string ClientId { get; set; } = "";
    public CloudServerConfig CloudServerConfig { get; set; } = new();
    /**打印机池：默认与备用*/
    public List<PrinterBindConfig> PrinterBind { get; set; } = new();
    /**多打印机路由与故障切换*/
    public PrinterRoutingConfig PrinterRouting { get; set; } = new();
    /**自愈策略配置*/
    public SelfHealConfig SelfHeal { get; set; } = new();
    public LocalPrintParam LocalPrintParam { get; set; } = new();
    public bool AllowCloudOverrideParam { get; set; } = false;
    public bool EnablePrintCompletionConfirm { get; set; } = false;
    public bool AutoStart { get; set; } = true;

    /**运行时策略*/

    /**完成确认超时，超时报unknown*/
    public int PrintCompletionTimeoutMinutes { get; set; } = 5;

    /**可重试故障重试次数，0不重试*/
    public int MaxPrintRetries { get; set; } = 2;

    /**重试退避基数秒，第N次等N倍*/
    public int PrintRetryBackoffSeconds { get; set; } = 5;

    /**中断任务策略：默认skip不重放*/
    public string InterruptedTaskPolicy { get; set; } = "skip";

    /**已处理台账保留小时数，超期淘汰*/
    public int TaskLedgerTtlHours { get; set; } = 24;

    /**已处理台账容量上限，淘汰最旧*/
    public int TaskLedgerCapacity { get; set; } = 10000;

    /**硬超时后判驱动卡死并阻塞队列*/
    public int PrintHardTimeoutMinutes { get; set; } = 30;

    /**文件保留天数，0即打印后删除*/
    public int PrintFileRetentionDays { get; set; } = 0;

    /**自定义纸张，Replace防集合追加*/
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<CustomPaperSize> CustomPaperSizes { get; set; } = CreateDefaultPaperSizes();

    /**默认纸张集（241mm宽三种）*/
    public static List<CustomPaperSize> CreateDefaultPaperSizes() => new()
    {
        new CustomPaperSize { Name = "241x280mm", WidthMm = 241, HeightMm = 280, Description = "241×280mm" },
        new CustomPaperSize { Name = "241x140mm", WidthMm = 241, HeightMm = 140, Description = "241×140mm" },
        new CustomPaperSize { Name = "241x93mm", WidthMm = 241, HeightMm = 93, Description = "241×93mm" }
    };

    /**旧版默认纸张标识，仅用于配置迁移*/
    public const string LegacyDefaultPaperName = "240x140mm";

    /**日志格式：Text或Json结构化*/
    public string LogFormat { get; set; } = "Text";
    /**日志级别，可运行时修改*/
    public string LogLevel { get; set; } = "Info";
    /**全局热键，占用时提示修改*/
    public string Hotkey { get; set; } = "Ctrl+Alt+P";
    public WindowStateConfig WindowState { get; set; } = new();

    public static AppConfig CreateDefault()
    {
        return new AppConfig
        {
            ClientId = Guid.NewGuid().ToString("D"),
            CloudServerConfig = new CloudServerConfig(),
            PrinterBind = new List<PrinterBindConfig>(),
            PrinterRouting = new PrinterRoutingConfig(),
            SelfHeal = new SelfHealConfig(),
            LocalPrintParam = new LocalPrintParam(),
            AllowCloudOverrideParam = false,
            EnablePrintCompletionConfirm = false,
            AutoStart = true,
            PrintCompletionTimeoutMinutes = 5,
            MaxPrintRetries = 2,
            PrintRetryBackoffSeconds = 5,
            InterruptedTaskPolicy = "skip",
            TaskLedgerTtlHours = 24,
            TaskLedgerCapacity = 10000,
            PrintHardTimeoutMinutes = 30,
            PrintFileRetentionDays = 0,
            CustomPaperSizes = CreateDefaultPaperSizes(),
            LogFormat = "Text",
            LogLevel = "Info",
            Hotkey = "Ctrl+Alt+P",
            WindowState = new WindowStateConfig()
        };
    }
}

/**云服务配置，密钥DPAPI加密存储*/
public class CloudServerConfig
{
    public const string DeploymentPublic = "Public";
    public const string DeploymentIntranet = "Intranet";

    /**部署模式：公网严格校验，内网允许明文*/
    public string DeploymentMode { get; set; } = DeploymentPublic;
    public string ServerAddr { get; set; } = "";
    public int Port { get; set; } = 8080;
    /**运行时明文，写盘前加密*/
    public string Token { get; set; } = "";
    /**连接模式：WebSocket或轮询*/
    public string ConnectMode { get; set; } = "WebSocket";
    /**轮询间隔毫秒，UI按秒填写*/
    public int PollInterval { get; set; } = 5000;
    /**下载鉴权头，随PDF请求发送*/
    public string DownloadAuthHeader { get; set; } = "";
    /**下载源：公网仅HTTPS，内网可HTTP*/
    public string[] DownloadAllowedOrigins { get; set; } = Array.Empty<string>();
    /**仅兼容旧配置，不允许跳过证书校验*/
    public bool AllowUntrustedCertificate { get; set; } = false;
    public ProxyConfig ProxyConfig { get; set; } = new();

    [JsonIgnore]
    public bool IsIntranetDeployment => string.Equals(DeploymentMode, DeploymentIntranet, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsPublicDeployment => !IsIntranetDeployment;

    [JsonIgnore]
    public bool Secure
    {
        get
        {
            var address = ServerAddr.Trim();
            if (address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || address.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
                return true;
            if (address.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || address.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
                return false;
            return IsPublicDeployment;
        }
    }

    [JsonIgnore]
    public string Host
    {
        get
        {
            var address = ServerAddr.Trim().TrimEnd('/');
            int separator = address.IndexOf("://", StringComparison.Ordinal);
            return separator < 0 ? address : address.Substring(separator + 3);
        }
    }

    [JsonIgnore]
    public string HttpBaseUrl
    {
        get
        {
            var scheme = Secure ? "https" : "http";
            return $"{scheme}://{Host}:{Port}";
        }
    }

    [JsonIgnore]
    public string WebSocketUrl
    {
        get
        {
            var scheme = Secure ? "wss" : "ws";
            return $"{scheme}://{Host}:{Port}/ws/client";
        }
    }
}

public class ProxyConfig
{
    public bool Enabled { get; set; } = false;
    public string Address { get; set; } = "";
    public int Port { get; set; } = 0;
    public string Username { get; set; } = "";
    /**运行时明文，持久化DPAPI加密*/
    public string Password { get; set; } = "";
}

/**打印机池成员与路由属性*/
public class PrinterBindConfig
{
    public string PrinterName { get; set; } = "";
    /**打印机Windows设备路径，绑定依据*/
    public string DevicePath { get; set; } = "";
    public string PrinterIp { get; set; } = "";
    /**是否默认打印机，池中恰好一台*/
    public bool IsDefault { get; set; } = true;

    /**路由属性（全部可选，留空不限）*/

    /**负责的纸张尺寸，空为不限*/
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> PaperSizes { get; set; } = new();
    /**色彩能力，彩色任务不选黑白机*/
    public string ColorMode { get; set; } = "";
    /**双面能力，双面任务不选单面机*/
    public string Duplex { get; set; } = "";
    /**对应taskType的任务类型，空不限*/
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> TaskTypes { get; set; } = new();
    /**匹配优先级，数值大者优先*/
    public int Priority { get; set; } = 0;

    /**路由属性摘要，供界面与日志*/
    [JsonIgnore]
    public string RoutingSummary
    {
        get
        {
            var parts = new List<string>();
            if (PaperSizes.Count > 0) parts.Add("纸张 " + string.Join("/", PaperSizes));
            if (!string.IsNullOrEmpty(ColorMode)) parts.Add(ColorMode == "Color" ? "彩色" : "黑白");
            if (!string.IsNullOrEmpty(Duplex)) parts.Add(Duplex == "Duplex" ? "支持双面" : "仅单面");
            if (TaskTypes.Count > 0) parts.Add("类型 " + string.Join("/", TaskTypes));
            if (Priority != 0) parts.Add($"优先级 {Priority}");
            return parts.Count == 0 ? "不限" : string.Join("；", parts);
        }
    }
}

/**多打印机路由策略*/
public class PrinterRoutingConfig
{
    /**按任务属性自动选机，关则用默认机*/
    public bool AutoRoute { get; set; } = true;
    /**故障时切换到其他可用打印机*/
    public bool FailoverEnabled { get; set; } = true;
    /**忙时切换，连续任务会轮流出纸*/
    public bool FailoverOnBusy { get; set; } = true;
}

/**自愈策略配置，动作均记日志*/
public class SelfHealConfig
{
    /**轮询时清理队列无效作业*/
    public bool QueueAutoClean { get; set; } = false;
    /**卡住判定分钟，0不清理卡住作业*/
    public int StuckJobMinutes { get; set; } = 10;
    /**Spooler停止时自动重启，需管理员*/
    public bool SpoolerAutoRestart { get; set; } = true;
    /**网络异常时自动诊断并记日志*/
    public bool NetworkDiagnose { get; set; } = true;
}

public class LocalPrintParam
{
    public string PaperSize { get; set; } = "A4";          /**纸张尺寸可选值*/
    public string Orientation { get; set; } = "Portrait";  /**方向取值：纵向/横向*/
    public int Copies { get; set; } = 1;                   /**份数范围1-99*/
    public string ColorMode { get; set; } = "Monochrome";  /**色彩：黑白或彩色*/
    public string Duplex { get; set; } = "None";           /**双面：无/长边/短边*/
    public string PageRange { get; set; } = "";            /**页码范围，空为全部*/
    public int PagesPerSheet { get; set; } = 1;            /**每张页数：1/2/4/9*/
    public string ScaleMode { get; set; } = "FitToPaper";  /**缩放：适纸/实际/自定义*/
    public int CustomScalePercent { get; set; } = 100;     /**自定义缩放百分比，10-200*/
}

public class WindowStateConfig
{
    public int Left { get; set; } = 100;
    public int Top { get; set; } = 100;
    public int Width { get; set; } = 960;
    public int Height { get; set; } = 660;
    public int SelectedTab { get; set; } = 0;
}

/**自定义纸张，Name匹配云端标识*/
public class CustomPaperSize
{
    /**纸张标识，须匹配云端paperSize*/
    public string Name { get; set; } = "";
    public double WidthMm { get; set; }
    public double HeightMm { get; set; }
    /**界面展示用说明，可空*/
    public string Description { get; set; } = "";
}

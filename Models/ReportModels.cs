namespace CloudPrintClient.Models;

/**统一事件上报类型*/
public enum ReportEventType
{
    /**打印机绑定或解绑变更*/
    PrinterBindChanged,
    /**打印任务结果，每任务必报一次*/
    PrintTaskResult,
    /**打印机状态变更，变化时上报*/
    PrinterStatusChanged,
    /**设备指纹变更，签名校验失败时上报*/
    DeviceFingerprintChanged,
    /**云连接状态变更，细分断开原因*/
    ConnectionChanged,
    /**客户端上线信息，连接成功上报*/
    ClientInfo,
    /**磁盘剩余低于200MB时告警一次*/
    DiskSpaceLow,
    /**重连后对齐未完成任务状态*/
    TaskSync,
    /**自愈动作，未知类型服务端应忽略*/
    SelfHealAction
}

/**上报报文信封，含类型与数据*/
public class ReportEnvelope
{
    public string EventType { get; set; } = "";
    public string ClientId { get; set; } = "";
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public object Data { get; set; } = new object();

    public static ReportEnvelope Create(ReportEventType type, string clientId, object data)
        => new() { EventType = type.ToString(), ClientId = clientId, Data = data };
}

/**事件1：打印机绑定变更数据*/
public class PrinterBindReportData
{
    public bool BindSuccess { get; set; }
    public string PrinterName { get; set; } = "";
    public string DevicePath { get; set; } = "";
    public string PrinterIp { get; set; } = "";
    public bool IsBind { get; set; }
    public string ErrorMsg { get; set; } = "";
    public bool PrinterOnline { get; set; }
}

/**事件2：打印任务结果数据*/
public class PrintTaskReportData
{
    public string TaskId { get; set; } = "";
    /**已提交打印队列或执行失败*/
    public string Status { get; set; } = "";
    /**最终状态：入队/完成/失败/未知*/
    public string FinalStatus { get; set; } = "";
    public string PrinterName { get; set; } = "";
    public string DevicePath { get; set; } = "";
    public PrintEffectiveParam? EffectiveParam { get; set; }
    public string ErrorCode { get; set; } = "";
    public string ErrorMsg { get; set; } = "";
    public long PrintCostMs { get; set; }

    /**对账与重试字段*/

    /**送打总页数，页码过滤后*/
    public int TotalPages { get; set; }
    /**N-up合并张数，不含份数*/
    public int PrintedSheets { get; set; }
    /**最终生效的打印份数*/
    public int Copies { get; set; }
    /**源文件字节数*/
    public long FileBytes { get; set; }
    /**实际文件SHA256，回传对账*/
    public string FileHashEcho { get; set; } = "";
    /**第几次尝试，从1开始*/
    public int Attempt { get; set; } = 1;
    /**指定打印机未生效，已改由他机出纸*/
    public bool TargetFallback { get; set; }
    /**路由依据：target/default*/
    public string RouteReason { get; set; } = "";
    /**路由过程可读说明，便于排障*/
    public string RouteDetail { get; set; } = "";

    /**内部重试标记，不上报云端*/
    [Newtonsoft.Json.JsonIgnore]
    public bool Retryable { get; set; }
}

/**事件3：打印机状态变更数据*/
public class PrinterStatusReportData
{
    public string DevicePath { get; set; } = "";
    public string PrinterName { get; set; } = "";
    public bool IsOnline { get; set; }
    public bool IsOutOfPaper { get; set; }
    public bool IsPaperJammed { get; set; }
    public bool IsDoorOpened { get; set; }
    public bool IsBusy { get; set; }

    public static PrinterStatusReportData From(PrinterStatusInfo s, string printerName) => new()
    {
        DevicePath = s.DevicePath,
        PrinterName = printerName,
        IsOnline = s.IsOnline,
        IsOutOfPaper = s.IsOutOfPaper,
        IsPaperJammed = s.IsPaperJammed,
        IsDoorOpened = s.IsDoorOpened,
        IsBusy = s.IsBusy
    };
}

/**事件4：签名失败触发指纹变更*/
public class DeviceFingerprintReportData
{
    /**触发原因：签名不匹配或文件丢失*/
    public string Reason { get; set; } = "";
    /**指纹摘要，取SHA256前16位*/
    public string FingerprintDigest { get; set; } = "";
    /**用户选择：reset重置或exit退出*/
    public string UserAction { get; set; } = "";
}

/**事件5：云连接状态变更数据*/
public class ConnectionReportData
{
    /**连接状态：已连/轮询/断开*/
    public string State { get; set; } = "";
    /**断开原因：网络/服务端/鉴权等*/
    public string Reason { get; set; } = "";
    /**对应错误码，无则为空*/
    public string ErrorCode { get; set; } = "";
}

/**事件6：客户端上线信息数据*/
public class ClientInfoReportData
{
    public string ClientVersion { get; set; } = "";
    public string OsVersion { get; set; } = "";
    public string RuntimeVersion { get; set; } = "";
    /**CPU架构：x64/x86/ARM64*/
    public string CpuArchitecture { get; set; } = "";
    /**机器指纹摘要，SHA256前16位*/
    public string FingerprintDigest { get; set; } = "";
    public string MachineName { get; set; } = "";
}

/**事件7：磁盘空间不足数据*/
public class DiskSpaceReportData
{
    /**数据目录所在盘符，如C:*/
    public string Drive { get; set; } = "";
    /**剩余可用空间，单位MB*/
    public long FreeMb { get; set; }
}

/**事件9：自愈动作数据*/
public class SelfHealReportData
{
    /**动作类型：清队列/重启服务/诊断*/
    public string Action { get; set; } = "";
    /**动作对象：打印机/服务名/服务器*/
    public string Target { get; set; } = "";
    /**动作是否生效，含义随动作类型*/
    public bool Success { get; set; }
    /**触发原因，如轮询/打印前检查*/
    public string Trigger { get; set; } = "";
    /**被清理作业对应的任务ID，可空*/
    public string TaskId { get; set; } = "";
    /**完整诊断结果或动作详情*/
    public string Detail { get; set; } = "";
}

/**事件8：本地队列任务对齐数据*/
public class TaskSyncReportData
{
    /**本地未完成任务ID，含待执行与执行中*/
    public List<string> PendingTaskIds { get; set; } = new();
    /**执行中任务ID，重启恢复后可能为空*/
    public List<string> ExecutingTaskIds { get; set; } = new();
}

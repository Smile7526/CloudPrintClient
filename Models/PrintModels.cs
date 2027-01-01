using Newtonsoft.Json;

namespace CloudPrintClient.Models;

/**本地执行状态，不随任务上报*/
public enum TaskLocalState
{
    /**待执行，尚未开始下载打印*/
    Pending,
    /**执行中，中断重启后需重新入队*/
    Executing
}

/**云端下发的打印任务*/
public class CloudPrintTask
{
    public string TaskId { get; set; } = "";
    public string FileDownloadUrl { get; set; } = "";
    public string FileName { get; set; } = "";
    /**下载后校验哈希，形如sha256:*/
    public string FileHash { get; set; } = "";
    public DateTime? ExpireAt { get; set; }
    /**high优先，其次normal/low*/
    public string Priority { get; set; } = "normal";
    /**指定目标打印机，为空则自动路由*/
    public string TargetDevicePath { get; set; } = "";
    /**任务类型，匹配打印机TaskTypes*/
    public string TaskType { get; set; } = "";
    public CloudPrintParam? PrintParam { get; set; }
    public DateTime? Timestamp { get; set; }

    /**本地执行状态，重启按中断策略处理*/
    public TaskLocalState LocalState { get; set; } = TaskLocalState.Pending;

    /**入队时间UTC，超龄未执行则丢弃*/
    public DateTime? EnqueuedAtUtc { get; set; }

    /**展示用本地时间，不参与持久化*/
    [JsonIgnore]
    public string EnqueuedTimeText => EnqueuedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";

    [JsonIgnore]
    public string TargetPrinterText => string.IsNullOrWhiteSpace(TargetDevicePath) ? "按路由策略选择" : TargetDevicePath;

    /**本地文件直通，跳过下载*/
    [JsonIgnore]
    public string? LocalFileOverride { get; set; }

    /**实际下载哈希，回传云端对账*/
    [JsonIgnore]
    public string? DownloadedSha256 { get; set; }

    [JsonIgnore]
    public string PriorityKey => string.Equals(Priority, "high", StringComparison.OrdinalIgnoreCase) ? "high"
        : string.Equals(Priority, "low", StringComparison.OrdinalIgnoreCase) ? "low" : "normal";
}

/**云端打印参数，空项不覆盖本地*/
public class CloudPrintParam
{
    public string? PaperSize { get; set; }
    public string? Orientation { get; set; }
    public int? Copies { get; set; }
    public string? ColorMode { get; set; }
    public string? Duplex { get; set; }
    public string? PageRange { get; set; }
    public int? PagesPerSheet { get; set; }
    public string? ScaleMode { get; set; }
    /**Custom缩放比例，10-200*/
    public int? CustomScalePercent { get; set; }
}

/**最终生效打印参数，随结果上报*/
public class PrintEffectiveParam
{
    public string PaperSize { get; set; } = "A4";
    public string Orientation { get; set; } = "Portrait";
    public int Copies { get; set; } = 1;
    public string ColorMode { get; set; } = "Monochrome";
    public string Duplex { get; set; } = "None";
    public string PageRange { get; set; } = "";
    public int PagesPerSheet { get; set; } = 1;
    public string ScaleMode { get; set; } = "FitToPaper";
    public int CustomScalePercent { get; set; } = 100;
}

/**队列页实时阶段，不持久化*/
public enum QueueStage { Waiting, Preparing, Downloading, Printing, RetryDelay }

/**一条未结束任务，重试不重新排队*/
public sealed record QueueJob(CloudPrintTask Task, QueueStage Stage = QueueStage.Waiting,
    int Attempt = 0, int MaxAttempts = 0, DateTime? RetryAtUtc = null, string LastError = "")
{
    public bool CanCancel => Stage == QueueStage.Waiting;
    public bool IsRetryDelay => Stage == QueueStage.RetryDelay;
    public string StageText => Stage switch
    {
        QueueStage.Preparing => "准备中",
        QueueStage.Downloading => "下载中",
        QueueStage.Printing => "打印中",
        QueueStage.RetryDelay => "等待重试",
        _ => "待执行"
    };
    public string AttemptText => CanCancel ? "—" : $"{Attempt} / {MaxAttempts}";
    public string ProgressText => IsRetryDelay
        ? $"预计 {RetryAtUtc?.ToLocalTime():HH:mm:ss} 开始第 {Attempt + 1} 次尝试"
        : CanCancel ? "尚未开始，可取消" : $"第 {Attempt} 次尝试，最多 {MaxAttempts} 次";
    public string Detail => string.IsNullOrEmpty(LastError) ? ProgressText : $"{ProgressText}\n上次失败：{LastError}";
}

/**任务执行历史，内存环形缓冲50条*/
public class TaskHistoryEntry
{
    public string TaskId { get; set; } = "";
    public string FileName { get; set; } = "";
    /**执行状态：success或failed*/
    public string Status { get; set; } = "";
    /**最终状态：入队/完成/失败/未知*/
    public string FinalStatus { get; set; } = "";
    public string ErrorCode { get; set; } = "";
    public string ErrorMsg { get; set; } = "";
    public string PrinterName { get; set; } = "";
    public long CostMs { get; set; }
    public int Attempts { get; set; }
    public int TotalPages { get; set; }
    public int PrintedSheets { get; set; }
    public DateTime FinishedAtUtc { get; set; } = DateTime.UtcNow;

    /**界面展示用本地时间与摘要*/
    [Newtonsoft.Json.JsonIgnore]
    public string TimeText => FinishedAtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss");

    [Newtonsoft.Json.JsonIgnore]
    public string ResultText => Status == "success"
        ? (FinalStatus switch { "completed" => "成功·已确认", "unknown" => "成功·未确认", _ => "成功·已入队" })
        : $"失败 {(string.IsNullOrEmpty(ErrorCode) ? "" : "[" + ErrorCode + "]")}";

    /**界面展示送打页数与出纸张数*/
    [Newtonsoft.Json.JsonIgnore]
    public string PagesText => TotalPages <= 0
        ? "-"
        : $"{TotalPages}页/{PrintedSheets}张";

    /**结果标签：成功/已取消/失败*/
    [Newtonsoft.Json.JsonIgnore]
    public string ResultKey => ErrorCode == "TASK_CANCELLED" ? "cancelled"
        : (Status == "success" ? "success" : "failed");
}

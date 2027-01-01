namespace CloudPrintClient.Models;

/**局域网打印机设备*/
public class PrinterDevice
{
    public string PrinterName { get; set; } = "";
    /**绑定核心字段：打印机设备路径*/
    public string DevicePath { get; set; } = "";
    public string PrinterIp { get; set; } = "";
    public bool IsOnline { get; set; }
    public PrinterStatusInfo? ScanStatus { get; set; }
    /**是否网络打印机，相对本机直连*/
    public bool IsNetwork { get; set; }
}

/**打印机实时状态*/
public class PrinterStatusInfo
{
    /**状态不可信，不能当离线或可打印*/
    public bool IsUnknown { get; set; }
    public bool HasError { get; set; }
    public string DevicePath { get; set; } = "";
    public bool IsOnline { get; set; }
    public bool IsOutOfPaper { get; set; }
    public bool IsPaperJammed { get; set; }
    public bool IsDoorOpened { get; set; }
    public bool IsBusy { get; set; }

    public bool SameAs(PrinterStatusInfo? other)
    {
        if (other == null) return false;
        return other.IsUnknown == IsUnknown && other.HasError == HasError && other.IsOnline == IsOnline
            && other.IsOutOfPaper == IsOutOfPaper
            && other.IsPaperJammed == IsPaperJammed
            && other.IsDoorOpened == IsDoorOpened
            && other.IsBusy == IsBusy;
    }
}

/**打印机硬件能力，用于参数置灰*/
public class PrinterCapability
{
    public string DevicePath { get; set; } = "";
    public string PrinterName { get; set; } = "";
    public bool SupportsColor { get; set; }
    public bool SupportsDuplex { get; set; }
    public List<string> SupportedPaperSizes { get; set; } = new();
    public List<string> SupportedDuplexModes { get; set; } = new();
    /**能力读取成功标记，失败不拦截参数*/
    public bool ReadSucceeded { get; set; }
}

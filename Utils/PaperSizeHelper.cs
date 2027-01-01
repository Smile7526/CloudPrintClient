namespace CloudPrintClient.Utils;

/**纸张尺寸单位换算*/
public static class PaperSizeHelper
{
    private const double MmPerInch = 25.4;

    /**毫米转百分之一英寸*/
    public static int MmToHundredthInch(double mm)
    {
        if (mm <= 0) return 1;
        return Math.Max(1, (int)Math.Round(mm / MmPerInch * 100));
    }
}

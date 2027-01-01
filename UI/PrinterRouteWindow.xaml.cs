using System.Windows;
using CloudPrintClient.Models;

namespace CloudPrintClient.UI;

/**编辑打印机路由属性*/
public partial class PrinterRouteWindow : Window
{
    private readonly PrinterBindConfig _config;

    public PrinterRouteWindow(PrinterBindConfig config)
    {
        InitializeComponent();
        _config = config;
        LblPrinter.Text = $"{config.PrinterName}  [{config.DevicePath}]";
        TxtPaper.Text = string.Join(", ", config.PaperSizes);
        TxtTaskTypes.Text = string.Join(", ", config.TaskTypes);
        CboColor.SelectedIndex = config.ColorMode.Equals("Color", StringComparison.OrdinalIgnoreCase) ? 1
            : config.ColorMode.Equals("Monochrome", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        CboDuplex.SelectedIndex = config.Duplex.Equals("Duplex", StringComparison.OrdinalIgnoreCase) ? 1
            : config.Duplex.Equals("Simplex", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        TxtPriority.Text = config.Priority.ToString();
    }

    /**将窗口属性写入配置对象*/
    public void ApplyTo(PrinterBindConfig target)
    {
        target.PaperSizes = SplitList(TxtPaper.Text);
        target.TaskTypes = SplitList(TxtTaskTypes.Text);
        target.ColorMode = CboColor.SelectedIndex switch { 1 => "Color", 2 => "Monochrome", _ => "" };
        target.Duplex = CboDuplex.SelectedIndex switch { 1 => "Duplex", 2 => "Simplex", _ => "" };
        target.Priority = int.TryParse(TxtPriority.Text.Trim(), out int pri) ? RuntimeCompat.Clamp(pri, 0, 99) : 0;
    }

    private static List<string> SplitList(string raw)
        => raw.Split(new[] { ',', '，', ';', '；', '/', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TxtPriority.Text.Trim(), out int pri) || pri < 0 || pri > 99)
        {
            Dialogs.Warn("优先级请填写 0-99 之间的整数。", "路由属性");
            return;
        }
        DialogResult = true;
    }
}

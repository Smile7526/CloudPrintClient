using System.Windows;
using System.Windows.Threading;

namespace CloudPrintClient.UI;

/**日志详情弹窗，双击日志打开*/
public partial class LogDetailWindow : Window
{
    private readonly DispatcherTimer _copyFeedbackTimer;

    public LogDetailWindow(string detailText)
    {
        InitializeComponent();
        TxtDetail.Text = detailText;
        _copyFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _copyFeedbackTimer.Tick += (_, _) => { BtnCopy.Content = "复制全部"; _copyFeedbackTimer.Stop(); };
    }

    private void BtnCopy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(TxtDetail.Text);
            BtnCopy.Content = "已复制 ✓";
            _copyFeedbackTimer.Stop();
            _copyFeedbackTimer.Start();
        }
        catch
        {
            BtnCopy.Content = "复制失败";
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}

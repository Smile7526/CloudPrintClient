using System.Windows;
using System.Windows.Threading;

namespace CloudPrintClient.UI;

/**任务详情弹窗，双击队列行打开*/
public partial class TaskDetailWindow : Window
{
    private readonly DispatcherTimer _copyFeedbackTimer;

    public TaskDetailWindow(string detailText)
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

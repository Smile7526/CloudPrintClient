using System.Windows;
using System.Windows.Threading;

namespace CloudPrintClient.UI;

/**上报积压详情，可清理待投递事件*/
public partial class OutboxWindow : Window
{
    private readonly DispatcherTimer _timer;

    public OutboxWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => Refresh();
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        _timer.Start();
    }

    private void Refresh()
    {
        try
        {
            var items = App.Report?.GetOutboxSnapshot() ?? new();
            LvItems.ItemsSource = items;
            int dropped = App.Report?.DroppedCount ?? 0;
            LblSummary.Text = items.Count == 0
                ? $"当前无上报积压（累计丢弃 {dropped} 条超期/超限事件）。"
                : $"待投递 {items.Count} 条事件：已持久化不会丢失，连接恢复后自动重试投递（累计丢弃 {dropped} 条）。";
            BtnClear.IsEnabled = items.Count > 0;
        }
        catch { /**刷新失败不影响主流程*/ }
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        int pending = App.Report?.PendingCount ?? 0;
        if (pending == 0) return;
        if (MessageBox.Show(this,
                $"确定清理全部 {pending} 条待投递事件吗？\n清理后这些事件将不再上报云端（其中可能包含打印结果对账数据）。",
                "确认清理上报积压", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        App.Report?.ClearOutbox("用户在上报积压窗口手动清理");
        Refresh();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e) => _timer.Stop();
}

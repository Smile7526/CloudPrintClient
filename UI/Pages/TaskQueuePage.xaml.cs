using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudPrintClient.Models;
using CloudPrintClient.Services;

namespace CloudPrintClient.UI.Pages;

/**任务队列页面*/
public partial class TaskQueuePage : UserControl
{
    private System.Threading.Timer? _refreshTimer;
    /**防重复订阅队列事件*/
    private bool _hooked;

    public TaskQueuePage()
    {
        InitializeComponent();
        TableLayout.Attach(ListDivider, BtnResetLayout, LvPending, LvHistory);
    }

    private void TaskQueuePage_Loaded(object sender, RoutedEventArgs e)
    {
        /**订阅仅建立一次*/
        if (!_hooked)
        {
            _hooked = true;
            if (App.Tasks != null) App.Tasks.QueueViewChanged += OnQueueChanged;
        }
        /**回填保留天数配置*/
        TxtRetentionDays.Text = (App.Config?.Config.PrintFileRetentionDays ?? 0).ToString();
        Refresh();

        /**定时刷新界面*/
        _refreshTimer ??= new System.Threading.Timer(_ => App.RunOnUi(Refresh), null,
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
    }

    /**卸载时取消订阅*/
    private void TaskQueuePage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_hooked)
        {
            _hooked = false;
            try { if (App.Tasks != null) App.Tasks.QueueViewChanged -= OnQueueChanged; } catch { }
        }
        _refreshTimer?.Dispose();
        _refreshTimer = null;
    }

    private void OnQueueChanged() => App.RunOnUi(Refresh);

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        Refresh();
        Notice.Show(LblNotice, "已刷新", seconds: 2);
    }

    /**刷新队列三区视图*/
    private void Refresh()
    {
        try
        {
            var tasks = App.Tasks;
            if (tasks == null) return;
            var (jobs, history) = tasks.GetQueueView();
            var current = jobs.FirstOrDefault(j => !j.CanCancel);
            int waiting = jobs.Count - (current == null ? 0 : 1);

            /**队列状态胶囊*/
            string stateText, color, capsuleBg, countTip;
            if (tasks.IsBlocked)
            {
                stateText = "已阻塞"; color = "#BD3026"; capsuleBg = "#FDECEC";
                countTip = tasks.StorageFault ? "任务数据库异常，已停止接单。请核对作业、修复数据库后重启。" : $"任务 {tasks.BlockedTaskId} 打印线程硬超时未返回，队列已停止消费。请检查打印机与 Print Spooler 后点击「强制恢复」。";
            }
            else if (tasks.IsPaused)
            {
                stateText = "已暂停"; color = "#9A570D"; capsuleBg = "#FEF4E6";
                countTip = "暂停不打断已开始的任务和重试。新任务将等待恢复。";
            }
            else
            {
                stateText = "运行中"; color = "#14734A"; capsuleBg = "#E8F8EF";
                countTip = "上表包含正在处理、等待重试和待执行任务，仅待执行任务可以取消。";
            }
            LblStateText.Text = stateText;
            LblStateText.Foreground = BrushCache.Get(color);
            StateDot.Fill = BrushCache.Get(color);
            StateCapsule.Background = BrushCache.Get(capsuleBg);
            string countText = $"队列 {jobs.Count} 条  ·  待执行 {waiting} 条";
            if (LblQueueCount.Text != countText)
            {
                LblQueueCount.Text = countText;
            }
            LblQueueCount.ToolTip = $"{countTip}\n去重台账：{tasks.LedgerCount} 条";
            StateCapsule.ToolTip = countTip;

            /**仅显示可用操作*/
            BtnPause.Visibility = !tasks.IsPaused && !tasks.IsBlocked ? Visibility.Visible : Visibility.Collapsed;
            BtnResume.Visibility = tasks.IsPaused && !tasks.IsBlocked ? Visibility.Visible : Visibility.Collapsed;
            BtnUnblock.Visibility = tasks.IsBlocked && !tasks.StorageFault ? Visibility.Visible : Visibility.Collapsed;
            BtnClear.IsEnabled = waiting > 0 && !tasks.StorageFault;

            if (tasks.IsBlocked)
            {
                CurrentCapsule.Background = BrushCache.Get("#FDECEC");
                LblCurrentState.Text = "等待人工处理";
                LblCurrentState.Foreground = BrushCache.Get("#B91C1C");
                LblCurrent.Text = tasks.StorageFault ? countTip : $"任务超时，请先核查打印机。任务 ID：{tasks.BlockedTaskId}";
            }
            else if (current == null)
            {
                CurrentCapsule.Background = BrushCache.Get("#E6EBF2");
                LblCurrentState.Text = "空闲";
                LblCurrentState.Foreground = BrushCache.Get("#516078");
                LblCurrent.Text = "";
            }
            else
            {
                CurrentCapsule.Background = BrushCache.Get(current.IsRetryDelay ? "#FEF4E6" : "#EAF1FC");
                LblCurrentState.Text = current.StageText;
                LblCurrentState.Foreground = BrushCache.Get(current.IsRetryDelay ? "#9A570D" : "#2D6CDF");
                LblCurrent.Text = $"{current.ProgressText}　ID：{current.Task.TaskId}";
            }

            /**队列变化才重绑*/
            if (LvPending.ItemsSource is not List<QueueJob> shown || !shown.SequenceEqual(jobs))
            {
                var selected = (LvPending.SelectedItem as QueueJob)?.Task;
                LvPending.ItemsSource = jobs;
                if (selected != null)
                    LvPending.SelectedItem = jobs.FirstOrDefault(j => ReferenceEquals(j.Task, selected));
                EmptyPending.Visibility = jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                UpdateSelectionButtons();
            }
            string pendingTitle = $"排队中（{jobs.Count} 条）";
            if (LblPending.Text != pendingTitle) LblPending.Text = pendingTitle;

            if (LvHistory.ItemsSource is not List<TaskHistoryEntry> previous || !previous.SequenceEqual(history))
            {
                string? selectedHistoryId = (LvHistory.SelectedItem as TaskHistoryEntry)?.TaskId;
                LvHistory.ItemsSource = history;
                if (selectedHistoryId != null)
                    LvHistory.SelectedItem = history.FirstOrDefault(h => h.TaskId == selectedHistoryId);
                EmptyHistory.Visibility = history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("UI", $"刷新任务队列失败：{ex.Message}");
        }
    }

    private void UpdateSelectionButtons()
        => BtnCancelSelected.IsEnabled = LvPending.SelectedItem is QueueJob { CanCancel: true };

    private void LvPending_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionButtons();

    /**双击查看详情*/

    private void LvPending_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GetDataGridItem(e) is QueueJob job)
        {
            var dlg = new TaskDetailWindow(FormatPendingDetail(job)) { Owner = Window.GetWindow(this) };
            dlg.ShowDialog();
        }
    }

    private void LvHistory_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GetDataGridItem(e) is TaskHistoryEntry entry)
        {
            var dlg = new TaskDetailWindow(FormatHistoryDetail(entry)) { Owner = Window.GetWindow(this) };
            dlg.ShowDialog();
        }
    }

    private static object? GetDataGridItem(MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            while (dep != null && dep is not DataGridRow) dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
            if (dep is DataGridRow row) return row.Item;
        }
        return null;
    }

    private static string FormatPendingDetail(QueueJob job)
    {
        var t = job.Task;
        var p = t.PrintParam;
        string param = p == null
            ? "（未指定，使用本地默认参数）"
            : $"纸张={p.PaperSize ?? "默认"}，方向={p.Orientation ?? "默认"}，份数={p.Copies?.ToString() ?? "默认"}，" +
              $"色彩={p.ColorMode ?? "默认"}，双面={p.Duplex ?? "默认"}，" +
              $"页码={(string.IsNullOrEmpty(p.PageRange) ? "全部" : p.PageRange)}，" +
              $"N-up={p.PagesPerSheet?.ToString() ?? "默认"}，缩放={p.ScaleMode ?? "默认"}";
        return $"状态：{job.StageText}　{job.Detail}\r\n任务 ID：{t.TaskId}\r\n优先级：{t.PriorityKey}\r\n文件名：{t.FileName}\r\n目标打印机：{t.TargetPrinterText}\r\n" +
               $"入队时间：{t.EnqueuedTimeText}\r\n\r\n打印参数：\r\n{param}";
    }

    private static string FormatHistoryDetail(TaskHistoryEntry h) =>
        $"任务 ID：{h.TaskId}\r\n文件名：{h.FileName}\r\n结果：{h.ResultText}\r\n最终状态：{h.FinalStatus}\r\n" +
        $"错误码：{(string.IsNullOrEmpty(h.ErrorCode) ? "-" : h.ErrorCode)}\r\n打印机：{h.PrinterName}\r\n" +
        $"页/张：{h.PagesText}\r\n尝试次数：{h.Attempts}\r\n耗时：{h.CostMs} ms\r\n\r\n错误说明：\r\n{(string.IsNullOrEmpty(h.ErrorMsg) ? "（无）" : h.ErrorMsg)}";

    /**按钮操作*/

    private void BtnPause_Click(object sender, RoutedEventArgs e)
    {
        App.Tasks?.Pause();
        Refresh();
        Notice.Show(LblNotice, "已暂停后续任务，当前任务及重试不受影响");
    }

    private void BtnResume_Click(object sender, RoutedEventArgs e)
    {
        App.Tasks?.Resume();
        Refresh();
        Notice.Show(LblNotice, "队列已恢复，将继续打印排队中的任务");
    }

    private void BtnUnblock_Click(object sender, RoutedEventArgs e)
    {
        if (!Dialogs.Confirm(
                "强制恢复会让队列继续消费后续任务。\n\n" +
                "风险提示：触发阻塞的那个打印任务可能仍卡在打印机驱动中（已上报 PRINT_HUNG），" +
                "继续消费有可能与残留的打印任务重叠输出。\n\n" +
                "请先确认打印机已恢复正常（无卡纸、Spooler 运行中、队列中的残留作业已清理）。\n\n是否继续强制恢复？",
                "云打印客户端 - 强制恢复队列", danger: true))
            return;
        App.Tasks?.ForceUnblock();
        Refresh();
        Notice.Show(LblNotice, "队列已解除阻塞，恢复消费");
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        var tasks = App.Tasks;
        if (tasks == null) return;
        var confirmed = tasks.GetPendingSnapshot();
        int count = confirmed.Count;
        if (count == 0) return;
        if (!Dialogs.Confirm($"将取消全部 {count} 条待执行任务（当前任务及重试不受影响），" +
                             "并逐条上报 failed + TASK_CANCELLED 给云端。\n\n是否继续？",
                "云打印客户端 - 清空队列", danger: true))
            return;
        int removed = tasks.ClearPending(confirmed);
        Refresh();
        Notice.Show(LblNotice, $"已取消 {removed} 条任务，保留确认期间新到的任务");
    }

    private void BtnCancelSelected_Click(object sender, RoutedEventArgs e)
    {
        if (LvPending.SelectedItem is not QueueJob { CanCancel: true } job) return;
        var task = job.Task;
        if (!Dialogs.Confirm($"确定取消任务 {task.TaskId} 吗？\n（会上报 failed + TASK_CANCELLED 给云端）")) return;
        bool ok = App.Tasks?.CancelPending(task.TaskId) == true;
        Refresh();
        if (ok) Notice.Show(LblNotice, $"已取消任务 {task.TaskId}");
        else Dialogs.Warn("取消失败：任务可能已开始执行。");
    }

    /**保留天数配置*/

    /**保存保留天数并清理*/
    private void BtnSaveRetention_Click(object sender, RoutedEventArgs e)
    {
        var config = App.Config;
        if (config == null) return;
        if (!int.TryParse(TxtRetentionDays.Text?.Trim(), out int days) || days < 0 || days > 365)
        {
            Dialogs.Info("保留天数请输入 0-365 之间的整数（0 = 打印完成即删除）。");
            TxtRetentionDays.Text = config.Config.PrintFileRetentionDays.ToString();
            return;
        }
        if (config.Config.PrintFileRetentionDays == days)
        {
            Notice.Show(LblNotice, "保留天数没有变化");
            return;
        }
        config.Config.PrintFileRetentionDays = days;
        config.Save(raiseSavedEvent: false);
        Log.Info("Temp", $"打印文件保留天数已修改为 {days} 天");
        System.Threading.Tasks.Task.Run(() =>
        {
            int removed = TempFileManager.CleanupStaleFiles(AppPaths.TempDir, days);
            if (removed > 0) Log.Info("Temp", $"保存保留天数后即时清理：删除过期文件 {removed} 个");
        });
        Notice.Show(LblNotice, days == 0
            ? "已保存：打印完成后将立即删除下载文件"
            : $"已保存：打印文件将保留 {days} 天，超期自动清理");
    }

    /**回车保存保留天数*/
    private void TxtRetentionDays_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        BtnSaveRetention_Click(sender, e);
    }
}

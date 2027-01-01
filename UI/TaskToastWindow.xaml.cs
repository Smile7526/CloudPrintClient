using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using CloudPrintClient.Models;

namespace CloudPrintClient.UI;

/**任务提醒弹窗，不抢焦点可堆叠*/
public partial class TaskToastWindow : Window
{
    private static readonly List<TaskToastWindow> OpenToasts = new();
    private const int MaxToasts = 5;
    private const double MarginRight = 12;
    private const double MarginBottom = 12;
    private const double Gap = 8;
    private static readonly TimeSpan AutoCloseDelay = TimeSpan.FromSeconds(5);

    private readonly Action? _onClick;
    private readonly System.Windows.Threading.DispatcherTimer _autoCloseTimer;
    private bool _closing;

    private TaskToastWindow(CloudPrintTask task, Action? onClick)
    {
        InitializeComponent();
        _onClick = onClick;

        bool high = string.Equals(task.Priority, "high", StringComparison.OrdinalIgnoreCase);
        int copies = App.Print.MergePrintParam(task.PrintParam).Copies;
        TxtTitle.Text = high ? "【加急】收到打印任务" : "收到打印任务";
        AccentBar.Background = Brush(high ? "#EF4444" : "#2563EB");
        TxtFile.Text = string.IsNullOrWhiteSpace(task.FileName) ? "(未命名文件)" : task.FileName;
        TxtInfo.Text = $"份数 ×{copies} · {(App.Tasks.IsPaused ? "已排队，等待恢复" : "已加入打印队列")} · {DateTime.Now:HH:mm:ss}";

        _autoCloseTimer = new System.Windows.Threading.DispatcherTimer { Interval = AutoCloseDelay };
        _autoCloseTimer.Tick += (_, _) => { _autoCloseTimer.Stop(); BeginClose(); };
    }

    /**在右下角弹出任务提醒*/
    public static void ShowToast(CloudPrintTask task, Action? onClick)
    {
        /**超出上限时关闭最旧弹窗*/
        while (OpenToasts.Count >= MaxToasts)
            OpenToasts[0].ForceClose();

        var toast = new TaskToastWindow(task, onClick);
        OpenToasts.Add(toast);
        toast.Show();
        toast.PositionSelf(animateIn: true);
        toast._autoCloseTimer.Start();
    }

    /**右下角堆叠定位与入场滑入*/
    private void PositionSelf(bool animateIn)
    {
        var work = SystemParameters.WorkArea;
        Left = work.Right - Width - MarginRight;
        int index = OpenToasts.IndexOf(this);
        Top = work.Bottom - MarginBottom - Height - index * (Height + Gap);

        if (animateIn)
        {
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
            if (Root.RenderTransform is System.Windows.Media.TranslateTransform tt)
            {
                tt.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty,
                    new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(200))
                    {
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                    });
            }
        }
    }

    /**关闭后其余弹窗向下补位*/
    private static void Reflow()
    {
        foreach (var t in OpenToasts.ToArray())
            t.PositionSelf(animateIn: false);
    }

    private void BeginClose()
    {
        if (_closing) return;
        _closing = true;
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(200));
        fade.Completed += (_, _) => ForceClose();
        BeginAnimation(OpacityProperty, fade);
    }

    /**跳过淡出立即关闭*/
    private void ForceClose()
    {
        _autoCloseTimer.Stop();
        try { Close(); } catch { }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        OpenToasts.Remove(this);
        Reflow();
    }

    private void Root_Click(object sender, MouseButtonEventArgs e)
    {
        try { _onClick?.Invoke(); } catch { }
        BeginClose();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;   /**阻止冒泡误触发跳转*/
        BeginClose();
    }

    private static System.Windows.Media.Brush Brush(string hex) =>
        new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
}

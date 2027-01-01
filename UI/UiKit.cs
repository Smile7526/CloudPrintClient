using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using CloudPrintClient.Services;

namespace CloudPrintClient.UI;

/**对话框统一入口，自动指定Owner*/
internal static class Dialogs
{
    public const string AppTitle = "云打印客户端";

    /**参数顺序与MessageBox一致*/
    public static MessageBoxResult Show(string message, string caption = AppTitle,
        MessageBoxButton button = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        try
        {
            var owner = ResolveOwner();
            return owner != null
                ? MessageBox.Show(owner, message, caption, button, icon, defaultResult)
                : MessageBox.Show(message, caption, button, icon, defaultResult);
        }
        catch (Exception ex)
        {
            /**Owner失败时回退普通弹窗*/
            Log.Warn("UI", $"对话框以 Owner 方式显示失败，改为普通显示：{ex.Message}");
            return MessageBox.Show(message, caption, button, icon, defaultResult);
        }
    }

    public static void Info(string message, string caption = AppTitle)
        => Show(message, caption, MessageBoxButton.OK, MessageBoxImage.Information);

    public static void Warn(string message, string caption = AppTitle)
        => Show(message, caption, MessageBoxButton.OK, MessageBoxImage.Warning);

    public static void Error(string message, string caption = AppTitle)
        => Show(message, caption, MessageBoxButton.OK, MessageBoxImage.Error);

    /**是否确认框，默认选中否*/
    public static bool Confirm(string message, string caption = AppTitle, bool danger = false)
        => Show(message, caption, MessageBoxButton.YesNo,
            danger ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private static Window? ResolveOwner()
    {
        try
        {
            var app = Application.Current;
            if (app == null) return null;

            /**优先归属当前活动窗口*/
            foreach (Window w in app.Windows)
            {
                if (w.IsVisible && w.IsActive && w is not TaskToastWindow) return w;
            }
            /**无活动窗口时回退主窗口*/
            return App.MainWindow as Window ?? app.MainWindow;
        }
        catch
        {
            return null;
        }
    }
}

/**画刷按颜色缓存并冻结*/
internal static class BrushCache
{
    private static readonly ConcurrentDictionary<string, System.Windows.Media.SolidColorBrush> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static System.Windows.Media.SolidColorBrush Get(string hex)
        => Cache.GetOrAdd(hex, h =>
        {
            var brush = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(h));
            brush.Freeze();
            return brush;
        });
}

/**页面内轻提示，不打断用户*/
internal static class Notice
{
    private static readonly Dictionary<TextBlock, DispatcherTimer> Timers = new();

    /**定时隐藏提示，重复调用刷新计时*/
    public static void Show(TextBlock label, string text, bool ok = true, int seconds = 4)
    {
        if (label == null) return;
        label.Text = text;
        label.ToolTip = text;
        label.Foreground = BrushCache.Get(ok ? "#16A34A" : "#EF4444");
        label.Visibility = Visibility.Visible;

        if (!Timers.TryGetValue(label, out var timer))
        {
            timer = new DispatcherTimer();
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                label.Visibility = Visibility.Collapsed;
            };
            Timers[label] = timer;
        }
        timer.Interval = TimeSpan.FromSeconds(seconds);
        timer.Stop();
        timer.Start();
    }
}

/**异步按钮防重复提交*/
internal static class Busy
{
    /**禁用按钮防连点，仅用于固定可用按钮*/
    public static async Task RunAsync(Button button, Func<Task> action, Action<Exception>? onError = null)
    {
        if (button == null || !button.IsEnabled) return;
        button.IsEnabled = false;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            if (onError != null)
            {
                onError(ex);
            }
            else
            {
                /**就地消化异常避免触发重启*/
                Log.Error("UI", $"界面操作「{button.Name}」执行失败", ex: ex);
                Dialogs.Warn($"操作失败：{ex.Message}");
            }
        }
        finally
        {
            button.IsEnabled = true;
        }
    }
}

/**保留列宽比例，仅手动重置*/
internal static class TableLayout
{
    public static void Attach(GridSplitter divider, Button reset, params DataGrid[] tables)
    {
        var rows = ((Grid)divider.Parent).RowDefinitions;
        int middle = Grid.GetRow(divider);
        var upper = rows[middle - 1];
        var lower = rows[middle + 1];
        var initialUpper = upper.Height;
        var initialLower = lower.Height;
        var columns = tables.SelectMany(table => table.Columns.Select((column, index) =>
            (Column: column, Index: index, Width: column.Width))).ToArray();

        /**拖动时固定星号列宽，重置恢复*/
        foreach (var table in tables)
            table.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(BeginColumnResize), true);

        void ResetHeight()
        {
            upper.Height = initialUpper;
            lower.Height = initialLower;
        }

        divider.MouseDoubleClick += (_, e) =>
        {
            if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
            ResetHeight();
            e.Handled = true;
        };
        reset.Click += (_, _) =>
        {
            ResetHeight();
            foreach (var item in columns)
            {
                item.Column.DisplayIndex = item.Index;
                item.Column.Width = item.Width;
            }
        };
    }

    private static void BeginColumnResize(object sender, DragStartedEventArgs e)
    {
        if (e.OriginalSource is not Thumb { TemplatedParent: DataGridColumnHeader }) return;
        var table = (DataGrid)sender;
        var widths = table.Columns.Where(c => c.Width.IsStar)
            .Select(c => (Column: c, Width: c.ActualWidth)).ToArray();
        foreach (var item in widths)
            item.Column.Width = new DataGridLength(item.Width);
    }
}

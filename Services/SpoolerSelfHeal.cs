using System.ComponentModel;
using System.Security.Principal;
using System.ServiceProcess;

namespace CloudPrintClient.Services;

/**服务自愈结果*/
public enum SpoolerHealResult
{
    /**服务已在运行*/
    AlreadyRunning,
    /**已重新拉起服务*/
    Restarted,
    /**未开启自动重启*/
    Disabled,
    /**本轮尝试已达上限*/
    RateLimited,
    /**自愈尝试失败*/
    Failed
}

/**打印服务自动自愈*/
public sealed class SpoolerSelfHeal
{
    public const string ServiceName = "Spooler";
    private static readonly TimeSpan AttemptWindow = TimeSpan.FromMinutes(30);
    private const int MaxAttemptsPerWindow = 3;
    /**等待服务启动超时*/
    private static readonly TimeSpan StartWaitTimeout = TimeSpan.FromSeconds(30);

    private readonly Queue<DateTime> _attempts = new();
    private readonly object _lock = new();
    private int _inProgress;
    /**权限提示仅一次*/
    private bool _permissionWarned;

    /**是否为管理员*/
    public static bool IsAdmin
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return identity != null && new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    /**读取Spooler状态*/
    public static ServiceControllerStatus? ReadStatus()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            return sc.Status;
        }
        catch { return null; }
    }

    public static bool IsRunning() => ReadStatus() == ServiceControllerStatus.Running;

    /**尝试恢复打印服务*/
    public SpoolerHealResult TryRecover(bool enabled, string trigger)
    {
        var status = ReadStatus();
        if (status == ServiceControllerStatus.Running) return SpoolerHealResult.AlreadyRunning;
        if (status == null)
        {
            Log.Warn("Spooler", $"无法读取 Print Spooler 服务状态（触发：{trigger}），本轮不处理");
            return SpoolerHealResult.Failed;
        }
        if (!enabled)
        {
            Log.Warn("Spooler", $"Print Spooler 服务状态为 {status}，未开启自动重启（触发：{trigger}）");
            return SpoolerHealResult.Disabled;
        }

        lock (_lock)
        {
            while (_attempts.Count > 0 && DateTime.UtcNow - _attempts.Peek() > AttemptWindow) _attempts.Dequeue();
            if (_attempts.Count >= MaxAttemptsPerWindow)
            {
                Log.Warn("Spooler", $"Print Spooler 服务状态为 {status}，{AttemptWindow.TotalMinutes:F0} 分钟内已尝试 {MaxAttemptsPerWindow} 次，本轮不再尝试");
                return SpoolerHealResult.RateLimited;
            }
            if (Interlocked.CompareExchange(ref _inProgress, 1, 0) != 0) return SpoolerHealResult.RateLimited;
            _attempts.Enqueue(DateTime.UtcNow);
        }

        try
        {
            bool paused = status == ServiceControllerStatus.Paused;
            Log.Warn("Spooler", $"检测到 Print Spooler 服务状态为 {status}，尝试{(paused ? "继续" : "启动")}服务（触发：{trigger}，管理员权限：{IsAdmin}）");
            using var sc = new ServiceController(ServiceName);
            sc.Refresh();
            if (sc.Status == ServiceControllerStatus.Stopped) sc.Start();
            else if (sc.Status == ServiceControllerStatus.Paused) sc.Continue();
            /**启动中仅等待*/
            sc.WaitForStatus(ServiceControllerStatus.Running, StartWaitTimeout);
            _permissionWarned = false;
            Log.Info("Spooler", $"Print Spooler 服务已恢复运行（触发：{trigger}）");
            return SpoolerHealResult.Restarted;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
        {
            if (!_permissionWarned)
            {
                _permissionWarned = true;
                Log.Error("Spooler", "启动 Print Spooler 服务被拒绝：权限不足。客户端需要以管理员身份运行（或安装为具有服务控制权限的账户）才能自动恢复打印服务；" +
                                    "未恢复前无法打印，请手动启动 Print Spooler 服务");
            }
            return SpoolerHealResult.Failed;
        }
        catch (Exception ex)
        {
            /**1056视为已恢复*/
            if (IsRunning())
            {
                Log.Info("Spooler", $"Print Spooler 服务已在运行（启动时提示: {ex.Message}）");
                return SpoolerHealResult.Restarted;
            }
            Log.Warn("Spooler", $"启动 Print Spooler 服务失败（触发：{trigger}）: {ex.Message}");
            return SpoolerHealResult.Failed;
        }
        finally
        {
            Interlocked.Exchange(ref _inProgress, 0);
        }
    }
}

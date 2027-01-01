using Microsoft.Win32;

namespace CloudPrintClient.Services;

/**开机自启注册表*/
public static class AutoStartService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CloudPrintClient";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return key?.GetValue(ValueName) != null;
        }
        catch (Exception ex)
        {
            Log.Warn("AutoStart", $"读取开机自启状态失败: {ex.Message}");
            return false;
        }
    }

    /**设置开机自启*/
    public static void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key == null) throw new InvalidOperationException("无法打开注册表 Run 项");
            if (enabled)
            {
                string exe = RuntimeCompat.ProcessPath ?? "";
                key.SetValue(ValueName, $"\"{exe}\"");
                Log.Info("AutoStart", "开机自启已开启（HKCU Run）");
            }
            else
            {
                key.DeleteValue(ValueName, false);
                Log.Info("AutoStart", "开机自启已关闭");
            }
        }
        catch (Exception ex)
        {
            Log.Error("AutoStart", $"设置开机自启失败: {ex.Message}", ex: ex);
            throw;
        }
    }

    /**同步自启路径*/
    public static void EnsurePathUpdated()
    {
        try
        {
            string? exe = RuntimeCompat.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            string expected = $"\"{exe}\"";

            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key == null) return;
            var current = key.GetValue(ValueName) as string;
            if (current == null)
            {
                /**未配置时按开关写入*/
                if (App.Config?.Config.AutoStart == true)
                {
                    key.SetValue(ValueName, expected);
                    Log.Info("AutoStart", $"开机自启路径已写入（首次/缺失）: {exe}");
                }
                return;
            }
            if (!string.Equals(current, expected, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(ValueName, expected);
                Log.Info("AutoStart", $"开机自启路径已自动更新（程序目录变更）: {current} -> {exe}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("AutoStart", $"开机自启路径更新失败（不影响运行）: {ex.Message}");
        }
    }
}

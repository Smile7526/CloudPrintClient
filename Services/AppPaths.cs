namespace CloudPrintClient.Services;

/**统一数据目录并收紧ACL*/
public static class AppPaths
{
    public static string BaseDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudPrintClient");

    public static string ConfigDir => Path.Combine(BaseDir, "config");
    public static string ConfigFile => Path.Combine(ConfigDir, "app.json");
    public static string ConfigSigFile => Path.Combine(ConfigDir, "app.json.sig");
    public static string LogDir => Path.Combine(BaseDir, "logs");
    public static string TempDir => Path.Combine(BaseDir, "temp");
    public static string PendingTasksFile => Path.Combine(TempDir, "pending_tasks.json");
    public static string UpdateDir => Path.Combine(TempDir, "update");
    /**SQLite运行态数据目录*/
    public static string DbDir => Path.Combine(BaseDir, "data");
    /**SQLite库文件，WAL伴生文件正常*/
    public static string DbFile => Path.Combine(DbDir, "client.db");
    /**已处理任务台账，防重复打印*/
    public static string ProcessedTasksFile => Path.Combine(TempDir, "processed_tasks.json");
    /**上报outbox落盘，防退出丢失*/
    public static string ReportOutboxFile => Path.Combine(TempDir, "report_outbox.json");
    /**崩溃转储目录*/
    public static string DumpDir => Path.Combine(BaseDir, "dumps");

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(LogDir);
        Directory.CreateDirectory(TempDir);
        Directory.CreateDirectory(UpdateDir);
        Directory.CreateDirectory(DumpDir);
        Directory.CreateDirectory(DbDir);
        /**临时PDF目录仅当前用户可访问*/
        RestrictToCurrentUser(TempDir);
        RestrictToCurrentUser(ConfigDir);
        RestrictToCurrentUser(DbDir);   /**数据库同样收紧ACL*/
    }
 
    /**收紧ACL仅当前用户，失败不阻断*/
    private static void RestrictToCurrentUser(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                var security = new System.Security.AccessControl.DirectorySecurity();
                var rule = new System.Security.AccessControl.FileSystemAccessRule(
                    System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow);
                security.AddAccessRule(rule);
                security.SetAccessRuleProtection(true, false); /**断开继承，不保留父目录ACE*/
                new DirectoryInfo(dir).SetAccessControl(security);
            }
            catch (Exception ex)
            {
                Log.Warn("Paths", $"目录 ACL 收紧失败（不影响运行，%LocalAppData% 默认已用户隔离）: {dir} - {ex.Message}");
            }
        }
}

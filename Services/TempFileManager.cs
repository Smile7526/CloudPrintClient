using CloudPrintClient.Models;
using CloudPrintClient.Utils;
using Newtonsoft.Json;

namespace CloudPrintClient.Services;

/**临时文件管理：清理、任务PDF与快照*/
public static class TempFileManager
{
    /**启动清理残留，按保留策略删PDF与分片*/
    public static void CleanupOnStartup(int retentionDays = 0)
    {
        try
        {
            if (Directory.Exists(AppPaths.TempDir))
            {
                if (retentionDays <= 0)
                {
                    foreach (var file in Directory.GetFiles(AppPaths.TempDir, "*.pdf"))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
                /**超期PDF与孤儿分片走定期清理*/
                CleanupStaleFiles(AppPaths.TempDir, retentionDays);
            }
            /**清理升级目录残留安装包*/
            try
            {
                if (Directory.Exists(AppPaths.UpdateDir))
                    foreach (var file in Directory.GetFiles(AppPaths.UpdateDir, "setup_*.exe"))
                    {
                        try { File.Delete(file); } catch { }
                    }
            }
            catch { }
            Log.Info("Temp", "启动清理 temp 目录残留临时文件完成");
        }
        catch (Exception ex) { Log.Warn("Temp", $"启动清理临时目录失败: {ex.Message}"); }
    }

    /**清理过期PDF与孤儿分片，占用跳过*/
    public static int CleanupStaleFiles(string dir, int retentionDays, DateTime? nowUtc = null)
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(dir)) return 0;
            var now = nowUtc ?? DateTime.UtcNow;
            var pdfCutoff = now - TimeSpan.FromHours(Math.Max(retentionDays * 24.0, 1));
            var partCutoff = now - TimeSpan.FromDays(1);
            foreach (var file in Directory.GetFiles(dir, "*.pdf"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) >= pdfCutoff) continue;
                    File.Delete(file);
                    removed++;
                }
                catch { /**占用或无权限则跳过，下轮再试*/ }
            }
            foreach (var file in Directory.GetFiles(dir, "*.part"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) >= partCutoff) continue;
                    File.Delete(file);
                    removed++;
                }
                catch { }
            }
        }
        catch (Exception ex) { Log.Warn("Temp", $"定期清理下载目录失败: {ex.Message}"); }
        return removed;
    }

    /**创建任务临时PDF路径，含taskId*/
    public static string CreateTempPdfPath(string taskId)
    {
        return Path.Combine(AppPaths.TempDir, $"task_{SanitizeTaskId(taskId)}_{Guid.NewGuid():N}.pdf");
    }

    /**断点续传分片路径，按taskId稳定*/
    public static string CreatePartFilePath(string taskId)
    {
        return Path.Combine(AppPaths.TempDir, $"task_{SanitizeTaskId(taskId)}.part");
    }

    /**taskId文件名安全化*/
    private static string SanitizeTaskId(string taskId) =>
        string.Join("_", taskId.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));

    public static void DeleteFileQuietly(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) { Log.Warn("Temp", $"删除临时文件失败: {ex.Message}"); }
    }

    /**先写临时文件再替换，保证原子性*/
    public static void WriteAtomic(string path, string content)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        if (File.Exists(path))
            File.Replace(tmp, path, null);
        else
            File.Move(tmp, path);
    }

    /**按taskId删除其临时PDF*/
    public static void CleanupTaskFiles(string taskId)
    {
        if (string.IsNullOrEmpty(taskId)) return;
        try
        {
            string safe = string.Join("_", taskId.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
            foreach (var file in Directory.GetFiles(AppPaths.TempDir, $"task_{safe}_*.pdf"))
                DeleteFileQuietly(file);
        }
        catch (Exception ex) { Log.Warn("Temp", $"按任务清理临时文件失败: {ex.Message}"); }
    }

    /**保存未处理任务快照，空队列则删文件*/
    public static void SavePendingTasks(List<CloudPrintTask> tasks)
    {
        try
        {
            if (tasks.Count == 0)
            {
                if (File.Exists(AppPaths.PendingTasksFile)) File.Delete(AppPaths.PendingTasksFile);
                return;
            }
            /**先写tmp再替换，断电不留半截文件*/
            string tmp = AppPaths.PendingTasksFile + ".tmp";
            File.WriteAllText(tmp, Json.SerializeIndented(tasks));
            if (File.Exists(AppPaths.PendingTasksFile))
                File.Replace(tmp, AppPaths.PendingTasksFile, null);
            else
                File.Move(tmp, AppPaths.PendingTasksFile);
            Log.Info("Temp", $"持久化任务快照（{tasks.Count} 条，含执行中标记）");
        }
        catch (Exception ex) { Log.Error("Temp", "待处理任务持久化失败", ex: ex); }
    }

    /**恢复未过期任务，损坏JSON直接丢弃*/
    public static List<CloudPrintTask> LoadPendingTasks()
    {
        try
        {
            if (!File.Exists(AppPaths.PendingTasksFile)) return new List<CloudPrintTask>();
            var tasks = Json.Deserialize<List<CloudPrintTask>>(File.ReadAllText(AppPaths.PendingTasksFile));
            File.Delete(AppPaths.PendingTasksFile);
            var valid = (tasks ?? new List<CloudPrintTask>())
                .Where(t => !string.IsNullOrEmpty(t.TaskId))
                .Where(t => !t.ExpireAt.HasValue || t.ExpireAt.Value > DateTime.UtcNow)
                .ToList();
            if (valid.Count > 0)
                Log.Info("Temp", $"启动恢复 {valid.Count} 条未处理任务（其中执行中被中断 {tasks?.Count(t => t.LocalState == TaskLocalState.Executing) ?? 0} 条）");
            return valid;
        }
        catch (JsonException ex)
        {
            /**丢弃损坏文件，避免每次启动重试*/
            try { if (File.Exists(AppPaths.PendingTasksFile)) File.Delete(AppPaths.PendingTasksFile); } catch { }
            Log.Error("Temp", $"pending_tasks.json 损坏（JSON 解析失败），已丢弃损坏队列文件: {ex.Message}");
            return new List<CloudPrintTask>();
        }
        catch (Exception ex)
        {
            Log.Error("Temp", "待处理任务恢复失败", ex: ex);
            return new List<CloudPrintTask>();
        }
    }

    /**查询数据盘剩余空间MB，失败返回-1*/
    public static long GetFreeDiskMb()
    {
        try
        {
            var drive = new DriveInfo(AppPaths.TempDir.Substring(0, 3));
            return drive.IsReady ? drive.AvailableFreeSpace / 1024 / 1024 : -1;
        }
        catch { return -1; }
    }
}

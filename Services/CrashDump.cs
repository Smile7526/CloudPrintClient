using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CloudPrintClient.Services;

/**崩溃minidump捕获与滚动清理*/
public static class CrashDump
{
    [Flags]
    private enum MiniDumpType : uint
    {
        MiniDumpNormal = 0x00000000,
        MiniDumpWithDataSegs = 0x00000001,
        MiniDumpWithFullMemory = 0x00000002,
        MiniDumpWithHandleData = 0x00000004,
        MiniDumpWithThreadInfo = 0x00000040,
        MiniDumpWithIndirectlyReferencedMemory = 0x00000040,
        /**小型转储含线程、数据段、句柄*/
        MiniDumpSmall = MiniDumpNormal | MiniDumpWithDataSegs | 0x00000004 | 0x00000040
    }

    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MiniDumpWriteDump(
        IntPtr hProcess, uint processId, IntPtr hFile, uint dumpType,
        IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);

    /**写当前进程转储，失败不抛异常*/
    public static string? Write(string prefix = "crash")
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DumpDir);
            string file = Path.Combine(AppPaths.DumpDir, $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}.dmp");
            using var fs = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
            using var process = Process.GetCurrentProcess();
            bool ok = MiniDumpWriteDump(process.Handle, (uint)process.Id, fs.SafeFileHandle.DangerousGetHandle(),
                (uint)(MiniDumpType.MiniDumpWithDataSegs | MiniDumpType.MiniDumpWithHandleData | (MiniDumpType)0x00000040),
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (!ok)
            {
                Log.Warn("Dump", $"minidump 写入失败（Win32 错误 {Marshal.GetLastWin32Error()}）");
                return null;
            }
            Log.Error("Dump", $"崩溃 minidump 已生成: {file}");
            CleanupOldDumps();
            return file;
        }
        catch (Exception ex)
        {
            Log.Warn("Dump", $"minidump 写入异常: {ex.Message}");
            return null;
        }
    }

    /**仅保留最近5个转储防磁盘膨胀*/
    private static void CleanupOldDumps()
    {
        try
        {
            var files = new DirectoryInfo(AppPaths.DumpDir)
                .GetFiles("*.dmp")
                .OrderByDescending(f => f.LastWriteTime)
                .Skip(5);
            foreach (var f in files)
            {
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }
}

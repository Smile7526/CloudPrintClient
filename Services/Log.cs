using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace CloudPrintClient.Services;

/**异步日志与敏感信息脱敏*/
public static class Log
{
    private const long MaxFileBytes = 50 * 1024 * 1024;
    private const int RetainDays = 7;
    /**每6小时清理过期日志*/
    private const int CleanupIntervalHours = 6;

    /**队列上限防OOM并计数丢弃*/
    private const int MaxQueueLength = 20_000;

    private static readonly BlockingCollection<string> _queue = new(new ConcurrentQueue<string>(), MaxQueueLength);

    /**队列满累计丢弃条数*/
    public static long DroppedLines => System.Threading.Volatile.Read(ref _droppedLines);
    private static int _droppedLines;
    private static int _dropNotified;
    private static Thread? _writerThread;
    private static string _dir = "";
    private static volatile string _format = "Text"; /**日志格式：Text或Json*/
    private static volatile int _levelThreshold = LevelInfo;
    private static string _currentFile = "";
    private static string _currentDate = "";
    private static long _currentBytes;
    private static int _currentVolume = 0;
    /**常开写入器，须持有文件锁*/
    private static StreamWriter? _writer;
    private static readonly object _fileLock = new();
    private static System.Threading.Timer? _cleanupTimer;

    private const int LevelDebug = 0, LevelInfo = 1, LevelWarn = 2, LevelError = 3;

    private static readonly Regex BearerRegex = new Regex(@"(Bearer\s+)[^\s""]+", RegexOptions.Compiled);

    private static readonly Regex UrlParamRegex = new Regex(@"(?i)([?&](token|api_key|access_token|sign)=)[^&\s]+", RegexOptions.Compiled);

    private static readonly Regex TokenEqualsRegex = new Regex(@"(?i)(Token\s*=\s*)[^\s&]+", RegexOptions.Compiled);

    /**幂等初始化日志配置与线程*/
    public static void Init(string logDir, string format, string? level = null)
    {
        /**换目录时关闭写入器并重置*/
        lock (_fileLock)
        {
            bool dirChanged = !string.Equals(_dir, logDir, StringComparison.OrdinalIgnoreCase);
            _dir = logDir;
            if (dirChanged)
            {
                CloseWriterLocked();
                _currentFile = "";
                _currentDate = "";
                _currentBytes = 0;
                _currentVolume = 0;
            }
        }
        _format = string.Equals(format, "Json", StringComparison.OrdinalIgnoreCase) ? "Json" : "Text";
        SetLevel(level ?? "Info");

        /**写入线程仅启动一次*/
        if (_writerThread == null)
        {
            CleanupOldLogs();
            _cleanupTimer = new System.Threading.Timer(_ => CleanupOldLogs(), null,
                TimeSpan.FromHours(CleanupIntervalHours), TimeSpan.FromHours(CleanupIntervalHours));
            _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "LogWriter" };
            _writerThread.Start();
        }
    }

    /**运行时修改日志级别*/
    public static void SetLevel(string level)
    {
        _levelThreshold = level.ToUpperInvariant() switch
        {
            "DEBUG" => LevelDebug,
            "WARN" => LevelWarn,
            "ERROR" => LevelError,
            _ => LevelInfo
        };
    }

    public static string GetLevel() => _levelThreshold switch
    {
        LevelDebug => "Debug", LevelWarn => "Warn", LevelError => "Error", _ => "Info"
    };

    public static void Debug(string module, string message, string? taskId = null) => Write("DEBUG", LevelDebug, module, message, taskId, null);
    public static void Info(string module, string message, string? taskId = null) => Write("INFO", LevelInfo, module, message, taskId, null);
    public static void Warn(string module, string message, string? taskId = null) => Write("WARN", LevelWarn, module, message, taskId, null);
    public static void Error(string module, string message, string? taskId = null, Exception? ex = null)
        => Write("ERROR", LevelError, module, ex == null ? message : $"{message}\n{ex}", taskId, ex);

    private static void Write(string level, int levelNum, string module, string message, string? taskId, Exception? ex)
    {
        if (_writerThread == null) return; /**初始化前丢弃，低于阈值过滤*/
        if (levelNum < _levelThreshold) return;
        string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        string line = _format == "Json"
            ? Utils.Json.Serialize(new
            {
                time = now,
                level,
                module,
                taskId = taskId ?? "",
                message = Sanitize(message)
            })
            : $"[{now}] [{level}] [{module}] [{taskId ?? "-"}] {Sanitize(message)}";
        try
        {
            if (_queue.TryAdd(line))
            {
                NoticeDroppedLines();
                return;
            }
            /**队满丢弃本条，不阻塞业务*/
            System.Threading.Interlocked.Increment(ref _droppedLines);
        }
        catch { /**忽略已关闭队列异常*/ }
    }

    /**补写丢日志条数告警*/
    private static void NoticeDroppedLines()
    {
        int dropped = System.Threading.Volatile.Read(ref _droppedLines);
        if (dropped == 0 || dropped == _dropNotified) return;
        _dropNotified = dropped;
        try
        {
            string notice = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [WARN] [Log] [-] " +
                            $"日志写入速度跟不上（队列上限 {MaxQueueLength}），期间已丢弃 {dropped} 条日志（不影响打印业务）";
            _queue.TryAdd(notice);
        }
        catch { }
    }

    /**强制脱敏令牌，保留业务字段*/
    public static string Sanitize(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;
        var s = BearerRegex.Replace(raw, "$1***");
        s = UrlParamRegex.Replace(s, "$1***");
        s = TokenEqualsRegex.Replace(s, "$1***");
        return s;
    }

    /**常开写入，逐行刷新自愈*/
    private static void WriterLoop()
    {
        try
        {
            foreach (var line in _queue.GetConsumingEnumerable())
            {
                try
                {
                    lock (_fileLock)
                    {
                        RollIfNeeded(line.Length + 2);
                        _writer!.WriteLine(line);
                        _writer.Flush();
                        /**按流位置计字节防分卷偏晚*/
                        _currentBytes = _writer.BaseStream.Position;
                    }
                }
                catch
                {
                    /**写盘失败关写入器待自愈*/
                    CloseWriterLocked();
                }
            }
        }
        finally
        {
            /**退出时落盘并关闭句柄*/
            lock (_fileLock)
            {
                CloseWriterLocked();
            }
        }
    }

    /**持锁按日期或体积换卷*/
    private static void RollIfNeeded(int incoming)
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd");
        if (_currentFile == "" || _currentDate != today)
        {
            _currentDate = today;
            _currentVolume = 0;
            _currentFile = Path.Combine(_dir, $"{today}.log");
            OpenWriterLocked();
        }
        else if (_writer == null)
        {
            /**按原路径重开续写*/
            OpenWriterLocked();
        }
        else if (_currentBytes + incoming > MaxFileBytes)
        {
            _currentVolume++;
            _currentFile = Path.Combine(_dir, $"{_currentDate}.{_currentVolume}.log");
            OpenWriterLocked();
        }
    }

    /**持锁打开当前卷并续写*/
    private static void OpenWriterLocked()
    {
        CloseWriterLocked();
        _currentBytes = File.Exists(_currentFile) ? new FileInfo(_currentFile).Length : 0;
        /**读写共享，双方均须声明*/
        var stream = new FileStream(_currentFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    /**持锁关闭写入器并吞异常*/
    private static void CloseWriterLocked()
    {
        try { _writer?.Flush(); } catch { }
        try { _writer?.Dispose(); } catch { }
        _writer = null;
    }

    /**清理7天前旧日志*/
    public static void CleanupOldLogs()
    {
        try
        {
            if (!Directory.Exists(_dir)) return;
            var deadline = DateTime.Now.AddDays(-RetainDays);
            foreach (var file in Directory.GetFiles(_dir, "*.log"))
            {
                if (File.GetLastWriteTime(file) < deadline)
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }
    }

    /**加锁截断日志并重置计数*/
    public static void ClearFile(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (_fileLock)
        {
            try
            {
                bool isCurrent = string.Equals(path, _currentFile, StringComparison.OrdinalIgnoreCase);
                /**先关写入器再截断防冲突*/
                if (isCurrent) CloseWriterLocked();
                /**截断为0字节避免残留BOM*/
                if (File.Exists(path)) File.WriteAllBytes(path, Array.Empty<byte>());
                if (isCurrent)
                    _currentBytes = 0;
            }
            catch { }
        }
    }

    public static void Flush(int waitMs = 1500)
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (_queue.Count > 0 && sw.ElapsedMilliseconds < waitMs) Thread.Sleep(50);
            _queue.CompleteAdding();
        }
        catch { }
    }
}

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CloudPrintClient.Utils;

/**错误码与异常映射*/
public static class ErrorCode
{
    public const string NO_BIND_PRINTER = "NO_BIND_PRINTER";
    public const string FILE_DOWNLOAD_FAIL = "FILE_DOWNLOAD_FAIL";
    public const string PDF_PARSE_ERROR = "PDF_PARSE_ERROR";
    public const string PRINTER_OFFLINE = "PRINTER_OFFLINE";
    public const string PRINT_SPOOLER_STOP = "PRINT_SPOOLER_STOP";
    public const string PARAM_NOT_SUPPORT = "PARAM_NOT_SUPPORT";
    public const string INNER_EXCEPTION = "INNER_EXCEPTION";
    public const string TASK_EXPIRED = "TASK_EXPIRED";
    public const string TOKEN_INVALID = "TOKEN_INVALID";
    public const string NETWORK_TIMEOUT = "NETWORK_TIMEOUT";
    public const string DISK_FULL = "DISK_FULL";
    public const string PRINTER_BUSY = "PRINTER_BUSY";
    public const string PRINTER_HARDWARE_ERROR = "PRINTER_HARDWARE_ERROR";
    public const string UNSUPPORTED_FILE_FORMAT = "UNSUPPORTED_FILE_FORMAT";
    public const string TASK_DUPLICATE = "TASK_DUPLICATE";
    public const string FILE_HASH_MISMATCH = "FILE_HASH_MISMATCH";
    /**PDF已加密*/
    public const string PDF_ENCRYPTED = "PDF_ENCRYPTED";
    /**PDF超过200MB*/
    public const string PDF_TOO_LARGE = "PDF_TOO_LARGE";
    /**打印任务超时*/
    public const string PRINT_TIMEOUT = "PRINT_TIMEOUT";
    /**队列已满拒绝新任务*/
    public const string QUEUE_OVERFLOW = "QUEUE_OVERFLOW";
    /**中断任务交由云端处理*/
    public const string TASK_INTERRUPTED = "TASK_INTERRUPTED";
    /**页码范围无效*/
    public const string PAGE_RANGE_INVALID = "PAGE_RANGE_INVALID";
    /**打印线程硬超时*/
    public const string PRINT_HUNG = "PRINT_HUNG";
    /**用户取消排队任务*/
    public const string TASK_CANCELLED = "TASK_CANCELLED";

    /**可重试错误码白名单*/
    private static readonly HashSet<string> RetryableCodes = new(StringComparer.Ordinal)
    {
        PRINTER_OFFLINE,
        PRINTER_BUSY,
        PRINT_SPOOLER_STOP,
        NETWORK_TIMEOUT,
        FILE_DOWNLOAD_FAIL,
        DISK_FULL
    };

    /**判断错误码可否重试*/
    public static bool IsRetryable(string? errorCode)
        => !string.IsNullOrEmpty(errorCode) && RetryableCodes.Contains(errorCode!);

    /**异常类型映射错误码*/
    public static string FromException(Exception ex)
    {
        return ex switch
        {
            PrintClientException pce => pce.ErrorCode,
            TimeoutException => NETWORK_TIMEOUT,
            OperationCanceledException => NETWORK_TIMEOUT,
            SocketException => NETWORK_TIMEOUT,
            WebSocketException => NETWORK_TIMEOUT,
            PdfiumViewer.PdfException => PDF_PARSE_ERROR,
            JsonException or JsonReaderException => PDF_PARSE_ERROR,
            UnauthorizedAccessException => TOKEN_INVALID,
            /**队列忙可重试*/
            System.ComponentModel.Win32Exception w32 when IsBusyMessage(w32.Message) => PRINTER_BUSY,
            _ => INNER_EXCEPTION
        };
    }

    /**判断是否为队列忙*/
    private static bool IsBusyMessage(string? msg)
    {
        if (string.IsNullOrEmpty(msg)) return false;
        string m = msg!.ToLowerInvariant();
        return m.Contains("busy") || m.Contains("in use") || m.Contains("queue is full")
            || msg.Contains("忙") || msg.Contains("占用");
    }
}

/**携带错误码的异常*/
public class PrintClientException : Exception
{
    public string ErrorCode { get; }

    public PrintClientException(string errorCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
    }
}

/**全局JSON序列化配置*/
public static class Json
{
    public static readonly JsonSerializerSettings Settings = new()
    {
        ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Include,
        DateFormatHandling = DateFormatHandling.IsoDateFormat,
        DateTimeZoneHandling = DateTimeZoneHandling.Utc
    };

    public static string Serialize(object value) => JsonConvert.SerializeObject(value, Formatting.None, Settings);

    public static string SerializeIndented(object value) => JsonConvert.SerializeObject(value, Formatting.Indented, Settings);

    public static T? Deserialize<T>(string json) where T : class
        => JsonConvert.DeserializeObject<T>(json, Settings);

    public static JObject? TryParseObject(string json)
    {
        try { return JsonConvert.DeserializeObject(json) as JObject; }
        catch { return null; }
    }
}

/**限长读取防OOM*/
public static class LimitedRead
{
    /**默认读取上限4MB*/
    public const int DefaultMaxBytes = 4 * 1024 * 1024;

    private const int ChunkBytes = 64 * 1024;

    /**限长读取响应文本*/
    public static async Task<string?> ReadStringAsync(System.Net.Http.HttpContent content, int maxBytes = DefaultMaxBytes, CancellationToken ct = default)
    {
        try
        {
            long? declared = content.Headers.ContentLength;
            if (declared.HasValue && declared.Value > maxBytes) return null;

            ct.ThrowIfCancellationRequested();
            using var stream = await content.ReadAsStreamAsync();
            using var cancel = ct.Register(stream.Dispose);
            using var ms = new MemoryStream(Math.Min(ChunkBytes * 4, maxBytes));
            var buffer = new byte[ChunkBytes];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
            {
                if (ms.Length + read > maxBytes) return null;
                ms.Write(buffer, 0, read);
            }
            return System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }
        catch { return null; }
    }

    /**限长读取文本流*/
    public static async Task<string?> ReadToEndAsync(TextReader reader, int maxChars = 4096, CancellationToken ct = default)
    {
        try
        {
            var sb = new System.Text.StringBuilder(Math.Min(maxChars, 256));
            using var cancel = ct.Register(reader.Dispose);
            var buffer = new char[1024];
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                if (sb.Length + read > maxChars) return null;
                sb.Append(buffer, 0, read);
            }
            return sb.ToString();
        }
        catch { return null; }
    }
}

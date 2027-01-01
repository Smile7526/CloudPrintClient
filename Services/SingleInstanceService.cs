using System.IO.Pipes;
using CloudPrintClient.Utils;

namespace CloudPrintClient.Services;

/**单实例Mutex与命名管道唤起*/
public class SingleInstanceService : IDisposable
{
    private Mutex? _mutex;
    private Thread? _owner;
    private Task? _listener;
    private CancellationTokenSource? _cts;

    /**收到唤起请求事件*/
    public event Action? ShowRequested;

    /**安装器升级前请求优雅退出*/
    public event Action? ExitRequested;

    /**尝试获取单实例锁*/
    public bool TryAcquire(string clientId)
    {
        if (_mutex != null) throw new InvalidOperationException("已持有单实例锁");
        _mutex = new Mutex(true, $"Global\\CloudPrintClient_{clientId}", out bool createdNew);
        if (createdNew)
        {
            _owner = Thread.CurrentThread;
            try { StartPipeServer(clientId); }
            catch { Dispose(); throw; }
            return true;
        }
        _mutex.Dispose();
        _mutex = null;
        return false;
    }

    /**第二实例唤起已有主窗口*/
    public static void SignalExistingInstance(string clientId)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", $"CloudPrintClient_{clientId}", PipeDirection.Out);
            client.Connect(3000);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.Write("SHOW");
        }
        catch (Exception ex)
        {
            Log.Warn("SingleInstance", $"唤起已有实例失败: {ex.Message}");
        }
    }

    /**第二实例通知已有实例退出*/
    public static void SignalExit(string clientId)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", $"CloudPrintClient_{clientId}", PipeDirection.Out);
            client.Connect(3000);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.Write("EXIT");
            Log.Info("SingleInstance", "已通知运行中的客户端优雅退出（--exit 信号）");
        }
        catch (Exception ex)
        {
            Log.Warn("SingleInstance", $"通知已有实例退出失败: {ex.Message}");
        }
    }

    private void StartPipeServer(string clientId)
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _listener = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream($"CloudPrintClient_{clientId}", PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(ct);
                    using var reader = new StreamReader(server);
                    /**限长读管道消息防OOM*/
                    string? message = await LimitedRead.ReadToEndAsync(reader, maxChars: 4096, ct);
                    if (message == null || ct.IsCancellationRequested) continue;
                    string cmd = message.Trim();
                    if (cmd.Equals("SHOW", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Info("SingleInstance", "收到二次启动唤起请求，显示主窗口");
                        ShowRequested?.Invoke();
                    }
                    else if (cmd.Equals("EXIT", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Info("SingleInstance", "收到安装器优雅退出请求，开始收尾退出");
                        ExitRequested?.Invoke();
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Log.Warn("SingleInstance", $"管道监听异常: {ex.Message}");
                    try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
                }
            }
        });
    }

    public void Dispose()
    {
        if (_mutex == null) return;
        if (_owner != Thread.CurrentThread) throw new InvalidOperationException("单实例锁必须由启动线程释放");
        try
        {
            _cts?.Cancel();
            if (_listener != null && !_listener.IsCompleted) Task.WaitAny(new[] { _listener }, 500);
            if (_listener == null || _listener.IsCompleted) _cts?.Dispose();
        }
        finally
        {
            try { _mutex.ReleaseMutex(); }
            finally { _mutex.Dispose(); _mutex = null; _owner = null; }
        }
        GC.SuppressFinalize(this);
    }
}

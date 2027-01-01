using CloudPrintClient.Models;
using CloudPrintClient.Utils;

namespace CloudPrintClient.Services;

/**PDF下载：续传、校验与限额*/
public class FileDownloadService
{
    private readonly ConfigService _config;
    private readonly CloudConnectionService _cloud;
    private const long MinFreeDiskBytes = 200 * 1024 * 1024;
    /**单文件上限300MB防写满磁盘*/
    private const long MaxDownloadBytes = 300L * 1024 * 1024;
    /**等待响应头超时30秒*/
    private static readonly TimeSpan ResponseHeaderTimeout = TimeSpan.FromSeconds(30);
    /**空闲60秒超时，不用整单超时*/
    private static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromSeconds(60);

    public FileDownloadService(ConfigService config, CloudConnectionService cloud)
    {
        _config = config;
        _cloud = cloud;
    }

    public async Task<string> DownloadAsync(CloudPrintTask task)
    {
        /**空间不足拒绝下载并上报*/
        try
        {
            var drive = new DriveInfo(AppPaths.TempDir.Substring(0, 3));
            if (drive.IsReady && drive.AvailableFreeSpace < MinFreeDiskBytes)
                throw new PrintClientException(ErrorCode.DISK_FULL, $"本地磁盘空间不足（剩余 {drive.AvailableFreeSpace / 1024 / 1024}MB）");
        }
        catch (PrintClientException) { throw; }
        catch { }

        string tempFile = TempFileManager.CreateTempPdfPath(task.TaskId);
        /**分片路径稳定以支持续传*/
        string partFile = TempFileManager.CreatePartFilePath(task.TaskId);
        var cfg = _config.Config.CloudServerConfig;
        /**不设整单超时，改分段限时*/
        using var http = _cloud.BuildHttpClient(System.Threading.Timeout.InfiniteTimeSpan, allowAutoRedirect: false);

        long existingBytes = 0;
        if (File.Exists(partFile))
        {
            try { existingBytes = new FileInfo(partFile).Length; } catch { existingBytes = 0; }
            if (existingBytes > 0)
                Log.Info("Download", $"发现未完成分片 {existingBytes / 1024}KB，尝试断点续传", task.TaskId);
        }

        /**统一落到配置服务器地址*/
        var downloadUrl = OriginPolicy.Resolve(cfg, task.FileDownloadUrl);

        HttpRequestMessage BuildRequest(long resumeFrom)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            /**带Range头从断点续传*/
            if (resumeFrom > 0)
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(resumeFrom, null);

            OriginPolicy.AuthorizeDownload(cfg, request);
            return request;
        }

        HttpResponseMessage resp;
        bool serverSupportsResume = false;
        using var headerCts = new CancellationTokenSource(ResponseHeaderTimeout);
        using var retryCts = new CancellationTokenSource();
        try
        {
            using var req = BuildRequest(existingBytes);
            resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);

            /**分片越界416时丢弃重下*/
            if (resp.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0)
            {
                resp.Dispose();
                Log.Warn("Download", "服务端返回 416（本地分片长度与文件不符），丢弃分片后从头下载", task.TaskId);
                TempFileManager.DeleteFileQuietly(partFile);
                existingBytes = 0;
                using var freshReq = BuildRequest(0);
                retryCts.CancelAfter(ResponseHeaderTimeout);
                resp = await http.SendAsync(freshReq, HttpCompletionOption.ResponseHeadersRead, retryCts.Token);
            }
        }
        catch (OperationCanceledException ex) when (headerCts.IsCancellationRequested || retryCts.IsCancellationRequested)
        {
            throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL,
                $"下载请求超时（{ResponseHeaderTimeout.TotalSeconds:F0} 秒内未收到服务端响应）", ex);
        }
        catch (Exception ex)
        {
            /**网络抖动保留分片续传*/
            throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL, $"下载请求失败: {ex.Message}", ex);
        }

        using (resp)
        {
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL, "下载文件不存在（404）");
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized || resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
                throw new PrintClientException(ErrorCode.TOKEN_INVALID, $"下载鉴权失败: HTTP {(int)resp.StatusCode}");
            if (!resp.IsSuccessStatusCode && resp.StatusCode != System.Net.HttpStatusCode.PartialContent)
                throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL, $"下载失败，HTTP {(int)resp.StatusCode}");

            /**206追加续传，200从头下载*/
            bool resume = resp.StatusCode == System.Net.HttpStatusCode.PartialContent;
            if (resume)
            {
                var range = resp.Content.Headers.ContentRange;
                if (range == null || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                    || range.From != existingBytes || !range.To.HasValue || !range.Length.HasValue
                    || range.To != range.Length - 1)
                {
                    TempFileManager.DeleteFileQuietly(partFile);
                    throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL, "续传范围与文件不一致，已清理分片，请重新下载");
                }
            }
            serverSupportsResume = resume;
            if (!resume && existingBytes > 0)
            {
                Log.Info("Download", "服务端不支持断点续传，从头下载", task.TaskId);
                existingBytes = 0;
            }

            long declaredLength = resp.Content.Headers.ContentLength ?? 0;
            if (declaredLength > MaxDownloadBytes || existingBytes + declaredLength > MaxDownloadBytes)
            {
                TempFileManager.DeleteFileQuietly(partFile);
                throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL,
                    $"文件超过 {MaxDownloadBytes / 1024 / 1024}MB 上限（声明大小 {declaredLength / 1024 / 1024}MB），已中止下载");
            }

            try
            {
                using var fs = new FileStream(partFile, resume ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
                /**流式边写边计量防超限*/
                var buffer = new byte[81920];
                long written = resume ? existingBytes : 0;
                using var src = await resp.Content.ReadAsStreamAsync();
                using var idle = new CancellationTokenSource();
                int read;
                using var abort = idle.Token.Register(src.Dispose);
                while (true)
                {
                    /**空闲超时监控连接挂死*/
                    idle.CancelAfter(DownloadIdleTimeout);
                    try { read = await src.ReadAsync(buffer, 0, buffer.Length, idle.Token); }
                    catch (Exception ex) when (idle.IsCancellationRequested)
                    {
                        throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL,
                            $"下载中断：连续 {DownloadIdleTimeout.TotalSeconds:F0} 秒未收到数据（网络中断或服务端停止响应）", ex);
                    }
                    idle.CancelAfter(Timeout.Infinite);
                    idle.Token.ThrowIfCancellationRequested();
                    if (read <= 0) break;
                    written += read;
                    if (written > MaxDownloadBytes)
                    {
                        await fs.FlushAsync();
                        fs.Close();
                        TempFileManager.DeleteFileQuietly(partFile);
                        throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL,
                            $"文件实际大小超过 {MaxDownloadBytes / 1024 / 1024}MB 上限，已中止下载并清理分片");
                    }
                    await fs.WriteAsync(buffer, 0, read);
                }
                long? expectedBytes = resume ? resp.Content.Headers.ContentRange!.Length : resp.Content.Headers.ContentLength;
                if (expectedBytes.HasValue && written != expectedBytes)
                    throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL, $"下载长度不符，收到 {written} 字节，预期 {expectedBytes} 字节");
            }
            catch (PrintClientException) { throw; }
            catch (Exception ex)
            {
                /**写入失败保留分片待续传*/
                throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL, $"下载写入失败: {ex.Message}", ex);
            }
        }

        var info = new FileInfo(partFile);
        if (info.Length == 0)
        {
            TempFileManager.DeleteFileQuietly(partFile);
            throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL, "下载文件为空");
        }

        /**PDF魔数可出现在前1024字节*/
        using (var fs = info.OpenRead())
        {
            var head = new byte[1024];
            int read = await fs.ReadAsync(head, 0, head.Length);
            bool isPdf = false;
            for (int i = 0; i <= read - 4; i++)
            {
                if (head[i] == '%' && head[i + 1] == 'P' && head[i + 2] == 'D' && head[i + 3] == 'F') { isPdf = true; break; }
            }
            if (!isPdf)
            {
                fs.Close();
                TempFileManager.DeleteFileQuietly(partFile);
                throw new PrintClientException(ErrorCode.UNSUPPORTED_FILE_FORMAT, "文件格式不支持（非 PDF）");
            }
        }

        /**流式SHA256校验防内存占用*/
        if (!string.IsNullOrEmpty(task.FileHash))
        {
            string expected = task.FileHash.Trim();
            if (expected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) expected = expected.Substring("sha256:".Length);
            if (!string.IsNullOrEmpty(expected))
            {
                string actual;
                using (var fs = info.OpenRead())
                    actual = await RuntimeCompat.FileHashAsync(fs);
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    /**校验失败删除分片重下*/
                    TempFileManager.DeleteFileQuietly(partFile);
                    throw new PrintClientException(ErrorCode.FILE_HASH_MISMATCH, "文件 Hash 校验失败（SHA256 不匹配）");
                }
                /**记录实际Hash供云端对账*/
                task.DownloadedSha256 = actual;
                Log.Debug("Download", $"文件 Hash 校验通过: {actual.Substring(0, 16)}...", task.TaskId);
            }
        }

        /**校验通过改名正式文件*/
        File.Move(partFile, tempFile);
        Log.Info("Download", $"文件下载完成: {info.Length / 1024}KB -> {tempFile}{(existingBytes > 0 ? $"（续传 {existingBytes / 1024}KB）" : "")}", task.TaskId);
        Log.Debug("Download", $"下载明细: 本次续传起点={existingBytes / 1024}KB 最终大小={info.Length}字节 服务端支持续传={serverSupportsResume}", task.TaskId);
        return tempFile;
    }
}

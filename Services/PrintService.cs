using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.Printing;
using CloudPrintClient.Models;
using CloudPrintClient.Utils;
using PdfiumViewer;

namespace CloudPrintClient.Services;

/**本地打印执行核心*/
public class PrintService
{
    private readonly ConfigService _config;
    private readonly PrinterService _printer;
    private readonly FileDownloadService _downloader;
    private readonly ReportService _report;

    public PrintService(ConfigService config, PrinterService printer, FileDownloadService downloader, ReportService report)
    {
        _config = config;
        _printer = printer;
        _downloader = downloader;
        _report = report;
    }


    /**处理打印任务，可重试失败仅终态上报*/
    public virtual async Task<PrintTaskReportData> ProcessTaskAsync(CloudPrintTask task, int attempt = 1, int maxAttempts = 1,
        Action<QueueStage>? onStage = null)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = new PrintTaskReportData { TaskId = task.TaskId, Attempt = attempt };
        string? tempFile = null;
        string? document = null;
        string? submittedDevice = null;

        try
        {
            /**过期任务直接拒绝*/
            if (task.ExpireAt.HasValue && task.ExpireAt.Value < DateTime.UtcNow)
                throw new PrintClientException(ErrorCode.TASK_EXPIRED, "任务已过期");

            /**先合并参数再路由*/
            var finalParam = MergePrintParam(task.PrintParam);
            result.EffectiveParam = finalParam;
            result.Copies = finalParam.Copies;
            Log.Debug("Print", $"生效参数: 纸张={finalParam.PaperSize} 方向={finalParam.Orientation} 份数={finalParam.Copies} " +
                              $"色彩={finalParam.ColorMode} 双面={finalParam.Duplex} 页码=[{finalParam.PageRange}] " +
                              $"N-up={finalParam.PagesPerSheet} 缩放={finalParam.ScaleMode}({finalParam.CustomScalePercent}%)", task.TaskId);

            /**路由选打印机，测试页不改投*/
            var route = task.LocalFileOverride != null && !string.IsNullOrWhiteSpace(task.TargetDevicePath)
                ? new RouteDecision { DevicePath = task.TargetDevicePath, RouteReason = PrinterRouter.ReasonTarget }
                : _printer.RouteTask(task, finalParam);
            result.RouteReason = route.RouteReason;
            result.RouteDetail = route.RouteDetail;
            result.TargetFallback = route.TargetFallback;
            if (string.IsNullOrEmpty(route.DevicePath))
                throw new PrintClientException(ErrorCode.NO_BIND_PRINTER, "未绑定打印机");

            string devicePath = route.DevicePath;
            Log.Info("Print", $"打印机路由: {route.Printer?.PrinterName ?? devicePath} [{devicePath}] 依据={route.RouteReason}" +
                             (string.IsNullOrEmpty(route.RouteDetail) ? "" : $"（{route.RouteDetail}）") +
                             (route.TargetFallback ? " targetFallback=true" : ""), task.TaskId);

            /**下载前释放打印队列句柄*/
            result.DevicePath = devicePath;
            using (var session = PrinterService.OpenQueue(devicePath))
            {
                if (session == null)
                    throw new PrintClientException(ErrorCode.PRINTER_OFFLINE, "目标打印机不可达");
                var queue = session.Queue;
                result.PrinterName = SafeQueueName(queue, route.Printer?.PrinterName ?? devicePath);
                try
                {
                    queue.Refresh();
                    if (!PrinterService.ReadStatus(queue).IsOnline)
                        throw new PrintClientException(ErrorCode.PRINTER_OFFLINE, "打印机离线或不可用");
                }
                catch (Exception ex) when (ex is not PrintClientException)
                {
                    throw new PrintClientException(ErrorCode.PRINTER_OFFLINE, "无法读取打印机状态", ex);
                }
            }

            /**下载PDF并校验，测试页用本地文件*/
            if (task.LocalFileOverride == null) onStage?.Invoke(QueueStage.Downloading);
            tempFile = task.LocalFileOverride ?? await _downloader.DownloadAsync(task);

            /**超过200MB的PDF直接拒绝*/
            const long MaxPdfBytes = 200L * 1024 * 1024;
            var pdfInfo = new FileInfo(tempFile);
            if (pdfInfo.Length > MaxPdfBytes)
                throw new PrintClientException(ErrorCode.PDF_TOO_LARGE,
                    $"PDF 文件过大（{pdfInfo.Length / 1024 / 1024}MB > 200MB 上限），已拒绝打印");
            result.FileBytes = pdfInfo.Length;
            result.FileHashEcho = task.DownloadedSha256 ?? "";
            Log.Debug("Print", $"文件就绪: {pdfInfo.Length / 1024}KB, sha256=" +
                               (string.IsNullOrEmpty(result.FileHashEcho) ? "-" : result.FileHashEcho.Substring(0, Math.Min(16, result.FileHashEcho.Length))), task.TaskId);

            /**执行打印，含能力与加密校验*/
            onStage?.Invoke(QueueStage.Printing);
            document = _printer.RegisterDocument(devicePath, task.TaskId);
            var (pages, sheets) = await DoPrintAsync(tempFile, finalParam, devicePath, task.TaskId, document);
            submittedDevice = devicePath;
            result.TotalPages = pages;
            result.PrintedSheets = sheets;
            result.Status = "success";
            result.FinalStatus = "queued";

        }
        catch (Exception ex)
        {
            result.Status = "failed";
            result.FinalStatus = "failed";
            result.ErrorMsg = ex.Message;
            result.ErrorCode = MapPrintError(ex);
            result.Retryable = ErrorCode.IsRetryable(result.ErrorCode);
            Log.Error("Print", $"打印失败 [{result.ErrorCode}]（第 {attempt}/{maxAttempts} 次尝试，可重试={result.Retryable}）: {ex.Message}", task.TaskId, ex);
        }
        finally
        {
            stopwatch.Stop();
            result.PrintCostMs = stopwatch.ElapsedMilliseconds;

            /**可重试失败等末次再上报*/
            bool suppress = result.Retryable && attempt < maxAttempts;
            if (suppress)
                Log.Warn("Print", $"本次失败属可重试故障，暂不上报（等待重试后上报终态）: {task.TaskId}", task.TaskId);
            else
            {
                await _report.ReportAsync(ReportEventType.PrintTaskResult, result);
                if (submittedDevice != null && document != null && _config.Config.EnablePrintCompletionConfirm)
                {
                    var owner = _report.CaptureAttempt(result.TaskId);
                    var snapshot = CloneResult(result);
                    _ = Task.Run(() => PollPrintCompletionAsync(submittedDevice, document, snapshot, owner));
                }
            }

            /**临时PDF按配置保留，分片不删*/
            int retentionDays = _config.Config.PrintFileRetentionDays;
            if (retentionDays > 0)
            {
                if (!string.IsNullOrEmpty(tempFile) && File.Exists(tempFile))
                    Log.Debug("Print", $"打印文件按配置保留 {retentionDays} 天: {Path.GetFileName(tempFile)}", task.TaskId);
            }
            else
            {
                TempFileManager.DeleteFileQuietly(tempFile);
            }
        }
        return result;
    }

    private static string SafeQueueName(PrintQueue? queue, string fallback)
    {
        try { return string.IsNullOrEmpty(queue?.Name) ? fallback : queue!.Name; }
        catch { return fallback; }
    }

    /**打印异常映射为细分错误码*/
    private static string MapPrintError(Exception ex)
    {
        /**加密PDF优先映射独立错误码*/
        if (ex is PdfiumViewer.PdfException pdfEx)
        {
            string msg = pdfEx.Message.ToLowerInvariant();
            if (msg.Contains("password") || msg.Contains("encrypt"))
                return ErrorCode.PDF_ENCRYPTED;
            return ErrorCode.PDF_PARSE_ERROR;
        }
        return ErrorCode.FromException(ex);
    }

    private static PrintTaskReportData CloneResult(PrintTaskReportData r) => new()
    {
        TaskId = r.TaskId,
        Status = r.Status,
        FinalStatus = r.FinalStatus,
        PrinterName = r.PrinterName,
        DevicePath = r.DevicePath,
        EffectiveParam = r.EffectiveParam,
        ErrorCode = r.ErrorCode,
        ErrorMsg = r.ErrorMsg,
        PrintCostMs = r.PrintCostMs,
        TotalPages = r.TotalPages,
        PrintedSheets = r.PrintedSheets,
        Copies = r.Copies,
        FileBytes = r.FileBytes,
        FileHashEcho = r.FileHashEcho,
        Attempt = r.Attempt,
        TargetFallback = r.TargetFallback,
        RouteReason = r.RouteReason,
        RouteDetail = r.RouteDetail
    };


    /**合并打印参数，云端可覆盖本地*/
    public PrintEffectiveParam MergePrintParam(CloudPrintParam? cloud)
    {
        var local = _config.Config.LocalPrintParam;
        var eff = new PrintEffectiveParam
        {
            PaperSize = local.PaperSize,
            Orientation = local.Orientation,
            Copies = RuntimeCompat.Clamp(local.Copies, 1, 99),
            ColorMode = local.ColorMode,
            Duplex = local.Duplex,
            PageRange = local.PageRange ?? "",
            PagesPerSheet = local.PagesPerSheet,
            ScaleMode = local.ScaleMode,
            CustomScalePercent = local.CustomScalePercent
        };

        if (_config.Config.AllowCloudOverrideParam && cloud != null)
        {
            if (!string.IsNullOrEmpty(cloud.PaperSize)) eff.PaperSize = cloud.PaperSize!;
            if (!string.IsNullOrEmpty(cloud.Orientation)) eff.Orientation = cloud.Orientation!;
            if (cloud.Copies is > 0) eff.Copies = RuntimeCompat.Clamp(cloud.Copies.Value, 1, 99);
            if (!string.IsNullOrEmpty(cloud.ColorMode)) eff.ColorMode = cloud.ColorMode!;
            if (!string.IsNullOrEmpty(cloud.Duplex)) eff.Duplex = cloud.Duplex!;
            if (cloud.PageRange != null) eff.PageRange = cloud.PageRange;
            if (cloud.PagesPerSheet is > 0) eff.PagesPerSheet = cloud.PagesPerSheet.Value;
            if (!string.IsNullOrEmpty(cloud.ScaleMode)) eff.ScaleMode = cloud.ScaleMode!;
            if (cloud.CustomScalePercent is > 0) eff.CustomScalePercent = RuntimeCompat.Clamp(cloud.CustomScalePercent.Value, 10, 200);
        }
        return eff;
    }


    /**执行打印并返回页数与张数*/
    private async Task<(int Pages, int Sheets)> DoPrintAsync(string pdfPath, PrintEffectiveParam param, string devicePath, string taskId, string documentName)
    {
        _printer.EnsureSpoolerRunning();

        /**硬件能力校验，读取失败则跳过*/
        var cap = _printer.GetCapabilities(devicePath);
        if (cap.ReadSucceeded)
        {
            if (param.ColorMode == "Color" && !cap.SupportsColor)
                throw new PrintClientException(ErrorCode.PARAM_NOT_SUPPORT, "打印机不支持彩色打印");
            if (param.Duplex != "None" && !cap.SupportsDuplex)
                throw new PrintClientException(ErrorCode.PARAM_NOT_SUPPORT, "打印机不支持双面打印");
            /**自定义纸张跳过尺寸校验*/
            if (cap.SupportedPaperSizes.Count > 0
                && !IsCustomPaper(param.PaperSize)
                && !cap.SupportedPaperSizes.Contains(param.PaperSize))
                throw new PrintClientException(ErrorCode.PARAM_NOT_SUPPORT, $"打印机不支持纸张 {param.PaperSize}");
        }
        else
        {
            Log.Warn("Print", "打印机硬件能力读取失败，跳过参数支持性校验", taskId);
        }

        /**单文件发布需预加载pdfium库*/
        PdfiumNative.EnsureLoaded();

        /**PDF句柄须释放后再删临时文件*/
        PdfDocument pdf;
        try
        {
            pdf = PdfDocument.Load(pdfPath);
        }
        catch (PdfiumViewer.PdfException ex)
        {
            /**加密PDF不支持密码，返回专用码*/
            string msg = ex.Message.ToLowerInvariant();
            if (msg.Contains("password") || msg.Contains("encrypt"))
                throw new PrintClientException(ErrorCode.PDF_ENCRYPTED, "PDF 文件已加密，无法打印（客户端不支持密码输入）", ex);
            throw new PrintClientException(ErrorCode.PDF_PARSE_ERROR, $"PDF 解析失败（文件可能损坏）: {ex.Message}", ex);
        }
        using var document = pdf;
        var pageIndices = PageRangeParser.Parse(param.PageRange, document.PageCount);
        if (pageIndices.Count == 0)
            /**页码全越界属参数错误*/
            throw new PrintClientException(ErrorCode.PAGE_RANGE_INVALID,
                $"页码范围无有效页（PDF 共 {document.PageCount} 页，请求 [{param.PageRange}]）");

        var submitWatch = System.Diagnostics.Stopwatch.StartNew();
        using var engine = new PdfPrintEngine(document, pageIndices, param)
        {
            DocumentName = documentName,
            OriginAtMargins = false
        };

        var settings = engine.PrinterSettings;
        settings.PrinterName = devicePath;
        if (!settings.IsValid)
            throw new PrintClientException(ErrorCode.PRINTER_OFFLINE, "打印机设备路径无效或离线");

        settings.Copies = (short)RuntimeCompat.Clamp(param.Copies, 1, 99);
        settings.Collate = true;
        try { settings.Duplex = param.Duplex switch { "LongEdge" => Duplex.Vertical, "ShortEdge" => Duplex.Horizontal, _ => Duplex.Simplex }; }
        catch (Exception ex) { Log.Warn("Print", $"设置双面参数失败（驱动可能不支持）: {ex.Message}", taskId); }

        engine.DefaultPageSettings.Landscape = param.Orientation == "Landscape";
        try { engine.DefaultPageSettings.Color = param.ColorMode == "Color"; }
        catch (Exception ex) { Log.Warn("Print", $"设置色彩模式失败: {ex.Message}", taskId); }

        ApplyPaperSize(engine, settings, param.PaperSize, taskId);

        /**打印须在STA线程执行*/
        Exception? printError = null;
        var printThread = new Thread(() =>
        {
            try { engine.Print(); }
            catch (Exception ex) { printError = ex; }
        })
        { IsBackground = true, Name = "PrintWorker" };
        printThread.SetApartmentState(ApartmentState.STA);
        printThread.Start();
        await Task.Run(() => printThread.Join());
        if (printError != null)
        {
            if (printError is InvalidPrinterException ipe)
                throw new PrintClientException(ErrorCode.PRINTER_OFFLINE, $"打印机离线: {ipe.Message}", ipe);
            if (printError is System.ComponentModel.Win32Exception w32)
                /**驱动忙映射可重试错误码*/
                throw new PrintClientException(ErrorCode.FromException(w32), $"打印驱动错误: {w32.Message}", w32);
            throw printError;
        }
        submitWatch.Stop();
        int sheets = (int)Math.Ceiling(pageIndices.Count / (double)(param.PagesPerSheet is 1 or 2 or 4 or 9 ? param.PagesPerSheet : 1));
        Log.Info("Print", $"打印任务已提交 Windows 打印队列: {pageIndices.Count} 页 / {sheets} 张, {param.Copies} 份, N-up={param.PagesPerSheet}, 提交耗时 {submitWatch.ElapsedMilliseconds}ms", taskId);
        return (pageIndices.Count, sheets);
    }

    /**判断是否为自定义纸张*/
    private bool IsCustomPaper(string paperSize)
        => _config.Config.CustomPaperSizes.Any(p => string.Equals(p.Name, paperSize, StringComparison.OrdinalIgnoreCase));

    private void ApplyPaperSize(PrintDocument engine, PrinterSettings settings, string paperSize, string taskId)
    {
        /**标准纸张按驱动支持尺寸匹配*/
        var kind = paperSize switch
        {
            "A4" => PaperKind.A4,
            "A5" => PaperKind.A5,
            "B5" => PaperKind.B5,
            "A3" => PaperKind.A3,
            _ => (PaperKind?)null
        };
        if (kind != null)
        {
            var paper = settings.PaperSizes.OfType<PaperSize>().FirstOrDefault(p => p.Kind == kind.Value);
            if (paper != null)
            {
                engine.DefaultPageSettings.PaperSize = paper;
            }
            else
            {
                Log.Warn("Print", $"打印机不支持纸张 {paperSize}，使用驱动默认纸张", taskId);
            }
            return;
        }

        /**自定义纸张毫米转百分之一英寸*/
        var custom = _config.Config.CustomPaperSizes
            .FirstOrDefault(p => string.Equals(p.Name, paperSize, StringComparison.OrdinalIgnoreCase));
        if (custom != null && custom.WidthMm > 0 && custom.HeightMm > 0)
        {
            int w = PaperSizeHelper.MmToHundredthInch(custom.WidthMm);
            int h = PaperSizeHelper.MmToHundredthInch(custom.HeightMm);
            engine.DefaultPageSettings.PaperSize = new PaperSize(custom.Name, w, h);
            Log.Info("Print", $"使用自定义纸张 {custom.Name}（{custom.WidthMm}×{custom.HeightMm}mm = {w}×{h} 百分之一英寸）", taskId);
            return;
        }

        Log.Warn("Print", $"未知纸张 {paperSize}（未在自定义纸张配置中找到），使用驱动默认纸张", taskId);
    }


    /**轮询完成状态，超时上报未知*/
    internal static string? CompletionState(PrintJobStatus status)
    {
        if ((status & (PrintJobStatus.Deleted | PrintJobStatus.Deleting)) != 0) return "unknown";
        const PrintJobStatus transient = PrintJobStatus.Error | PrintJobStatus.PaperOut | PrintJobStatus.Offline |
            PrintJobStatus.UserIntervention | PrintJobStatus.Blocked | PrintJobStatus.Paused;
        if ((status & transient) != 0) return null;
        return (status & (PrintJobStatus.Printed | PrintJobStatus.Completed)) != 0 ? "completed" : null;
    }

    private async Task PollPrintCompletionAsync(string devicePath, string document, PrintTaskReportData result, object? owner)
    {
        int minutes = RuntimeCompat.Clamp(_config.Config.PrintCompletionTimeoutMinutes, 1, 120);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int absent = 0;
        string? final = null;
        while (watch.Elapsed < TimeSpan.FromMinutes(minutes) && !App.RealExit)
        {
            try
            {
                using var session = PrinterService.OpenQueue(devicePath);
                if (session != null)
                {
                    session.Queue.Refresh();
                    using var jobs = session.Queue.GetPrintJobInfoCollection();
                    var job = jobs.Cast<PrintSystemJobInfo>().FirstOrDefault(j =>
                        (j.JobName == document || j.Name == document) && _printer.MatchDocument(devicePath, j) == result.TaskId);
                    if (job == null)
                    {
                        if (++absent >= 3) break;
                    }
                    else
                    {
                        absent = 0;
                        final = CompletionState(job.JobStatus);
                        if (final != null) break;
                    }
                }
                else absent = 0;
            }
            catch (Exception ex)
            {
                absent = 0;
                Log.Warn("Print", $"完成确认轮询异常: {ex.Message}", result.TaskId);
            }
            await Task.Delay(2000);
        }
        result.FinalStatus = final ?? "unknown";
        if (result.FinalStatus == "unknown") result.ErrorMsg = "作业已提交，但离队、删除或超时，未确认完成";
        Log.Info("Print", $"打印完成确认: {result.TaskId} -> {result.FinalStatus}", result.TaskId);
        await _report.ConfirmAsync(result, owner);
    }

    public Task<PrintTaskReportData> PrintTestPageAsync(string? devicePath = null)
        => Task.Run(() => PrintTestPageCoreAsync(devicePath));

    private Task<PrintTaskReportData> PrintTestPageCoreAsync(string? devicePath)
    {
        var bound = _printer.BoundPrinter;
        var target = string.IsNullOrWhiteSpace(devicePath) ? bound : _printer.FindPrinter(devicePath!);
        if (target == null)
            throw new InvalidOperationException("请先在打印机池中选择一台可用的打印机。");
        var taskId = $"test-{Guid.NewGuid():N}";
        /**测试页附服务器与状态信息排障*/
        var cfg = _config.Config.CloudServerConfig;
        string serverInfo = string.IsNullOrWhiteSpace(cfg.ServerAddr)
            ? "(not configured)"
            : $"{cfg.HttpBaseUrl} / {cfg.ConnectMode}" + (cfg.ProxyConfig.Enabled ? $" / proxy {cfg.ProxyConfig.Address}:{cfg.ProxyConfig.Port}" : "");
        string printerStatus = target == null
            ? ""
            : (string.IsNullOrEmpty(target.PrinterIp) ? "" : $"IP {target.PrinterIp}, ")
              + (_printer.IsPrinterOnline(target.DevicePath) ? "ONLINE" : "OFFLINE");
        var p = _config.Config.LocalPrintParam;
        string printParamInfo =
            $"paper={p.PaperSize}, orientation={p.Orientation}, copies={p.Copies}, nup={p.PagesPerSheet}\n" +
            $"color={p.ColorMode}, duplex={p.Duplex}, scale={p.ScaleMode}" +
            (p.ScaleMode == "Custom" ? $" {p.CustomScalePercent}%" : "") +
            $", pageRange={(string.IsNullOrWhiteSpace(p.PageRange) ? "all" : p.PageRange)}";
        var pdfBytes = Utils.TestPagePdf.Generate(
            _config.Config.ClientId, DateTime.UtcNow,
            target?.PrinterName ?? "", target?.DevicePath ?? "", target?.PrinterIp ?? "",
            serverInfo, printerStatus, printParamInfo);
        string pdfPath = TempFileManager.CreateTempPdfPath(taskId);
        File.WriteAllBytes(pdfPath, pdfBytes);

        var task = new CloudPrintTask
        {
            TaskId = taskId,
            FileDownloadUrl = "",
            FileName = "TestPage.pdf",
            FileHash = "",
            Priority = "high",
            TargetDevicePath = target?.DevicePath ?? "",
            PrintParam = null, /**强制使用本地打印参数*/
            LocalFileOverride = pdfPath
        };
        Log.Info("Print", $"生成打印测试页任务 {taskId}", taskId);
        return ProcessTaskAsync(task);
    }
}

/**解析页码范围为零起始页索引*/
public static class PageRangeParser
{
    public static List<int> Parse(string? range, int pageCount)
    {
        var result = new List<int>();
        if (string.IsNullOrWhiteSpace(range)) result.AddRange(Enumerable.Range(0, pageCount));
        else
        {
            foreach (var part in range!.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToArray())
            {
                int dash = part.IndexOf('-');
                if (dash > 0 && int.TryParse(part.Substring(0, dash), out int from) && int.TryParse(part.Substring(dash + 1), out int to))
                {
                    if (from > to) (from, to) = (to, from);
                    /**先限页数，防递增溢出卡死*/
                    int end = Math.Min(to, pageCount);
                    for (int index = Math.Max(from, 1) - 1; index < end; index++)
                        result.Add(index);
                }
                else if (int.TryParse(part, out int single) && single >= 1 && single <= pageCount)
                {
                    result.Add(single - 1);
                }
            }
            result = result.Distinct().OrderBy(p => p).ToList();
        }
        return result;
    }
}

/**PDF打印引擎，支持多页合一灰度*/
internal sealed class PdfPrintEngine : PrintDocument
{
    private const float RenderDpi = 300f;

    /**单页渲染像素上限，防OOM*/
    private const long MaxRenderPixels = 100_000_000;

    /**灰度矩阵按人眼亮度加权*/
    private static readonly ColorMatrix GrayscaleMatrix = new(new[]
    {
        new float[] { 0.299f, 0.299f, 0.299f, 0, 0 },
        new float[] { 0.587f, 0.587f, 0.587f, 0, 0 },
        new float[] { 0.114f, 0.114f, 0.114f, 0, 0 },
        new float[] { 0, 0, 0, 1, 0 },
        new float[] { 0, 0, 0, 0, 1 }
    });

    private readonly PdfDocument _pdf;
    private readonly List<int> _pageIndices;
    private readonly int _pagesPerSheet;
    private readonly string _scaleMode;
    private readonly int _customScalePercent;
    private readonly bool _monochrome;
    private readonly Dictionary<int, SizeF> _pageSizeCache = new();
    private int _sheetIndex;
    private int _renderedPages;

    public PdfPrintEngine(PdfDocument pdf, List<int> pageIndices, PrintEffectiveParam param)
    {
        _pdf = pdf;
        _pageIndices = pageIndices;
        _pagesPerSheet = param.PagesPerSheet is 1 or 2 or 4 or 9 ? param.PagesPerSheet : 1;
        _scaleMode = param.ScaleMode;
        _customScalePercent = RuntimeCompat.Clamp(param.CustomScalePercent, 10, 200);
        /**灰度在渲染层转换，不依赖驱动*/
        _monochrome = !string.Equals(param.ColorMode, "Color", StringComparison.OrdinalIgnoreCase);
    }

    protected override void OnBeginPrint(PrintEventArgs e)
    {
        base.OnBeginPrint(e);
        _sheetIndex = 0;
        _renderedPages = 0;
    }

    protected override void OnPrintPage(PrintPageEventArgs e)
    {
        base.OnPrintPage(e);
        var g = e.Graphics ?? throw new InvalidOperationException("打印 Graphics 上下文为空");
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = SmoothingMode.HighQuality;

        int cols = _pagesPerSheet switch { 2 => 2, 4 => 2, 9 => 3, _ => 1 };
        int rows = _pagesPerSheet switch { 2 => 1, 4 => 2, 9 => 3, _ => 1 };

        var area = RectangleF.Intersect(e.MarginBounds, e.PageBounds);
        if (area.Width <= 0 || area.Height <= 0) area = e.PageBounds;

        float cellW = area.Width / cols;
        float cellH = area.Height / rows;
        int start = _sheetIndex * _pagesPerSheet;

        for (int i = 0; i < _pagesPerSheet && start + i < _pageIndices.Count; i++)
        {
            int pageIdx = _pageIndices[start + i];
            int col = i % cols;
            int row = i / cols;
            var cell = new RectangleF(area.X + col * cellW, area.Y + row * cellH, cellW, cellH);
            DrawPage(g, pageIdx, cell);
        }

        _sheetIndex++;
        e.HasMorePages = start + _pagesPerSheet < _pageIndices.Count;
    }

    private void DrawPage(Graphics g, int pageIdx, RectangleF cell)
    {
        var pageSize = GetPageSize(pageIdx);
        /**换算为百分之一英寸坐标*/
        float pageW = pageSize.Width * 100f / 72f;
        float pageH = pageSize.Height * 100f / 72f;

        float scale;
        if (_scaleMode == "ActualSize") scale = 1f;
        else if (_scaleMode == "Custom") scale = _customScalePercent / 100f;
        else scale = Math.Min(cell.Width / pageW, cell.Height / pageH); /**默认按适应纸张缩放*/

        float drawW = pageW * scale;
        float drawH = pageH * scale;
        if (_scaleMode == "Custom")
        {
            /**自定义比例超界时裁剪*/
            float fit = Math.Min(cell.Width / pageW, cell.Height / pageH);
            float maxScale = fit * 1.0f;
            if (scale > maxScale) { drawW = cell.Width; drawH = pageH * (cell.Width / pageW); }
        }

        var dest = new RectangleF(
            cell.X + (cell.Width - drawW) / 2f,
            cell.Y + (cell.Height - drawH) / 2f,
            drawW, drawH);

        int pxW = Math.Max(1, (int)Math.Round(dest.Width * RenderDpi / 100f));
        int pxH = Math.Max(1, (int)Math.Round(dest.Height * RenderDpi / 100f));

        /**超像素上限报错防OOM*/
        if ((long)pxW * pxH > MaxRenderPixels)
            throw new PrintClientException(ErrorCode.PARAM_NOT_SUPPORT,
                $"页面渲染尺寸过大（{pxW}×{pxH}px，超过 {(MaxRenderPixels / 1_000_000)} 百万像素上限），" +
                "请检查打印机纸张设置或「打印参数」页的自定义纸张尺寸（宽/高单位为毫米）");

        var renderWatch = System.Diagnostics.Stopwatch.StartNew();
        using var image = _pdf.Render(pageIdx, pxW, pxH, RenderDpi, RenderDpi, PdfRenderFlags.ForPrinting);
        renderWatch.Stop();
        _renderedPages++;
        Log.Debug("Print", $"渲染第 {pageIdx + 1} 页: {pxW}×{pxH}px @{RenderDpi}dpi 耗时 {renderWatch.ElapsedMilliseconds}ms"
                           + (_monochrome ? "（黑白灰度）" : "（彩色）"));

        if (_monochrome)
        {
            /**显式灰度转换，不依赖驱动设置*/
            using var attributes = new ImageAttributes();
            attributes.SetColorMatrix(GrayscaleMatrix);
            g.DrawImage(image,
                Rectangle.Round(dest),
                0, 0, image.Width, image.Height,
                GraphicsUnit.Pixel, attributes);
        }
        else
        {
            g.DrawImage(image, dest);
        }
    }

    /**获取页面尺寸，反射兼容版本差异*/
    private SizeF GetPageSize(int page)
    {
        if (_pageSizeCache.TryGetValue(page, out var cached)) return cached;
        var size = new SizeF(595f, 842f); /**A4尺寸兜底*/
        try
        {
            var method = typeof(PdfDocument).GetMethod("PageSize", new[] { typeof(int) });
            if (method?.Invoke(_pdf, new object[] { page }) is SizeF sf && sf.Width > 0 && sf.Height > 0)
                size = sf;
        }
        catch { }
        _pageSizeCache[page] = size;
        return size;
    }
}

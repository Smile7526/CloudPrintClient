using CloudPrintClient.Models;

namespace CloudPrintClient.Services;

/**打印机健康状态分类*/
public enum PrinterHealthKind
{
    /**无法判定，路由时视同可用*/
    Unknown,
    /**在线空闲且无故障*/
    Available,
    /**正在处理打印作业*/
    Busy,
    /**离线缺纸卡纸等故障*/
    Faulted,
    /**队列不可达或状态读取失败*/
    Unreachable
}

/**单台打印机健康状态*/
public sealed class PrinterHealthInfo
{
    public string DevicePath { get; init; } = "";
    public PrinterHealthKind Kind { get; init; } = PrinterHealthKind.Unknown;
    /**中文状态说明*/
    public string Detail { get; init; } = "";

    /**是否属故障切换的不可用*/
    public bool IsDown => Kind is PrinterHealthKind.Faulted or PrinterHealthKind.Unreachable;

    /**故障切换原因代码后缀*/
    public string KindCode => Kind switch
    {
        PrinterHealthKind.Busy => "busy",
        PrinterHealthKind.Faulted => "fault",
        PrinterHealthKind.Unreachable => "unreachable",
        _ => "offline"
    };
}

/**路由决策结果*/
public sealed class RouteDecision
{
    /**实际出纸设备路径，空即无可用*/
    public string DevicePath { get; init; } = "";
    /**池内配置，池外目标为null*/
    public PrinterBindConfig? Printer { get; init; }
    /**路由依据代码*/
    public string RouteReason { get; init; } = "";
    /**排除与切换原因说明*/
    public string RouteDetail { get; init; } = "";
    /**云端指定未生效已改投*/
    public bool TargetFallback { get; init; }
}

/**多打印机路由决策，纯逻辑无IO*/
public static class PrinterRouter
{
    public const string ReasonNone = "none";
    public const string ReasonTarget = "target";
    public const string ReasonDefault = "default";
    public const string ReasonRule = "rule";
    public const string ReasonFailoverPrefix = "failover_";
    public const string ReasonDegraded = "degraded";

    private const int ExplicitTargetBonus = 1000;
    private const int DefaultBonus = 40;

    private sealed class Candidate
    {
        public PrinterBindConfig Printer = null!;
        public int Index;
        public bool Feasible;
        public string ExcludeReason = "";
        public int Score;
        public bool IsExplicitTarget;
    }

    /**能力与健康状态由委托注入*/
    public static RouteDecision Resolve(
        CloudPrintTask task,
        PrintEffectiveParam param,
        IReadOnlyList<PrinterBindConfig> printers,
        PrinterRoutingConfig settings,
        Func<string, PrinterCapability?>? capabilities,
        Func<string, PrinterHealthInfo> health,
        Func<string, bool> queueExists,
        IReadOnlyCollection<string> customPaperNames)
    {
        var notes = new List<string>();
        string target = task.TargetDevicePath?.Trim() ?? "";
        bool hasTarget = target.Length > 0;

        /**池为空交由调用方报未绑定*/
        if (printers.Count == 0)
            return new RouteDecision { DevicePath = "", RouteReason = ReasonNone, RouteDetail = "打印机池为空" };

        bool colorTask = string.Equals(param.ColorMode, "Color", StringComparison.OrdinalIgnoreCase);
        bool duplexTask = !string.Equals(param.Duplex, "None", StringComparison.OrdinalIgnoreCase)
                          && !string.IsNullOrEmpty(param.Duplex);
        string taskType = task.TaskType?.Trim() ?? "";

        var candidates = new List<Candidate>();
        for (int i = 0; i < printers.Count; i++)
        {
            var p = printers[i];
            if (string.IsNullOrWhiteSpace(p.DevicePath)) continue;
            if (candidates.Any(c => SamePath(c.Printer.DevicePath, p.DevicePath))) continue;

            bool explicitTarget = hasTarget && SamePath(p.DevicePath, target);
            PrinterCapability? cap = null;
            try { cap = capabilities?.Invoke(p.DevicePath); } catch { cap = null; }

            var c = new Candidate { Printer = p, Index = i, IsExplicitTarget = explicitTarget };
            if (explicitTarget)
            {
                /**指定设备不做属性排除*/
                c.Feasible = true;
                c.Score = ExplicitTargetBonus;
            }
            else
            {
                Evaluate(c, param.PaperSize ?? "", colorTask, duplexTask, taskType, settings.AutoRoute, cap, customPaperNames);
            }
            candidates.Add(c);
        }

        if (hasTarget && !candidates.Any(c => c.IsExplicitTarget))
        {
            /**池外指定机本机存在则沿用*/
            if (queueExists(target))
            {
                var h = health(target);
                bool usable = !settings.FailoverEnabled
                              || h.Kind is PrinterHealthKind.Available or PrinterHealthKind.Unknown
                              || (h.Kind == PrinterHealthKind.Busy && !settings.FailoverOnBusy);
                if (usable)
                    return new RouteDecision
                    {
                        DevicePath = target, RouteReason = ReasonTarget,
                        RouteDetail = "按云端 targetDevicePath 路由到本机打印机（不在打印机池内）"
                    };
                notes.Add($"云端指定的打印机 {target} {h.Detail}，改由打印机池内其他打印机出纸");
            }
            else
            {
                notes.Add($"本机不存在云端指定的打印机 [{target}]，改由打印机池内其他打印机出纸");
            }
        }

        var ranked = candidates.Where(c => c.Feasible)
            .OrderByDescending(c => c.Score).ThenBy(c => c.Index).ToList();
        if (ranked.Count == 0)
        {
            /**全被排除则退回默认优先*/
            notes.Add("没有完全满足任务属性的打印机，已忽略路由属性按默认打印机优先选择");
            foreach (var c in candidates)
            {
                c.Feasible = true;
                c.Score = (c.Printer.IsDefault ? DefaultBonus : 0) + c.Printer.Priority;
            }
            ranked = candidates.OrderByDescending(c => c.Score).ThenBy(c => c.Index).ToList();
        }

        var best = ranked[0];
        string baseReason = best.IsExplicitTarget ? ReasonTarget
            : (settings.AutoRoute && !best.Printer.IsDefault ? ReasonRule : ReasonDefault);

        /**单台或未启切换时跳过健康检查*/
        if (!settings.FailoverEnabled || candidates.Count == 1)
            return Finish(best, baseReason, notes, hasTarget, target);

        var bestHealth = health(best.Printer.DevicePath);
        if (bestHealth.Kind is PrinterHealthKind.Available or PrinterHealthKind.Unknown)
            return Finish(best, baseReason, notes, hasTarget, target);
        if (bestHealth.Kind == PrinterHealthKind.Busy && !settings.FailoverOnBusy)
            return Finish(best, baseReason, notes, hasTarget, target);

        /**首选不可用则顺延空闲备用*/
        foreach (var alt in ranked.Skip(1))
        {
            if (health(alt.Printer.DevicePath).Kind != PrinterHealthKind.Available) continue;
            notes.Add($"首选打印机 {best.Printer.PrinterName} {bestHealth.Detail}，已切换到备用打印机 {alt.Printer.PrinterName}");
            return Finish(alt, ReasonFailoverPrefix + (bestHealth.Kind == PrinterHealthKind.Busy ? "busy" : bestHealth.KindCode), notes, hasTarget, target);
        }

        /**无可用备用仍交首选报错*/
        notes.Add($"首选打印机 {best.Printer.PrinterName} {bestHealth.Detail}，且没有空闲可用的备用打印机，仍交给该打印机处理");
        return Finish(best, ReasonDegraded, notes, hasTarget, target);
    }

    /**组装结果并标记是否改投*/
    private static RouteDecision Finish(Candidate c, string reason, List<string> notes, bool hasTarget, string target)
    {
        string path = c.Printer.DevicePath;
        bool fallback = hasTarget && !SamePath(path, target);
        return new RouteDecision
        {
            DevicePath = path,
            Printer = c.Printer,
            RouteReason = reason,
            RouteDetail = notes.Count == 0 ? "" : string.Join("；", notes),
            TargetFallback = fallback
        };
    }

    /**按声明属性与硬件能力打分*/
    private static void Evaluate(
        Candidate c, string paperSize, bool colorTask, bool duplexTask, string taskType,
        bool autoRoute, PrinterCapability? cap, IReadOnlyCollection<string> customPaperNames)
    {
        var p = c.Printer;
        int score = (p.IsDefault ? DefaultBonus : 0) + RuntimeCompat.Clamp(p.Priority, 0, 99);
        c.Score = score;
        if (!autoRoute) { c.Feasible = true; return; }

        /**任一硬性条件不满足即排除*/
        bool paperDeclared = p.PaperSizes.Count > 0;
        if (paperDeclared && !ContainsIgnoreCase(p.PaperSizes, paperSize))
        { c.ExcludeReason = "纸张不匹配"; return; }

        bool typeDeclared = p.TaskTypes.Count > 0;
        if (typeDeclared && !ContainsIgnoreCase(p.TaskTypes, taskType))
        { c.ExcludeReason = "任务类型不匹配"; return; }

        string color = (p.ColorMode ?? "").Trim();
        if (color.Equals("Monochrome", StringComparison.OrdinalIgnoreCase) && colorTask)
        { c.ExcludeReason = "不支持彩色"; return; }

        string duplex = (p.Duplex ?? "").Trim();
        if (duplex.Equals("Simplex", StringComparison.OrdinalIgnoreCase) && duplexTask)
        { c.ExcludeReason = "不支持双面"; return; }

        if (cap != null && cap.ReadSucceeded)
        {
            if (colorTask && !cap.SupportsColor) { c.ExcludeReason = "硬件不支持彩色"; return; }
            if (duplexTask && !cap.SupportsDuplex) { c.ExcludeReason = "硬件不支持双面"; return; }
            bool isCustomPaper = customPaperNames.Any(n => string.Equals(n, paperSize, StringComparison.OrdinalIgnoreCase));
            if (!isCustomPaper && cap.SupportedPaperSizes.Count > 0 && !cap.SupportedPaperSizes.Contains(paperSize))
            { c.ExcludeReason = "硬件不支持该纸张"; return; }
        }

        /**专用打印机匹配分须高于默认分*/
        if (paperDeclared) score += 60;
        if (typeDeclared) score += 60;
        bool hardwareColor = cap is { ReadSucceeded: true, SupportsColor: true };
        bool hardwareDuplex = cap is { ReadSucceeded: true, SupportsDuplex: true };
        if (colorTask && (color.Equals("Color", StringComparison.OrdinalIgnoreCase) || hardwareColor)) score += 10;
        if (!colorTask && color.Equals("Monochrome", StringComparison.OrdinalIgnoreCase)) score += 8;   /**黑白任务优先黑白打印机*/
        if (duplexTask && (duplex.Equals("Duplex", StringComparison.OrdinalIgnoreCase) || hardwareDuplex)) score += 10;

        c.Score = score;
        c.Feasible = true;
    }

    private static bool ContainsIgnoreCase(IEnumerable<string> list, string value)
        => !string.IsNullOrEmpty(value) && list.Any(item => string.Equals(item?.Trim(), value, StringComparison.OrdinalIgnoreCase));

    private static bool SamePath(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}

using CloudPrintClient.Models;

namespace CloudPrintClient.Services;

/**打印结果幂等护栏，终态每任务仅报一次*/
public class ReportIdempotencyGuard
{
    private readonly int _capacity;
    private readonly Dictionary<string, LinkedListNode<Attempt>> _byId = new(StringComparer.Ordinal);
    private readonly LinkedList<Attempt> _order = new();

    private sealed class Attempt
    {
        public string Id = "";
        public bool Terminal;
        public readonly HashSet<string> States = new(StringComparer.Ordinal);
    }

    public void Forget(string id)
    {
        if (!_byId.TryGetValue(id, out var node)) return;
        _order.Remove(node);
        _byId.Remove(id);
    }

    public void Clear()
    {
        _byId.Clear();
        _order.Clear();
    }

    internal object? Current(string id) => _byId.TryGetValue(id, out var n) ? n.Value : null;

    /**累计被拦下的重复上报次数*/
    public int SuppressedCount { get; private set; }

    public ReportIdempotencyGuard(int capacity = 5000) => _capacity = Math.Max(1, capacity);

    /**当前记录的key总数*/
    public int TrackedCount => _order.Count;

    /**判断是否抑制上报，false表示已登记*/
    public bool ShouldSuppress(PrintTaskReportData report)
    {
        if (report == null || string.IsNullOrEmpty(report.TaskId)) return false;

        if (!_byId.TryGetValue(report.TaskId, out var node))
        {
            node = _order.AddLast(new Attempt { Id = report.TaskId });
            _byId.Add(report.TaskId, node);
            if (_order.Count > _capacity) Forget(_order.First!.Value.Id);
        }
        var entry = node.Value;
        if (entry.Terminal || !entry.States.Add(report.FinalStatus ?? ""))
        {
            SuppressedCount++;
            return true;
        }
        entry.Terminal = IsTerminal(report.FinalStatus);
        return false;
    }

    /**completed与failed为终态*/
    public static bool IsTerminal(string? finalStatus)
        => finalStatus is "completed" or "failed";

}

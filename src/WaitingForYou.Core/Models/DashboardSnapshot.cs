namespace WaitingForYou.Core.Models;

public sealed record DashboardSnapshot
{
    public DateTimeOffset CapturedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<AgentTaskItem> WaitingForReplyTasks { get; init; } = [];
    public IReadOnlyList<AgentTaskItem> FailedTasks { get; init; } = [];
    public IReadOnlyList<AgentTaskItem> CompletedUnviewedTasks { get; init; } = [];
    public IReadOnlyList<AgentTaskItem> WorkingTasks { get; init; } = [];
    public bool AntigravityDetected { get; init; }
    public bool CodexDetected { get; init; }
    public string? DiagnosticWarning { get; init; }

    public int WaitingForReplyCount => WaitingForReplyTasks.Count;
    public int FailedCount => FailedTasks.Count;
    public int CompletedUnviewedCount => CompletedUnviewedTasks.Count;
    public int WorkingCount => WorkingTasks.Count;
    public int TotalCount => WaitingForReplyCount + FailedCount + CompletedUnviewedCount + WorkingCount;

    public IEnumerable<AgentTaskItem> AllOrdered()
    {
        foreach (var item in WaitingForReplyTasks) yield return item;
        foreach (var item in FailedTasks) yield return item;
        foreach (var item in CompletedUnviewedTasks) yield return item;
        foreach (var item in WorkingTasks) yield return item;
    }

    public static DashboardSnapshot Empty => new();
}

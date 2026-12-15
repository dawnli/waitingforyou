namespace WaitingForYou.Core.Models;

public sealed record AgentTaskItem
{
    public required AgentKind Agent { get; init; }
    public required string TaskId { get; init; }
    public required AgentTaskStatus Status { get; init; }
    public required string Title { get; init; }
    public string WorkspaceName { get; init; } = string.Empty;
    public string WorkspacePath { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public DateTimeOffset UpdatedAtUtc { get; init; }
    public DateTimeOffset? StartedAtUtc { get; init; }
    public string Source { get; init; } = string.Empty;
    public string? WindowMatchHint { get; init; }

    public string Key => $"{Agent.ToKey()}:{TaskId}";
}

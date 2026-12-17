namespace WaitingForYou.Core.Models;

public sealed record HookEventRecord
{
    public string Agent { get; init; } = string.Empty;
    public string TaskId { get; init; } = string.Empty;
    public string EventName { get; init; } = string.Empty;
    public string? ToolName { get; init; }
    public string? ToolCallId { get; init; }
    public string? PromptPreview { get; init; }
    public string? TerminationReason { get; init; }
    public string? Error { get; init; }
    public bool? FullyIdle { get; init; }
    public int? InvocationNum { get; init; }
    public string? Title { get; init; }
    public string? LastUserInput { get; init; }
    public string? WorkspacePath { get; init; }
    public string? TranscriptPath { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;

    public string Key => $"{Agent.Trim().ToLowerInvariant()}:{TaskId}";
}

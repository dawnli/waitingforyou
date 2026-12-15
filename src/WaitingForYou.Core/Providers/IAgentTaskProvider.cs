using WaitingForYou.Core.Models;
using WaitingForYou.Core.Storage;

namespace WaitingForYou.Core.Providers;

public sealed record TaskQueryContext
{
    public required DateTimeOffset NowUtc { get; init; }
    public required TimeSpan LookbackWindow { get; init; }
    public required IReadOnlyDictionary<string, HookEventRecord> HookEvents { get; init; }
    public required ViewedStateStore ViewedState { get; init; }
    public bool IsCodexProcessRunning { get; init; }
    public bool IsAntigravityProcessRunning { get; init; }
}

public interface IAgentTaskProvider
{
    AgentKind Agent { get; }
    bool IsAvailable();
    IReadOnlyList<AgentTaskItem> CollectTasks(TaskQueryContext context);
}

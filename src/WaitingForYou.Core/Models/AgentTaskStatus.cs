namespace WaitingForYou.Core.Models;

/// <summary>
/// Strictly ordered by user attention priority:
/// 0. WaitingForReply (待回复 — popped-up choice/question/feedback card awaiting user reply)
/// 1. Failed (任务发起失败)
/// 2. CompletedUnviewed (已完成待查看)
/// 3. Working (工作中)
/// Viewed tasks are intentionally excluded and never recorded in the active board.
/// </summary>
public enum AgentTaskStatus
{
    WaitingForReply = 0,
    Failed = 1,
    CompletedUnviewed = 2,
    Working = 3
}

public static class AgentTaskStatusExtensions
{
    public static string ToChineseLabel(this AgentTaskStatus status) => status switch
    {
        AgentTaskStatus.WaitingForReply => "待回复",
        AgentTaskStatus.Failed => "任务发起失败",
        AgentTaskStatus.CompletedUnviewed => "已完成待查看",
        AgentTaskStatus.Working => "工作中",
        _ => status.ToString()
    };
}

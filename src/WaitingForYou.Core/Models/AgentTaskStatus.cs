namespace WaitingForYou.Core.Models;

/// <summary>
/// Strictly ordered by user attention priority:
/// 0. Failed (任务发起失败)
/// 1. CompletedUnviewed (已完成待查看)
/// 2. Working (工作中)
/// Viewed tasks are intentionally excluded and never recorded in the active board.
/// </summary>
public enum AgentTaskStatus
{
    Failed = 0,
    CompletedUnviewed = 1,
    Working = 2
}

public static class AgentTaskStatusExtensions
{
    public static string ToChineseLabel(this AgentTaskStatus status) => status switch
    {
        AgentTaskStatus.Failed => "任务发起失败",
        AgentTaskStatus.CompletedUnviewed => "已完成待查看",
        AgentTaskStatus.Working => "工作中",
        _ => status.ToString()
    };
}

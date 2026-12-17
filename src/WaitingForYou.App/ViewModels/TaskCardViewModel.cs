using WpfColor = System.Windows.Media.Color;
using System.Windows.Media;
using WaitingForYou.Core.Models;

namespace WaitingForYou.App.ViewModels;

public sealed class TaskCardViewModel
{
    private static readonly SolidColorBrush WaitingReplyAccentBrush = Freeze(WpfColor.FromRgb(0xE8, 0x79, 0xF9));
    private static readonly SolidColorBrush FailedAccentBrush = Freeze(WpfColor.FromRgb(0xFB, 0x71, 0x85));
    private static readonly SolidColorBrush CompletedAccentBrush = Freeze(WpfColor.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly SolidColorBrush WorkingAccentBrush = Freeze(WpfColor.FromRgb(0x38, 0xBD, 0xF8));

    private static readonly SolidColorBrush AgyBadgeBg = Freeze(WpfColor.FromArgb(0x2E, 0x81, 0x8C, 0xF8));
    private static readonly SolidColorBrush AgyBadgeFg = Freeze(WpfColor.FromRgb(0xA5, 0xB4, 0xFC));
    private static readonly SolidColorBrush CodexBadgeBg = Freeze(WpfColor.FromArgb(0x2E, 0x34, 0xD3, 0x99));
    private static readonly SolidColorBrush CodexBadgeFg = Freeze(WpfColor.FromRgb(0x6E, 0xE7, 0xB7));

    private static readonly SolidColorBrush WaitingReplyDetailFg = Freeze(WpfColor.FromRgb(0xF5, 0xD0, 0xFE));
    private static readonly SolidColorBrush FailedDetailFg = Freeze(WpfColor.FromRgb(0xFD, 0xA4, 0xAF));
    private static readonly SolidColorBrush WorkingDetailFg = Freeze(WpfColor.FromRgb(0x7D, 0xD3, 0xFC));
    private static readonly SolidColorBrush DefaultDetailFg = Freeze(WpfColor.FromRgb(0x94, 0xA3, 0xB8));

    public AgentTaskItem Model { get; }

    public string Key => Model.Key;
    public AgentKind Agent => Model.Agent;
    public AgentTaskStatus Status => Model.Status;
    public string AgentBadgeText => Model.Agent.ToDisplayName();
    public string Title => Model.Title;
    public string WorkspaceName => Model.WorkspaceName;
    public string WorkspacePath => Model.WorkspacePath;
    public string Detail => Model.Detail;
    public bool HasWorkspace => !string.IsNullOrWhiteSpace(Model.WorkspaceName);
    public bool HasDetail => !string.IsNullOrWhiteSpace(Model.Detail);
    public bool CanMarkViewed => Model.Status != AgentTaskStatus.Working;
    public string RelativeTimeText { get; }
    public string FullTimeTooltip { get; }

    public SolidColorBrush AccentBrush => Model.Status switch
    {
        AgentTaskStatus.WaitingForReply => WaitingReplyAccentBrush,
        AgentTaskStatus.Failed => FailedAccentBrush,
        AgentTaskStatus.CompletedUnviewed => CompletedAccentBrush,
        _ => WorkingAccentBrush
    };

    public SolidColorBrush AgentBadgeBackground => Model.Agent == AgentKind.Antigravity ? AgyBadgeBg : CodexBadgeBg;
    public SolidColorBrush AgentBadgeForeground => Model.Agent == AgentKind.Antigravity ? AgyBadgeFg : CodexBadgeFg;

    public SolidColorBrush DetailForeground => Model.Status switch
    {
        AgentTaskStatus.WaitingForReply => WaitingReplyDetailFg,
        AgentTaskStatus.Failed => FailedDetailFg,
        AgentTaskStatus.Working => WorkingDetailFg,
        _ => DefaultDetailFg
    };

    public TaskCardViewModel(AgentTaskItem model, DateTimeOffset nowUtc)
    {
        Model = model;
        RelativeTimeText = FormatRelativeTime(model.UpdatedAtUtc, nowUtc);
        var local = model.UpdatedAtUtc.ToLocalTime();
        FullTimeTooltip = $"{model.Agent.ToDisplayName()} · {model.Status.ToChineseLabel()}\n更新时间: {local:yyyy-MM-dd HH:mm:ss}\n数据源: {model.Source}"
            + (string.IsNullOrWhiteSpace(model.WorkspacePath) ? string.Empty : $"\n工作区: {model.WorkspacePath}");
    }

    private static string FormatRelativeTime(DateTimeOffset eventUtc, DateTimeOffset nowUtc)
    {
        var diff = nowUtc - eventUtc;
        if (diff.TotalSeconds < 45)
        {
            return "刚刚";
        }

        if (diff.TotalMinutes < 60)
        {
            return $"{Math.Max(1, (int)diff.TotalMinutes)}分钟前";
        }

        if (diff.TotalHours < 24)
        {
            return $"{(int)diff.TotalHours}小时前";
        }

        var local = eventUtc.ToLocalTime();
        if (diff.TotalDays < 2)
        {
            return $"昨天 {local:HH:mm}";
        }

        return $"{local:MM-dd HH:mm}";
    }

    private static SolidColorBrush Freeze(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

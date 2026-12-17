namespace WaitingForYou.Core.Models;

public sealed class AppSettings
{
    /// <summary>
    /// Default false: expanded floating board in screen corner, collapsible to capsule in one click.
    /// </summary>
    public bool IsCollapsed { get; set; } = false;

    public bool AlwaysOnTop { get; set; } = true;
    public bool AutoResizeHeight { get; set; } = true;
    public double Opacity { get; set; } = 0.96;
    public int LookbackHours { get; set; } = 24;
    public int PollIntervalMs { get; set; } = 1500;
    public string AgentFilter { get; set; } = "all";
    public bool MarkViewedOnFocus { get; set; } = false;
    public bool AutoLocateAntigravityConversation { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;

    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? CapsuleLeft { get; set; }
    public double? CapsuleTop { get; set; }
}

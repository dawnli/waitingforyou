namespace WaitingForYou.Core.Models;

public enum AgentKind
{
    Antigravity = 0,
    Codex = 1
}

public static class AgentKindExtensions
{
    public static string ToKey(this AgentKind kind) => kind switch
    {
        AgentKind.Antigravity => "antigravity",
        AgentKind.Codex => "codex",
        _ => kind.ToString().ToLowerInvariant()
    };

    public static string ToDisplayName(this AgentKind kind) => kind switch
    {
        AgentKind.Antigravity => "Antigravity",
        AgentKind.Codex => "Codex",
        _ => kind.ToString()
    };

    public static bool TryParseKey(string? value, out AgentKind kind)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "antigravity":
            case "agy":
                kind = AgentKind.Antigravity;
                return true;
            case "codex":
                kind = AgentKind.Codex;
                return true;
            default:
                kind = default;
                return false;
        }
    }
}

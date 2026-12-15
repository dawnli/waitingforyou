namespace WaitingForYou.Core.Storage;

public sealed class AppPaths
{
    public string AppDataDir { get; }
    public string AntigravityDataDir { get; }
    public string AntigravityConfigDir { get; }
    public string CodexDataDir { get; }

    public string HookEventsFilePath => Path.Combine(AppDataDir, "hook-events.json");
    public string ViewedStateFilePath => Path.Combine(AppDataDir, "viewed-watermarks.json");
    public string SettingsFilePath => Path.Combine(AppDataDir, "settings.json");

    public string AntigravityDbPath => Path.Combine(AntigravityDataDir, "conversation_summaries.db");
    public string AntigravityAnnotationsDir => Path.Combine(AntigravityDataDir, "annotations");
    public string AntigravityBrainDir => Path.Combine(AntigravityDataDir, "brain");
    public string AntigravityHooksJsonPath => Path.Combine(AntigravityConfigDir, "hooks.json");

    public string CodexDbPath => Path.Combine(CodexDataDir, "state_5.sqlite");
    public string CodexSessionsDir => Path.Combine(CodexDataDir, "sessions");
    public string CodexHooksJsonPath => Path.Combine(CodexDataDir, "hooks.json");

    public AppPaths(
        string? appDataDir = null,
        string? antigravityDataDir = null,
        string? antigravityConfigDir = null,
        string? codexDataDir = null)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var envDataDir = Environment.GetEnvironmentVariable("WAITINGFORYOU_DATA_DIR");
        var envCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");

        AppDataDir = !string.IsNullOrWhiteSpace(appDataDir)
            ? appDataDir
            : !string.IsNullOrWhiteSpace(envDataDir)
                ? envDataDir
                : Path.Combine(localAppData, "WaitingForYou");

        AntigravityDataDir = !string.IsNullOrWhiteSpace(antigravityDataDir)
            ? antigravityDataDir
            : Path.Combine(userProfile, ".gemini", "antigravity");

        AntigravityConfigDir = !string.IsNullOrWhiteSpace(antigravityConfigDir)
            ? antigravityConfigDir
            : Path.Combine(userProfile, ".gemini", "config");

        CodexDataDir = !string.IsNullOrWhiteSpace(codexDataDir)
            ? codexDataDir
            : !string.IsNullOrWhiteSpace(envCodexHome)
                ? envCodexHome
                : Path.Combine(userProfile, ".codex");
    }

    public static AppPaths Default => new();

    public void EnsureAppDataDir()
    {
        Directory.CreateDirectory(AppDataDir);
    }
}

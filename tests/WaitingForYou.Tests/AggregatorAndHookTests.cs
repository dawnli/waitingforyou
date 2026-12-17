using WaitingForYou.Core.Models;
using WaitingForYou.Core.Providers;
using WaitingForYou.Core.Services;
using WaitingForYou.Core.Storage;
using WaitingForYou.Hook;
using Xunit;

namespace WaitingForYou.Tests;

public sealed class AggregatorAndHookTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;

    public AggregatorAndHookTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "wfy-tests-agg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _paths = new AppPaths(
            appDataDir: Path.Combine(_tempRoot, "app"),
            antigravityDataDir: Path.Combine(_tempRoot, "agy"),
            antigravityConfigDir: Path.Combine(_tempRoot, "agy-cfg"),
            codexDataDir: Path.Combine(_tempRoot, "codex"));
    }

    [Fact]
    public void Aggregator_OrdersStrictlyWaitingForReplyThenFailedThenCompletedThenWorking()
    {
        var now = DateTimeOffset.UtcNow;
        var fakeAgy = new FakeProvider(AgentKind.Antigravity,
        [
            new AgentTaskItem { Agent = AgentKind.Antigravity, TaskId = "a-work", Status = AgentTaskStatus.Working, Title = "Working AGY", UpdatedAtUtc = now },
            new AgentTaskItem { Agent = AgentKind.Antigravity, TaskId = "a-done", Status = AgentTaskStatus.CompletedUnviewed, Title = "Done AGY", UpdatedAtUtc = now.AddMinutes(-1) },
            new AgentTaskItem { Agent = AgentKind.Antigravity, TaskId = "a-wait", Status = AgentTaskStatus.WaitingForReply, Title = "Waiting AGY", UpdatedAtUtc = now.AddMinutes(-3) }
        ]);
        var fakeCodex = new FakeProvider(AgentKind.Codex,
        [
            new AgentTaskItem { Agent = AgentKind.Codex, TaskId = "c-fail", Status = AgentTaskStatus.Failed, Title = "Failed Codex", UpdatedAtUtc = now.AddMinutes(-2) }
        ]);

        using var svc = new TaskAggregatorService(_paths, new AppSettings(), providers: [fakeAgy, fakeCodex]);
        var snap = svc.CollectSnapshot(now);

        Assert.Equal(1, snap.WaitingForReplyCount);
        Assert.Equal(1, snap.FailedCount);
        Assert.Equal(1, snap.CompletedUnviewedCount);
        Assert.Equal(1, snap.WorkingCount);

        var ordered = snap.AllOrdered().Select(t => t.Status).ToList();
        Assert.Equal(
            [AgentTaskStatus.WaitingForReply, AgentTaskStatus.Failed, AgentTaskStatus.CompletedUnviewed, AgentTaskStatus.Working],
            ordered);
    }

    [Fact]
    public void HookParser_ParsesAntigravityAndCodexPayloads()
    {
        var agyJson = """
            {
              "conversationId": "abc-123",
              "hookEventName": "Stop",
              "terminationReason": "ERROR",
              "error": "Timeout waiting for model",
              "fullyIdle": true,
              "workspacePaths": ["D:\\personalproj\\waitingforyou"],
              "lastUserInput": "Build dashboard"
            }
            """;

        var agy = Program.ParsePayload("antigravity", agyJson);
        Assert.NotNull(agy);
        Assert.Equal("antigravity:abc-123", agy!.Key);
        Assert.Equal("Stop", agy.EventName);
        Assert.Equal("ERROR", agy.TerminationReason);
        Assert.Equal("Timeout waiting for model", agy.Error);
        Assert.Equal(@"D:\personalproj\waitingforyou", agy.WorkspacePath);

        var codexJson = """
            {
              "thread_id": "th-999",
              "hook_event_name": "UserPromptSubmit",
              "cwd": "D:\\repo\\service",
              "prompt": "Fix unit tests"
            }
            """;

        var codex = Program.ParsePayload("codex", codexJson);
        Assert.NotNull(codex);
        Assert.Equal("codex:th-999", codex!.Key);
        Assert.Equal("UserPromptSubmit", codex.EventName);
        Assert.Equal("Fix unit tests", codex.LastUserInput);

        var preToolJson = """
            {
              "conversationId": "ask-456",
              "hookEventName": "PreToolUse",
              "toolCall": {
                "id": "toolu_42",
                "name": "ask_question",
                "args": {
                  "questions": [{"question": "Choose build configuration?", "options": ["Debug", "Release"]}]
                }
              }
            }
            """;

        var preTool = Program.ParsePayload("antigravity", preToolJson);
        Assert.NotNull(preTool);
        Assert.Equal("PreToolUse", preTool!.EventName);
        Assert.Equal("ask_question", preTool.ToolName);
        Assert.Equal("toolu_42", preTool.ToolCallId);
        Assert.Equal("Choose build configuration?", preTool.PromptPreview);
    }

    [Fact]
    public void HookInstaller_MergesWithoutClobberingExistingHooksAndUninstallsCleanly()
    {
        Directory.CreateDirectory(_paths.AntigravityConfigDir);
        File.WriteAllText(_paths.AntigravityHooksJsonPath, """{"custom-lint":{"enabled":true,"PostToolUse":[]}}""");

        var installer = new HookInstallerService(_paths);
        Assert.False(installer.IsAntigravityInstalled());

        installer.InstallAntigravityHook(@"C:\Tools\WaitingForYou.Hook.exe");
        Assert.True(installer.IsAntigravityInstalled());

        var afterInstall = File.ReadAllText(_paths.AntigravityHooksJsonPath);
        Assert.Contains("custom-lint", afterInstall);
        Assert.Contains("waitingforyou", afterInstall);
        Assert.Contains("PreInvocation", afterInstall);
        Assert.Contains("PreToolUse", afterInstall);
        Assert.Contains("PostToolUse", afterInstall);
        Assert.Contains("ask_question", afterInstall);
        Assert.Contains("Stop", afterInstall);

        installer.UninstallAntigravityHook();
        Assert.False(installer.IsAntigravityInstalled());
        Assert.Contains("custom-lint", File.ReadAllText(_paths.AntigravityHooksJsonPath));
    }

    [Fact]
    public void TextSanitizer_NormalizesUrisLongPathsAndCodexPastedHeaders()
    {
        Assert.Equal(@"d:\personalproj\waitingforyou", TextSanitizer.NormalizeWorkspacePath("""["file:///d%3A/personalproj/waitingforyou"]"""));
        Assert.Equal("waitingforyou", TextSanitizer.ExtractWorkspaceName(@"\\?\D:\personalproj\waitingforyou"));
        Assert.Equal("工程优化任务", TextSanitizer.CleanTitle("# Files pasted by the user:\n\n## \"# 工程优化任务\"\nbody"));
    }

    [Fact]
    public void TaskWindowTitleMatcher_DoesNotFalseMatchTruncatedOrSiblingPrefixes()
    {
        // Exact match with project suffix -> true
        Assert.True(TaskWindowTitleMatcher.IsExactWindowMatch("修复登录刷新逻辑 - DemoWorkspace ...", "修复登录刷新逻辑"));

        // Truncated window title MUST NOT skip Ctrl+K pre-check (could be sibling task with same prefix!)
        Assert.False(TaskWindowTitleMatcher.IsExactWindowMatch("Refactor API Cache Layer...", "Refactor API Cache Layer Integration"));
        Assert.False(TaskWindowTitleMatcher.IsExactWindowMatch("Refactor API Cache Layer - DemoApp", "Refactor API Cache Layer V2"));

        // Post-jump confirmation DOES accept truncated window title matching the requested task
        Assert.True(TaskWindowTitleMatcher.ConfirmsTargetWindow("Refactor API Cache Layer...", "Refactor API Cache Layer Integration"));
        Assert.False(TaskWindowTitleMatcher.ConfirmsTargetWindow("修复登录刷新逻辑 - DemoWorkspace ...", "优化数据库查询性能"));
    }

    [Fact]
    public void SettingsStore_DefaultsAutoResizeHeightToTrueForLegacyJson()
    {
        Directory.CreateDirectory(_paths.AppDataDir);
        File.WriteAllText(_paths.SettingsFilePath, """{"alwaysOnTop":true,"lookbackHours":24}""");

        var loaded = new SettingsStore(_paths).Load();
        Assert.True(loaded.AutoResizeHeight);
    }

    private sealed class FakeProvider(AgentKind agent, IReadOnlyList<AgentTaskItem> items) : IAgentTaskProvider
    {
        public AgentKind Agent { get; } = agent;
        public bool IsAvailable() => true;
        public IReadOnlyList<AgentTaskItem> CollectTasks(TaskQueryContext context) => items;
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
    }
}

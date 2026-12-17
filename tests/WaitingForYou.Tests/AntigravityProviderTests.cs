using Microsoft.Data.Sqlite;
using WaitingForYou.Core.Models;
using WaitingForYou.Core.Providers;
using WaitingForYou.Core.Storage;
using Xunit;

namespace WaitingForYou.Tests;

public sealed class AntigravityProviderTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;

    public AntigravityProviderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "wfy-tests-agy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _paths = new AppPaths(
            appDataDir: Path.Combine(_tempRoot, "app"),
            antigravityDataDir: Path.Combine(_tempRoot, "agy"),
            antigravityConfigDir: Path.Combine(_tempRoot, "agy-cfg"),
            codexDataDir: Path.Combine(_tempRoot, "codex"));
        Directory.CreateDirectory(_paths.AntigravityDataDir);
        Directory.CreateDirectory(_paths.AntigravityAnnotationsDir);
        Directory.CreateDirectory(_paths.AntigravityBrainDir);
    }

    [Fact]
    public void CollectTasks_ClassifiesWorkingCompletedFailed_AndHidesViewed()
    {
        var now = new DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);
        CreateAntigravityDb(
        [
            // 1. Running main conversation -> Working
            ("conv-running", "Fix auth bug", "", now.AddMinutes(-2), "[\"file:///d%3A/repo/alpha\"]", "CASCADE_RUN_STATUS_RUNNING", 1, 0, ""),
            // 2. Idle parent with active subagent (not_fully_idle=1) -> Working
            ("conv-sub-busy", "Run parallel audit", "", now.AddMinutes(-3), "[\"file:///d%3A/repo/beta\"]", "CASCADE_RUN_STATUS_IDLE", 1, 0, ""),
            // 3. Subagent row -> MUST be ignored
            ("conv-child", "", "", now.AddMinutes(-1), "[\"file:///d%3A/repo/beta\"]", "CASCADE_RUN_STATUS_RUNNING", 0, 0, "conv-sub-busy"),
            // 4. Completed and unviewed (view < mod) -> CompletedUnviewed
            ("conv-unviewed", "Generate release notes", "Done!", now.AddMinutes(-10), "[\"file:///d%3A/repo/gamma\"]", "CASCADE_RUN_STATUS_IDLE", 0, 0, ""),
            // 5. Completed and viewed (view >= mod) -> MUST be hidden
            ("conv-viewed", "Old viewed task", "Done!", now.AddMinutes(-15), "[\"file:///d%3A/repo/gamma\"]", "CASCADE_RUN_STATUS_IDLE", 0, 0, ""),
            // 6. Failed via Stop hook (unviewed) -> Failed
            ("conv-hook-fail", "Deploy staging", "", now.AddMinutes(-5), "[\"file:///d%3A/repo/delta\"]", "CASCADE_RUN_STATUS_IDLE", 0, 0, ""),
            // 7. Failed via transcript tail error (no hook) -> Failed
            ("conv-tx-fail", "Migrate DB schema", "", now.AddMinutes(-8), "[\"file:///d%3A/repo/epsilon\"]", "CASCADE_RUN_STATUS_IDLE", 0, 0, ""),
            // 8. Intermediate tool error then recovered by PLANNER_RESPONSE DONE -> CompletedUnviewed (not Failed)
            ("conv-recovered", "Refactor parser", "All green", now.AddMinutes(-6), "[\"file:///d%3A/repo/zeta\"]", "CASCADE_RUN_STATUS_IDLE", 0, 0, "")
        ]);

        // View timestamps in annotations/*.pbtxt
        WriteAnnotation("conv-unviewed", now.AddMinutes(-20)); // viewed before completion -> unviewed
        WriteAnnotation("conv-viewed", now.AddMinutes(-12));   // viewed after completion -> HIDDEN
        WriteAnnotation("conv-hook-fail", now.AddMinutes(-30));
        WriteAnnotation("conv-tx-fail", now.AddMinutes(-30));
        WriteAnnotation("conv-recovered", now.AddMinutes(-30));

        // Transcripts
        WriteTranscript("conv-tx-fail",
            """{"type":"USER_INPUT","status":"DONE"}""",
            """{"type":"GENERIC","status":"ERROR","error":"Upstream 503 service unavailable"}""");

        WriteTranscript("conv-recovered",
            """{"type":"USER_INPUT","status":"DONE"}""",
            """{"type":"GENERIC","status":"ERROR","error":"Partial edit failed"}""",
            """{"type":"PLANNER_RESPONSE","status":"DONE"}""");

        var hooks = new Dictionary<string, HookEventRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["antigravity:conv-hook-fail"] = new HookEventRecord
            {
                Agent = "antigravity",
                TaskId = "conv-hook-fail",
                EventName = "Stop",
                TerminationReason = "ERROR",
                Error = "Rate limit exceeded",
                TimestampUtc = now.AddMinutes(-5)
            },
            // Subagent Stop hook MUST NOT leak into CompletedUnviewed!
            ["antigravity:conv-child"] = new HookEventRecord
            {
                Agent = "antigravity",
                TaskId = "conv-child",
                EventName = "Stop",
                TerminationReason = "NO_TOOL_CALL",
                FullyIdle = true,
                WorkspacePath = @"d:\repo\beta",
                TimestampUtc = now.AddMinutes(-1)
            },
            // Brand-new subagent hook with no user input/title/annotation before DB insert MUST NOT leak!
            ["antigravity:conv-unflushed-sub"] = new HookEventRecord
            {
                Agent = "antigravity",
                TaskId = "conv-unflushed-sub",
                EventName = "Stop",
                TerminationReason = "NO_TOOL_CALL",
                FullyIdle = true,
                WorkspacePath = @"d:\repo\beta",
                TimestampUtc = now.AddSeconds(-30)
            }
        };

        var viewedStore = new ViewedStateStore(_paths);
        var provider = new AntigravityTaskProvider(_paths);
        var tasks = provider.CollectTasks(new TaskQueryContext
        {
            NowUtc = now,
            LookbackWindow = TimeSpan.FromHours(24),
            HookEvents = hooks,
            ViewedState = viewedStore,
            IsAntigravityProcessRunning = true
        });

        Assert.DoesNotContain(tasks, t => t.TaskId == "conv-child");
        Assert.DoesNotContain(tasks, t => t.TaskId == "conv-unflushed-sub");
        Assert.DoesNotContain(tasks, t => t.TaskId == "conv-viewed");

        Assert.Equal(AgentTaskStatus.Working, tasks.Single(t => t.TaskId == "conv-running").Status);
        Assert.Equal(AgentTaskStatus.Working, tasks.Single(t => t.TaskId == "conv-sub-busy").Status);
        Assert.Equal(AgentTaskStatus.CompletedUnviewed, tasks.Single(t => t.TaskId == "conv-unviewed").Status);
        Assert.Equal(AgentTaskStatus.CompletedUnviewed, tasks.Single(t => t.TaskId == "conv-recovered").Status);

        var hookFail = tasks.Single(t => t.TaskId == "conv-hook-fail");
        Assert.Equal(AgentTaskStatus.Failed, hookFail.Status);
        Assert.Contains("Rate limit", hookFail.Detail);

        var txFail = tasks.Single(t => t.TaskId == "conv-tx-fail");
        Assert.Equal(AgentTaskStatus.Failed, txFail.Status);
        Assert.Contains("503", txFail.Detail);

        // Manually mark conv-unviewed as viewed -> disappears immediately!
        viewedStore.MarkViewed("antigravity:conv-unviewed", now.AddMinutes(-10));
        var afterDismiss = provider.CollectTasks(new TaskQueryContext
        {
            NowUtc = now,
            LookbackWindow = TimeSpan.FromHours(24),
            HookEvents = hooks,
            ViewedState = viewedStore,
            IsAntigravityProcessRunning = true
        });
        Assert.DoesNotContain(afterDismiss, t => t.TaskId == "conv-unviewed");
    }

    [Fact]
    public void ParseAnnotationText_ParsesSecondsNanosAndTitle()
    {
        var parsed = AntigravityTaskProvider.ParseAnnotationText(
            """title:"My Task" last_user_view_time:{seconds:1797319357 nanos:500000000}""");

        Assert.Equal("My Task", parsed.Title);
        Assert.NotNull(parsed.LastUserViewUtc);
        Assert.Equal(1797319357, parsed.LastUserViewUtc!.Value.ToUnixTimeSeconds());
    }

    [Fact]
    public void CollectTasks_DetectsWaitingForReplyFromHookAndTranscript()
    {
        var now = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
        CreateAntigravityDb(
        [
            ("conv-hook-ask", "Hook Question Task", "", now.AddMinutes(-1), "[\"file:///d%3A/repo/a\"]", "CASCADE_RUN_STATUS_RUNNING", 1, 0, ""),
            ("conv-tx-ask", "Transcript Question Task", "", now.AddMinutes(-2), "[\"file:///d%3A/repo/b\"]", "CASCADE_RUN_STATUS_RUNNING", 1, 0, ""),
            ("conv-answered", "Already Answered Task", "", now.AddMinutes(-1), "[\"file:///d%3A/repo/c\"]", "CASCADE_RUN_STATUS_RUNNING", 1, 0, ""),
            ("conv-plan-wait", "Plan Review Task", "", now.AddMinutes(-3), "[\"file:///d%3A/repo/d\"]", "CASCADE_RUN_STATUS_IDLE", 0, 0, "")
        ]);

        WriteAnnotation("conv-plan-wait", now.AddMinutes(-10));

        // Passive ask_question currently waiting for reply (GENERIC RUNNING right after ask_question)
        WriteTranscript("conv-tx-ask",
            """{"type":"USER_INPUT","status":"DONE"}""",
            """{"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":"[{'name': 'ask_question', 'args': {'questions': '[{\"question\":\"Choose deployment target?\"}]'}}]"}""",
            """{"type":"GENERIC","status":"RUNNING","content":"Created At: 2026-12-17"}""");

        // Answered ask_question -> must return to Working, NOT WaitingForReply
        WriteTranscript("conv-answered",
            """{"type":"USER_INPUT","status":"DONE"}""",
            """{"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":"[{'name': 'ask_question', 'args': {'questions': '[{\"question\":\"Old question\"}]'}}]"}""",
            """{"type":"GENERIC","status":"DONE","content":"A1: Production"}""");

        // Idle unviewed turn ending with RequestFeedback: true -> WaitingForReply
        WriteTranscript("conv-plan-wait",
            """{"type":"USER_INPUT","status":"DONE"}""",
            """{"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":"[{'name': 'write_file', 'args': {'ArtifactMetadata': '{\"RequestFeedback\":true}'}}]"}""",
            """{"type":"GENERIC","status":"DONE"}""",
            """{"type":"PLANNER_RESPONSE","status":"DONE","content":"Please review the plan."}""");

        var hooks = new Dictionary<string, HookEventRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["antigravity:conv-hook-ask"] = new HookEventRecord
            {
                Agent = "antigravity",
                TaskId = "conv-hook-ask",
                EventName = "PreToolUse",
                ToolName = "ask_question",
                ToolCallId = "toolu_1",
                PromptPreview = "Select public or private visibility?",
                TimestampUtc = now.AddSeconds(-20)
            }
        };

        var provider = new AntigravityTaskProvider(_paths);
        var tasks = provider.CollectTasks(new TaskQueryContext
        {
            NowUtc = now,
            LookbackWindow = TimeSpan.FromHours(24),
            HookEvents = hooks,
            ViewedState = new ViewedStateStore(_paths),
            IsAntigravityProcessRunning = true
        });

        var hookAsk = tasks.Single(t => t.TaskId == "conv-hook-ask");
        Assert.Equal(AgentTaskStatus.WaitingForReply, hookAsk.Status);
        Assert.Contains("Select public or private", hookAsk.Detail);

        var txAsk = tasks.Single(t => t.TaskId == "conv-tx-ask");
        Assert.Equal(AgentTaskStatus.WaitingForReply, txAsk.Status);
        Assert.Contains("Choose deployment target", txAsk.Detail);

        var answered = tasks.Single(t => t.TaskId == "conv-answered");
        Assert.Equal(AgentTaskStatus.Working, answered.Status);

        var planWait = tasks.Single(t => t.TaskId == "conv-plan-wait");
        Assert.Equal(AgentTaskStatus.WaitingForReply, planWait.Status);
    }

    private void CreateAntigravityDb(
        IEnumerable<(string Id, string Title, string Preview, DateTimeOffset ModUtc, string Ws, string Status, int Nfi, int Killed, string Parent)> rows)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = _paths.AntigravityDbPath, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE conversation_summaries (
                    conversation_id TEXT PRIMARY KEY,
                    title TEXT NOT NULL DEFAULT '',
                    preview TEXT NOT NULL DEFAULT '',
                    last_modified_time TEXT NOT NULL,
                    workspace_uris TEXT NOT NULL DEFAULT '',
                    status TEXT NOT NULL DEFAULT '',
                    not_fully_idle INTEGER NOT NULL DEFAULT 0,
                    killed INTEGER NOT NULL DEFAULT 0,
                    parent_conversation_id TEXT NOT NULL DEFAULT '',
                    last_user_input_time TEXT NOT NULL DEFAULT ''
                );
                """;
            cmd.ExecuteNonQuery();
        }

        foreach (var r in rows)
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT INTO conversation_summaries
                (conversation_id, title, preview, last_modified_time, workspace_uris, status, not_fully_idle, killed, parent_conversation_id, last_user_input_time)
                VALUES ($id, $title, $preview, $mod, $ws, $status, $nfi, $killed, $parent, $mod);
                """;
            ins.Parameters.AddWithValue("$id", r.Id);
            ins.Parameters.AddWithValue("$title", r.Title);
            ins.Parameters.AddWithValue("$preview", r.Preview);
            ins.Parameters.AddWithValue("$mod", r.ModUtc.ToString("O"));
            ins.Parameters.AddWithValue("$ws", r.Ws);
            ins.Parameters.AddWithValue("$status", r.Status);
            ins.Parameters.AddWithValue("$nfi", r.Nfi);
            ins.Parameters.AddWithValue("$killed", r.Killed);
            ins.Parameters.AddWithValue("$parent", r.Parent);
            ins.ExecuteNonQuery();
        }
    }

    private void WriteAnnotation(string id, DateTimeOffset viewUtc)
    {
        var path = Path.Combine(_paths.AntigravityAnnotationsDir, $"{id}.pbtxt");
        File.WriteAllText(path, $"title:\"{id}\" last_user_view_time:{{seconds:{viewUtc.ToUnixTimeSeconds()} nanos:0}}");
    }

    private void WriteTranscript(string id, params string[] jsonLines)
    {
        var dir = Path.Combine(_paths.AntigravityBrainDir, id, ".system_generated", "logs");
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, "transcript.jsonl"), jsonLines);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
    }
}

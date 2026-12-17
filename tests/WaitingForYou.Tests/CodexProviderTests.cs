using Microsoft.Data.Sqlite;
using WaitingForYou.Core.Models;
using WaitingForYou.Core.Providers;
using WaitingForYou.Core.Storage;
using Xunit;

namespace WaitingForYou.Tests;

public sealed class CodexProviderTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;

    public CodexProviderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "wfy-tests-codex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _paths = new AppPaths(
            appDataDir: Path.Combine(_tempRoot, "app"),
            antigravityDataDir: Path.Combine(_tempRoot, "agy"),
            antigravityConfigDir: Path.Combine(_tempRoot, "agy-cfg"),
            codexDataDir: Path.Combine(_tempRoot, "codex"));
        Directory.CreateDirectory(_paths.CodexDataDir);
        Directory.CreateDirectory(_paths.CodexSessionsDir);
    }

    [Fact]
    public void CollectTasks_HandlesWorkingUnreadViewedFailedAndSubagents()
    {
        var now = new DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);

        var rWorking = WriteRollout("working.jsonl", now.AddMinutes(-1),
            $$$"""{"type":"event_msg","payload":{"type":"task_started","turn_id":"t-work","started_at":{{{now.AddMinutes(-1).ToUnixTimeSeconds()}}}}}""");

        var rUnread = WriteRollout("unread.jsonl", now.AddMinutes(-5),
            $$$"""{"type":"event_msg","payload":{"type":"task_started","turn_id":"t-u1","started_at":{{{now.AddMinutes(-6).ToUnixTimeSeconds()}}}}}""",
            $$$"""{"type":"event_msg","payload":{"type":"task_complete","turn_id":"t-u1","completed_at":{{{now.AddMinutes(-5).ToUnixTimeSeconds()}}},"last_agent_message":"Refactored cache layer"}}""");

        var rViewed = WriteRollout("viewed.jsonl", now.AddMinutes(-10),
            $$$"""{"type":"event_msg","payload":{"type":"task_complete","turn_id":"t-v1","completed_at":{{{now.AddMinutes(-10).ToUnixTimeSeconds()}}}}}""");

        var rFailed = WriteRollout("failed.jsonl", now.AddMinutes(-4),
            $$$"""{"type":"event_msg","payload":{"type":"task_started","turn_id":"t-f1","started_at":{{{now.AddMinutes(-5).ToUnixTimeSeconds()}}}}}""",
            """{"type":"event_msg","payload":{"type":"stream_error","turn_id":"t-f1","message":"API 429 quota exceeded"}}""");

        var rCli = WriteRollout("cli.jsonl", now.AddMinutes(-3),
            $$$"""{"type":"event_msg","payload":{"type":"task_complete","turn_id":"t-cli1","completed_at":{{{now.AddMinutes(-3).ToUnixTimeSeconds()}}}}}""");

        CreateCodexDb(
        [
            ("th-work", rWorking, now.AddMinutes(-1), "vscode", "user", @"\\?\D:\proj\app", "Investigate memory leak", 0, true, null, "prev"),
            ("th-unread", rUnread, now.AddMinutes(-5), "vscode", "user", @"\\?\D:\proj\app", "Optimize SQLite query", 0, true, "t-u1", "t-u1"),
            ("th-viewed", rViewed, now.AddMinutes(-10), "vscode", "user", @"\\?\D:\proj\app", "Already read thread", 0, true, null, "t-v1"),
            ("th-failed", rFailed, now.AddMinutes(-4), "vscode", "user", @"\\?\D:\proj\api", "Run integration suite", 0, true, "t-f1", "t-f1"),
            ("th-cli", rCli, now.AddMinutes(-3), "cli", "user", @"D:\proj\cli", "CLI quick fix", 0, false, null, null),
            ("th-sub", rWorking, now.AddMinutes(-1), """{"subagent":{"thread_spawn":{"parent_thread_id":"th-work"}}}""", "subagent", @"D:\proj\app", "", 0, false, null, null),
            ("th-arch", rUnread, now.AddMinutes(-2), "vscode", "user", @"D:\proj\app", "Archived task", 1, true, "t-u1", "t-u1")
        ]);

        var viewedStore = new ViewedStateStore(_paths);
        var provider = new CodexTaskProvider(_paths);
        var tasks = provider.CollectTasks(new TaskQueryContext
        {
            NowUtc = now,
            LookbackWindow = TimeSpan.FromHours(24),
            HookEvents = new Dictionary<string, HookEventRecord>(),
            ViewedState = viewedStore,
            IsCodexProcessRunning = true
        });

        Assert.DoesNotContain(tasks, t => t.TaskId == "th-viewed");
        Assert.DoesNotContain(tasks, t => t.TaskId == "th-sub");
        Assert.DoesNotContain(tasks, t => t.TaskId == "th-arch");

        Assert.Equal(AgentTaskStatus.Working, tasks.Single(t => t.TaskId == "th-work").Status);
        Assert.Equal(AgentTaskStatus.CompletedUnviewed, tasks.Single(t => t.TaskId == "th-unread").Status);
        Assert.Equal(AgentTaskStatus.CompletedUnviewed, tasks.Single(t => t.TaskId == "th-cli").Status);

        var failed = tasks.Single(t => t.TaskId == "th-failed");
        Assert.Equal(AgentTaskStatus.Failed, failed.Status);
        Assert.Contains("429", failed.Detail);
    }

    [Fact]
    public void CollectTasks_MarksOrphanedStartedTurnAsFailedWhenCodexNotRunning()
    {
        var now = new DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);
        var rOrphan = WriteRollout("orphan.jsonl", now.AddMinutes(-6),
            $$$"""{"type":"event_msg","payload":{"type":"task_started","turn_id":"t-o1","started_at":{{{now.AddMinutes(-6).ToUnixTimeSeconds()}}}}}""");

        CreateCodexDb(
        [
            ("th-orphan", rOrphan, now.AddMinutes(-6), "cli", "user", @"D:\proj\cli", "Crashed turn", 0, false, null, null)
        ]);

        var provider = new CodexTaskProvider(_paths);
        var tasks = provider.CollectTasks(new TaskQueryContext
        {
            NowUtc = now,
            LookbackWindow = TimeSpan.FromHours(24),
            HookEvents = new Dictionary<string, HookEventRecord>(),
            ViewedState = new ViewedStateStore(_paths),
            IsCodexProcessRunning = false
        });

        var orphan = Assert.Single(tasks);
        Assert.Equal(AgentTaskStatus.Failed, orphan.Status);
    }

    [Fact]
    public void CollectTasks_DetectsCodexPendingQuestionAndClearsAfterUserReply()
    {
        var now = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

        var rWaitingAsync = WriteRollout("wait-async.jsonl", now.AddSeconds(-30),
            $$$"""{"type":"event_msg","payload":{"type":"task_started","turn_id":"t-1","started_at":{{{now.AddMinutes(-1).ToUnixTimeSeconds()}}}}}""",
            """{"type":"response_item","payload":{"type":"function_call","name":"request_user_input_async","call_id":"call_1","arguments":"{\"questions\":[{\"title\":\"Which runtime environment should we target?\",\"options\":[\"Web\",\"Mobile\"]}]}"}}""",
            """{"type":"response_item","payload":{"type":"function_call_output","call_id":"call_1","output":"{\"accepted\":true}"}}""");

        var rRepliedAsync = WriteRollout("replied-async.jsonl", now.AddSeconds(-15),
            $$$"""{"type":"event_msg","payload":{"type":"task_started","turn_id":"t-2","started_at":{{{now.AddMinutes(-2).ToUnixTimeSeconds()}}}}}""",
            """{"type":"response_item","payload":{"type":"function_call","name":"request_user_input_async","call_id":"call_2","arguments":"{\"questions\":[{\"title\":\"Old choice\"}]}"}}""",
            """{"type":"response_item","payload":{"type":"function_call_output","call_id":"call_2","output":"{\"accepted\":true}"}}""",
            """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"<send_user_message_question_reply>\nMobile"}]}}""");

        CreateCodexDb(
        [
            ("th-wait", rWaitingAsync, now.AddSeconds(-30), "vscode", "user", @"D:\proj\app", "Choose runtime", 0, true, null, "prev"),
            ("th-replied", rRepliedAsync, now.AddSeconds(-15), "vscode", "user", @"D:\proj\app", "Replied runtime", 0, true, null, "prev")
        ]);

        var provider = new CodexTaskProvider(_paths);
        var tasks = provider.CollectTasks(new TaskQueryContext
        {
            NowUtc = now,
            LookbackWindow = TimeSpan.FromHours(24),
            HookEvents = new Dictionary<string, HookEventRecord>(),
            ViewedState = new ViewedStateStore(_paths),
            IsCodexProcessRunning = true
        });

        var waiting = tasks.Single(t => t.TaskId == "th-wait");
        Assert.Equal(AgentTaskStatus.WaitingForReply, waiting.Status);
        Assert.Contains("Which runtime environment", waiting.Detail);

        var replied = tasks.Single(t => t.TaskId == "th-replied");
        Assert.Equal(AgentTaskStatus.Working, replied.Status);
    }

    private string WriteRollout(string fileName, DateTimeOffset writeUtc, params string[] lines)
    {
        var path = Path.Combine(_paths.CodexSessionsDir, fileName);
        File.WriteAllLines(path, lines);
        File.SetLastWriteTimeUtc(path, writeUtc.UtcDateTime);
        return path;
    }

    private void CreateCodexDb(
        IEnumerable<(string Id, string Rollout, DateTimeOffset UpdatedUtc, string Source, string? ThreadSource, string Cwd, string Title, int Archived, bool HasReceipt, string? FirstUnread, string? LastPublished)> rows)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = _paths.CodexDbPath, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE threads (
                    id TEXT PRIMARY KEY,
                    rollout_path TEXT NOT NULL,
                    created_at INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL,
                    updated_at_ms INTEGER,
                    source TEXT NOT NULL,
                    thread_source TEXT,
                    cwd TEXT NOT NULL,
                    title TEXT NOT NULL,
                    first_user_message TEXT NOT NULL DEFAULT '',
                    preview TEXT NOT NULL DEFAULT '',
                    name TEXT,
                    archived INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE thread_read_receipts (
                    thread_id TEXT PRIMARY KEY NOT NULL,
                    first_unread_turn TEXT,
                    revision TEXT NOT NULL,
                    last_published_turn TEXT
                );
                """;
            cmd.ExecuteNonQuery();
        }

        foreach (var r in rows)
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT INTO threads
                (id, rollout_path, created_at, updated_at, updated_at_ms, source, thread_source, cwd, title, archived)
                VALUES ($id, $rollout, $u, $u, $ums, $src, $tsrc, $cwd, $title, $arch);
                """;
            ins.Parameters.AddWithValue("$id", r.Id);
            ins.Parameters.AddWithValue("$rollout", r.Rollout);
            ins.Parameters.AddWithValue("$u", r.UpdatedUtc.ToUnixTimeSeconds());
            ins.Parameters.AddWithValue("$ums", r.UpdatedUtc.ToUnixTimeMilliseconds());
            ins.Parameters.AddWithValue("$src", r.Source);
            ins.Parameters.AddWithValue("$tsrc", (object?)r.ThreadSource ?? DBNull.Value);
            ins.Parameters.AddWithValue("$cwd", r.Cwd);
            ins.Parameters.AddWithValue("$title", r.Title);
            ins.Parameters.AddWithValue("$arch", r.Archived);
            ins.ExecuteNonQuery();

            if (r.HasReceipt)
            {
                using var rec = conn.CreateCommand();
                rec.CommandText = """
                    INSERT INTO thread_read_receipts (thread_id, first_unread_turn, revision, last_published_turn)
                    VALUES ($id, $unread, 'rev-1', $pub);
                    """;
                rec.Parameters.AddWithValue("$id", r.Id);
                rec.Parameters.AddWithValue("$unread", (object?)r.FirstUnread ?? DBNull.Value);
                rec.Parameters.AddWithValue("$pub", (object?)r.LastPublished ?? DBNull.Value);
                rec.ExecuteNonQuery();
            }
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
    }
}

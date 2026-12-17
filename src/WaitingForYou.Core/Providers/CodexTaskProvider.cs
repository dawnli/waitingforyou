using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WaitingForYou.Core.Models;
using WaitingForYou.Core.Storage;

namespace WaitingForYou.Core.Providers;

/// <summary>
/// Collects live OpenAI Codex (Desktop App + CLI) task status by combining:
/// 1. Passive read-only SQLite reads of ~/.codex/state_5.sqlite (threads + thread_read_receipts)
/// 2. Cached tail inspection of rollout-*.jsonl session logs (task_started / task_complete / turn_aborted / error)
/// 3. Optional real-time lifecycle events from ~/.codex/hooks.json via HookEventStore
/// Never writes to or locks ~/.codex/config.toml or SQLite files.
/// </summary>
public sealed class CodexTaskProvider : IAgentTaskProvider
{
    private const int MaxDbRows = 80;
    private const int InitialTailBytes = 256 * 1024;
    private const int ExpandedTailBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan ActiveWorkingTimeout = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan OrphanedWorkingGrace = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan HookPrecedenceGrace = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReadReceiptSyncGrace = TimeSpan.FromSeconds(15);

    private static readonly HashSet<string> InteractiveQuestionTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "request_user_input_async",
        "request_user_input",
        "ask_question",
        "ask_user",
        "ask_user_question"
    };

    private readonly AppPaths _paths;
    private readonly ConcurrentDictionary<string, CachedRolloutState> _rolloutCache = new(StringComparer.OrdinalIgnoreCase);

    public CodexTaskProvider(AppPaths paths)
    {
        _paths = paths;
    }

    public AgentKind Agent => AgentKind.Codex;

    public bool IsAvailable() =>
        File.Exists(_paths.CodexDbPath) || Directory.Exists(_paths.CodexSessionsDir);

    public IReadOnlyList<AgentTaskItem> CollectTasks(TaskQueryContext context)
    {
        var results = new List<AgentTaskItem>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(_paths.CodexDbPath))
        {
            var snapshot = ReadDbSnapshot();
            foreach (var excluded in snapshot.ExcludedIds)
            {
                excludedIds.Add(excluded);
            }

            foreach (var row in snapshot.Rows)
            {
                seenIds.Add(row.ThreadId);
                var task = EvaluateDbRow(row, context);
                if (task is not null)
                {
                    results.Add(task);
                }
            }
        }

        // Also evaluate hook-only Codex sessions not yet flushed to SQLite, excluding subagents & archived threads.
        foreach (var hook in context.HookEvents.Values)
        {
            if (!AgentKindExtensions.TryParseKey(hook.Agent, out var kind) || kind != AgentKind.Codex)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(hook.TaskId) ||
                seenIds.Contains(hook.TaskId) ||
                excludedIds.Contains(hook.TaskId))
            {
                continue;
            }

            var task = EvaluateHookOnly(hook, context);
            if (task is not null)
            {
                results.Add(task);
            }
        }

        return results;
    }

    private AgentTaskItem? EvaluateDbRow(DbRow row, TaskQueryContext context)
    {
        var taskKey = $"{AgentKind.Codex.ToKey()}:{row.ThreadId}";
        context.HookEvents.TryGetValue(taskKey, out var hook);

        // Quick pre-filter: if thread is way outside lookback AND has no hook AND isn't recently touched, skip disk I/O.
        var age = context.NowUtc - row.UpdatedAtUtc;
        if (age > context.LookbackWindow && age > ActiveWorkingTimeout && hook is null)
        {
            return null;
        }

        var rollout = InspectRollout(row.RolloutPath);
        var workspacePath = TextSanitizer.NormalizeWorkspacePath(
            !string.IsNullOrWhiteSpace(row.Cwd) ? row.Cwd : hook?.WorkspacePath);
        var workspaceName = TextSanitizer.ExtractWorkspaceName(workspacePath);
        var title = TextSanitizer.CleanTitle(
            !string.IsNullOrWhiteSpace(row.Name) ? row.Name : row.Title,
            !string.IsNullOrWhiteSpace(row.FirstUserMessage) ? row.FirstUserMessage : hook?.LastUserInput ?? row.Preview,
            row.ThreadId);

        var latestRolloutTime = rollout.EventTimeUtc ?? rollout.FileLastWriteUtc ?? row.UpdatedAtUtc;
        var effectiveTimeUtc = MaxTime(row.UpdatedAtUtc, latestRolloutTime, hook?.TimestampUtc);

        // 0. Highest priority: hook PermissionRequest / interactive prompt waiting for reply.
        if (hook is not null &&
            IsWaitingReplyHook(hook) &&
            hook.TimestampUtc >= latestRolloutTime - HookPrecedenceGrace &&
            (context.NowUtc - hook.TimestampUtc) < TimeSpan.FromHours(12) &&
            !context.ViewedState.IsViewed(taskKey, hook.TimestampUtc))
        {
            return new AgentTaskItem
            {
                Agent = AgentKind.Codex,
                TaskId = row.ThreadId,
                Status = AgentTaskStatus.WaitingForReply,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = !string.IsNullOrWhiteSpace(hook.PromptPreview)
                    ? $"等待选择：{TextSanitizer.Truncate(hook.PromptPreview, 92)}"
                    : "弹出选项卡 / 权限确认，等待回复",
                UpdatedAtUtc = effectiveTimeUtc,
                StartedAtUtc = hook.TimestampUtc,
                Source = "Hook+DB",
                WindowMatchHint = title
            };
        }

        // 1. Check Working (or active WaitingForReply) state.
        var hookIsWorking =
            hook is not null &&
            IsWorkingHookEvent(hook.EventName) &&
            hook.TimestampUtc >= latestRolloutTime - TimeSpan.FromSeconds(3) &&
            (context.NowUtc - hook.TimestampUtc) < TimeSpan.FromSeconds(45);

        if (hookIsWorking)
        {
            return new AgentTaskItem
            {
                Agent = AgentKind.Codex,
                TaskId = row.ThreadId,
                Status = AgentTaskStatus.Working,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = "正在处理任务...",
                UpdatedAtUtc = effectiveTimeUtc,
                StartedAtUtc = hook?.TimestampUtc ?? effectiveTimeUtc,
                Source = "Hook+DB",
                WindowMatchHint = title
            };
        }

        if (rollout.Phase == CodexTurnPhase.Started)
        {
            var lastActivity = rollout.FileLastWriteUtc ?? rollout.EventTimeUtc ?? row.UpdatedAtUtc;
            var idleDuration = context.NowUtc - lastActivity;
            var stillActive = context.IsCodexProcessRunning
                ? idleDuration <= ActiveWorkingTimeout
                : idleDuration <= OrphanedWorkingGrace;

            if (stillActive)
            {
                if (rollout.HasPendingQuestion &&
                    !context.ViewedState.IsViewed(taskKey, rollout.PendingQuestionTimeUtc ?? lastActivity))
                {
                    return new AgentTaskItem
                    {
                        Agent = AgentKind.Codex,
                        TaskId = row.ThreadId,
                        Status = AgentTaskStatus.WaitingForReply,
                        Title = title,
                        WorkspaceName = workspaceName,
                        WorkspacePath = workspacePath,
                        Detail = !string.IsNullOrWhiteSpace(rollout.PendingQuestionText)
                            ? $"等待选择：{TextSanitizer.Truncate(rollout.PendingQuestionText, 92)}"
                            : "弹出选项卡，等待回复",
                        UpdatedAtUtc = rollout.PendingQuestionTimeUtc ?? lastActivity,
                        StartedAtUtc = rollout.EventTimeUtc ?? lastActivity,
                        Source = "DB+JSONL",
                        WindowMatchHint = title
                    };
                }

                return new AgentTaskItem
                {
                    Agent = AgentKind.Codex,
                    TaskId = row.ThreadId,
                    Status = AgentTaskStatus.Working,
                    Title = title,
                    WorkspaceName = workspaceName,
                    WorkspacePath = workspacePath,
                    Detail = "正在思考 / 执行工具...",
                    UpdatedAtUtc = lastActivity,
                    StartedAtUtc = rollout.EventTimeUtc ?? lastActivity,
                    Source = hook is not null ? "Hook+JSONL" : "DB+JSONL",
                    WindowMatchHint = title
                };
            }

            // Process exited or turn stalled mid-flight without task_complete -> classify as Failed if recent and unviewed.
            if (context.NowUtc - effectiveTimeUtc > context.LookbackWindow)
            {
                return null;
            }

            if (IsViewedInCodexOrLocal(row, rollout, taskKey, effectiveTimeUtc, context))
            {
                return null;
            }

            return new AgentTaskItem
            {
                Agent = AgentKind.Codex,
                TaskId = row.ThreadId,
                Status = AgentTaskStatus.Failed,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = context.IsCodexProcessRunning
                    ? "任务长时间无响应且未正常结束"
                    : "任务未完成即中断（Codex 进程已退出）",
                UpdatedAtUtc = effectiveTimeUtc,
                StartedAtUtc = rollout.EventTimeUtc,
                Source = "DB+JSONL",
                WindowMatchHint = title
            };
        }

        // Not Working -> apply LookbackWindow and strict Viewed Exclusion ("已查看后的任务不记录其中").
        if (context.NowUtc - effectiveTimeUtc > context.LookbackWindow)
        {
            return null;
        }

        if (IsViewedInCodexOrLocal(row, rollout, taskKey, effectiveTimeUtc, context))
        {
            return null;
        }

        // 2. Check Failed state (hook error/interrupt, rollout error, or rollout turn_aborted).
        var hookMatchesLatest = hook is not null && hook.TimestampUtc >= latestRolloutTime - HookPrecedenceGrace;
        if (hookMatchesLatest && hook is not null && IsHookFailure(hook))
        {
            return new AgentTaskItem
            {
                Agent = AgentKind.Codex,
                TaskId = row.ThreadId,
                Status = AgentTaskStatus.Failed,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = FormatHookFailure(hook),
                UpdatedAtUtc = effectiveTimeUtc,
                Source = "Hook+DB",
                WindowMatchHint = title
            };
        }

        if (rollout.Phase is CodexTurnPhase.Failed or CodexTurnPhase.Aborted)
        {
            var detail = !string.IsNullOrWhiteSpace(rollout.ErrorMessage)
                ? TextSanitizer.Truncate(rollout.ErrorMessage, 110)
                : rollout.Phase == CodexTurnPhase.Aborted
                    ? $"任务异常中断 ({(string.IsNullOrWhiteSpace(rollout.Reason) ? "aborted" : rollout.Reason)})"
                    : "任务发起或执行失败";

            return new AgentTaskItem
            {
                Agent = AgentKind.Codex,
                TaskId = row.ThreadId,
                Status = AgentTaskStatus.Failed,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = detail,
                UpdatedAtUtc = effectiveTimeUtc,
                Source = "DB+JSONL",
                WindowMatchHint = title
            };
        }

        // 3. CompletedUnviewed (or WaitingForReply if an unanswered async question card popped up in this unviewed turn).
        if (rollout.Phase == CodexTurnPhase.Completed ||
            (hookMatchesLatest && hook is not null && string.Equals(hook.EventName, "Stop", StringComparison.OrdinalIgnoreCase)) ||
            row.HasReadReceipt && !string.IsNullOrWhiteSpace(row.FirstUnreadTurn))
        {
            if (rollout.HasPendingQuestion)
            {
                return new AgentTaskItem
                {
                    Agent = AgentKind.Codex,
                    TaskId = row.ThreadId,
                    Status = AgentTaskStatus.WaitingForReply,
                    Title = title,
                    WorkspaceName = workspaceName,
                    WorkspacePath = workspacePath,
                    Detail = !string.IsNullOrWhiteSpace(rollout.PendingQuestionText)
                        ? $"等待选择：{TextSanitizer.Truncate(rollout.PendingQuestionText, 92)}"
                        : "弹出选项卡，等待回复",
                    UpdatedAtUtc = effectiveTimeUtc,
                    Source = "DB+JSONL",
                    WindowMatchHint = title
                };
            }

            return new AgentTaskItem
            {
                Agent = AgentKind.Codex,
                TaskId = row.ThreadId,
                Status = AgentTaskStatus.CompletedUnviewed,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = TextSanitizer.Truncate(
                    !string.IsNullOrWhiteSpace(rollout.LastAgentPreview) ? rollout.LastAgentPreview : row.Preview,
                    100),
                UpdatedAtUtc = effectiveTimeUtc,
                Source = hookMatchesLatest ? "Hook+DB" : "DB+JSONL",
                WindowMatchHint = title
            };
        }

        return null;
    }

    private AgentTaskItem? EvaluateHookOnly(HookEventRecord hook, TaskQueryContext context)
    {
        var workspacePath = TextSanitizer.NormalizeWorkspacePath(hook.WorkspacePath);
        var workspaceName = TextSanitizer.ExtractWorkspaceName(workspacePath);
        var title = TextSanitizer.CleanTitle(hook.Title, hook.LastUserInput, hook.TaskId);

        if (IsWaitingReplyHook(hook))
        {
            if (context.NowUtc - hook.TimestampUtc > TimeSpan.FromHours(12) ||
                context.ViewedState.IsViewed(hook.Key, hook.TimestampUtc))
            {
                return null;
            }

            return new AgentTaskItem
            {
                Agent = AgentKind.Codex,
                TaskId = hook.TaskId,
                Status = AgentTaskStatus.WaitingForReply,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = !string.IsNullOrWhiteSpace(hook.PromptPreview)
                    ? $"等待选择：{TextSanitizer.Truncate(hook.PromptPreview, 92)}"
                    : "弹出选项卡 / 权限确认，等待回复",
                UpdatedAtUtc = hook.TimestampUtc,
                StartedAtUtc = hook.TimestampUtc,
                Source = "Hook",
                WindowMatchHint = title
            };
        }

        if (IsWorkingHookEvent(hook.EventName))
        {
            if (context.NowUtc - hook.TimestampUtc > ActiveWorkingTimeout)
            {
                return null;
            }

            return new AgentTaskItem
            {
                Agent = AgentKind.Codex,
                TaskId = hook.TaskId,
                Status = AgentTaskStatus.Working,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = "正在处理任务...",
                UpdatedAtUtc = hook.TimestampUtc,
                StartedAtUtc = hook.TimestampUtc,
                Source = "Hook",
                WindowMatchHint = title
            };
        }

        if (context.NowUtc - hook.TimestampUtc > context.LookbackWindow)
        {
            return null;
        }

        if (context.ViewedState.IsViewed(hook.Key, hook.TimestampUtc))
        {
            return null;
        }

        var failed = IsHookFailure(hook);
        if (!failed && !string.Equals(hook.EventName, "Stop", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new AgentTaskItem
        {
            Agent = AgentKind.Codex,
            TaskId = hook.TaskId,
            Status = failed ? AgentTaskStatus.Failed : AgentTaskStatus.CompletedUnviewed,
            Title = title,
            WorkspaceName = workspaceName,
            WorkspacePath = workspacePath,
            Detail = failed ? FormatHookFailure(hook) : "任务已完成，等待查看",
            UpdatedAtUtc = hook.TimestampUtc,
            Source = "Hook",
            WindowMatchHint = title
        };
    }

    private static bool IsViewedInCodexOrLocal(
        DbRow row,
        RolloutState rollout,
        string taskKey,
        DateTimeOffset effectiveTimeUtc,
        TaskQueryContext context)
    {
        if (context.ViewedState.IsViewed(taskKey, effectiveTimeUtc))
        {
            return true;
        }

        if (!row.HasReadReceipt)
        {
            return false;
        }

        // In Codex Desktop, thread_read_receipts.first_unread_turn is non-null while unread,
        // and cleared to NULL the moment the user views the thread.
        if (!string.IsNullOrWhiteSpace(row.FirstUnreadTurn))
        {
            return false;
        }

        // Brief guard: if a brand new turn just completed in JSONL and hasn't been published to SQLite yet,
        // don't prematurely mark it viewed for a few seconds.
        if (!string.IsNullOrWhiteSpace(rollout.TurnId) &&
            !string.Equals(row.LastPublishedTurn, rollout.TurnId, StringComparison.OrdinalIgnoreCase) &&
            context.NowUtc - effectiveTimeUtc < ReadReceiptSyncGrace)
        {
            return false;
        }

        return true;
    }

    private DbSnapshot ReadDbSnapshot()
    {
        var rows = new List<DbRow>();
        var excludedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.CodexDbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        try
        {
            using var conn = new SqliteConnection(connectionString);
            conn.Open();

            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA query_only = ON; PRAGMA busy_timeout = 800;";
                pragma.ExecuteNonQuery();
            }

            var hasReceiptsTable = TableExists(conn, "thread_read_receipts");
            var cols = GetTableColumns(conn, "threads");
            if (cols.Count == 0)
            {
                return new DbSnapshot(rows, excludedIds);
            }

            var hasUpdatedMs = cols.Contains("updated_at_ms");
            var hasThreadSource = cols.Contains("thread_source");
            var hasPreview = cols.Contains("preview");
            var hasName = cols.Contains("name");
            var hasFirstUserMsg = cols.Contains("first_user_message");

            // Track archived & subagent IDs so hook-only fallback never resurrects them.
            using (var exclCmd = conn.CreateCommand())
            {
                exclCmd.CommandText = hasThreadSource
                    ? "SELECT id FROM threads WHERE archived != 0 OR thread_source = 'subagent' OR source LIKE '{\"subagent\"%'"
                    : "SELECT id FROM threads WHERE archived != 0 OR source LIKE '{\"subagent\"%'";
                using var exclReader = exclCmd.ExecuteReader();
                while (exclReader.Read())
                {
                    if (!exclReader.IsDBNull(0))
                    {
                        excludedIds.Add(exclReader.GetString(0));
                    }
                }
            }

            var selectSql = new StringBuilder();
            selectSql.AppendLine("SELECT");
            selectSql.AppendLine("    t.id,");
            selectSql.AppendLine("    t.rollout_path,");
            selectSql.AppendLine("    t.updated_at,");
            selectSql.AppendLine(hasUpdatedMs ? "    t.updated_at_ms," : "    NULL,");
            selectSql.AppendLine("    t.cwd,");
            selectSql.AppendLine("    t.title,");
            selectSql.AppendLine(hasFirstUserMsg ? "    t.first_user_message," : "    '',");
            selectSql.AppendLine(hasPreview ? "    t.preview," : "    '',");
            selectSql.AppendLine(hasName ? "    t.name," : "    NULL,");
            if (hasReceiptsTable)
            {
                selectSql.AppendLine("    CASE WHEN r.thread_id IS NOT NULL THEN 1 ELSE 0 END,");
                selectSql.AppendLine("    r.first_unread_turn,");
                selectSql.AppendLine("    r.last_published_turn");
                selectSql.AppendLine("FROM threads t");
                selectSql.AppendLine("LEFT JOIN thread_read_receipts r ON t.id = r.thread_id");
            }
            else
            {
                selectSql.AppendLine("    0, NULL, NULL");
                selectSql.AppendLine("FROM threads t");
            }

            selectSql.AppendLine("WHERE t.archived = 0");
            if (hasThreadSource)
            {
                selectSql.AppendLine("  AND (t.thread_source IS NULL OR t.thread_source != 'subagent')");
            }

            selectSql.AppendLine("  AND (t.source IS NULL OR t.source NOT LIKE '{\"subagent\"%')");
            selectSql.AppendLine("ORDER BY t.updated_at DESC");
            selectSql.AppendLine("LIMIT $limit");

            using var cmd = conn.CreateCommand();
            cmd.CommandText = selectSql.ToString();
            cmd.Parameters.AddWithValue("$limit", MaxDbRows);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var updatedSec = reader.IsDBNull(2) ? 0L : reader.GetInt64(2);
                DateTimeOffset updatedAtUtc;
                if (!reader.IsDBNull(3) && reader.GetInt64(3) > 0)
                {
                    updatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3));
                }
                else
                {
                    updatedAtUtc = DateTimeOffset.FromUnixTimeSeconds(updatedSec);
                }

                rows.Add(new DbRow(
                    ThreadId: id,
                    RolloutPath: reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    UpdatedAtUtc: updatedAtUtc,
                    Cwd: reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                    Title: reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                    FirstUserMessage: reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                    Preview: reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
                    Name: reader.IsDBNull(8) ? null : reader.GetString(8),
                    HasReadReceipt: !reader.IsDBNull(9) && reader.GetInt64(9) != 0,
                    FirstUnreadTurn: reader.IsDBNull(10) ? null : reader.GetString(10),
                    LastPublishedTurn: reader.IsDBNull(11) ? null : reader.GetString(11)));
            }
        }
        catch
        {
            // Keep resilient if Codex SQLite is busy or unavailable.
        }

        return new DbSnapshot(rows, excludedIds);
    }

    public RolloutState InspectRollout(string? rawRolloutPath)
    {
        if (string.IsNullOrWhiteSpace(rawRolloutPath))
        {
            return RolloutState.Unknown;
        }

        var path = TextSanitizer.NormalizeWorkspacePath(rawRolloutPath);
        if (!File.Exists(path))
        {
            return RolloutState.Unknown;
        }

        try
        {
            var info = new FileInfo(path);
            if (_rolloutCache.TryGetValue(path, out var cached) &&
                cached.LastWriteUtc == info.LastWriteTimeUtc &&
                cached.Length == info.Length)
            {
                return cached.State;
            }

            var tail = ReadTailText(path, InitialTailBytes);
            var parsed = AnalyzeRolloutTail(tail, info.LastWriteTimeUtc);
            if (parsed.Phase == CodexTurnPhase.Unknown && info.Length > InitialTailBytes)
            {
                tail = ReadTailText(path, ExpandedTailBytes);
                parsed = AnalyzeRolloutTail(tail, info.LastWriteTimeUtc);
            }

            _rolloutCache[path] = new CachedRolloutState(info.LastWriteTimeUtc, info.Length, parsed);
            return parsed;
        }
        catch
        {
            return RolloutState.Unknown;
        }
    }

    public static RolloutState AnalyzeRolloutTail(string tailText, DateTimeOffset? fileLastWriteUtc = null)
    {
        if (string.IsNullOrWhiteSpace(tailText))
        {
            return new RolloutState(CodexTurnPhase.Unknown, null, fileLastWriteUtc, fileLastWriteUtc, null, null, null);
        }

        var phase = CodexTurnPhase.Unknown;
        string? turnId = null;
        DateTimeOffset? eventTimeUtc = null;
        string? reason = null;
        string? errorMessage = null;
        string? lastAgentPreview = null;

        string? pendingSyncCallId = null;
        var hasPendingAsyncQuestion = false;
        string? pendingQuestionText = null;
        DateTimeOffset? pendingQuestionTimeUtc = null;

        foreach (var rawLine in tailText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('{'))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var topType = typeProp.GetString();
                if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var payloadType = payload.TryGetProperty("type", out var pt) && pt.ValueKind == JsonValueKind.String
                    ? pt.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(payloadType))
                {
                    continue;
                }

                var lineTimestamp = TryParseOuterTimestamp(root);

                if (string.Equals(topType, "response_item", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(payloadType, "function_call", StringComparison.OrdinalIgnoreCase))
                    {
                        var fnName = GetStringProp(payload, "name");
                        if (!string.IsNullOrWhiteSpace(fnName) && InteractiveQuestionTools.Contains(fnName))
                        {
                            var callId = GetStringProp(payload, "call_id");
                            if (string.Equals(fnName, "request_user_input_async", StringComparison.OrdinalIgnoreCase))
                            {
                                hasPendingAsyncQuestion = true;
                                pendingSyncCallId = null;
                            }
                            else
                            {
                                pendingSyncCallId = callId ?? "pending";
                            }

                            pendingQuestionText = ExtractQuestionFromArguments(GetStringProp(payload, "arguments"));
                            pendingQuestionTimeUtc = lineTimestamp ?? fileLastWriteUtc;
                        }
                    }
                    else if (string.Equals(payloadType, "function_call_output", StringComparison.OrdinalIgnoreCase))
                    {
                        var callId = GetStringProp(payload, "call_id");
                        if (!string.IsNullOrWhiteSpace(pendingSyncCallId) &&
                            string.Equals(callId, pendingSyncCallId, StringComparison.OrdinalIgnoreCase))
                        {
                            var output = GetStringProp(payload, "output") ?? string.Empty;
                            if (output.Contains("\"accepted\":true", StringComparison.OrdinalIgnoreCase) ||
                                output.Contains("\"accepted\": true", StringComparison.OrdinalIgnoreCase))
                            {
                                hasPendingAsyncQuestion = true;
                                pendingSyncCallId = null;
                            }
                            else
                            {
                                pendingSyncCallId = null;
                                hasPendingAsyncQuestion = false;
                                pendingQuestionText = null;
                                pendingQuestionTimeUtc = null;
                            }
                        }
                    }
                    else if (string.Equals(payloadType, "message", StringComparison.OrdinalIgnoreCase))
                    {
                        var role = GetStringProp(payload, "role");
                        if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                        {
                            // User replied (including <send_user_message_question_reply> or follow-up message).
                            pendingSyncCallId = null;
                            hasPendingAsyncQuestion = false;
                            pendingQuestionText = null;
                            pendingQuestionTimeUtc = null;
                        }
                    }

                    continue;
                }

                if (!string.Equals(topType, "event_msg", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                switch (payloadType.ToLowerInvariant())
                {
                    case "task_started":
                        phase = CodexTurnPhase.Started;
                        turnId = GetStringProp(payload, "turn_id") ?? GetStringProp(payload, "root_turn_id");
                        eventTimeUtc = TryParseUnixProp(payload, "started_at") ?? lineTimestamp ?? eventTimeUtc;
                        reason = null;
                        errorMessage = null;
                        pendingSyncCallId = null;
                        hasPendingAsyncQuestion = false;
                        pendingQuestionText = null;
                        pendingQuestionTimeUtc = null;
                        break;

                    case "task_complete":
                        phase = CodexTurnPhase.Completed;
                        turnId = GetStringProp(payload, "turn_id") ?? GetStringProp(payload, "root_turn_id") ?? turnId;
                        eventTimeUtc = TryParseUnixProp(payload, "completed_at") ?? lineTimestamp ?? eventTimeUtc;
                        reason = null;
                        errorMessage = null;
                        lastAgentPreview = GetStringProp(payload, "last_agent_message") ?? lastAgentPreview;
                        pendingSyncCallId = null;
                        break;

                    case "turn_aborted":
                        phase = CodexTurnPhase.Aborted;
                        turnId = GetStringProp(payload, "turn_id") ?? GetStringProp(payload, "root_turn_id") ?? turnId;
                        eventTimeUtc = TryParseUnixProp(payload, "completed_at") ?? lineTimestamp ?? eventTimeUtc;
                        reason = GetStringProp(payload, "reason");
                        errorMessage = GetStringProp(payload, "message") ?? GetStringProp(payload, "error");
                        pendingSyncCallId = null;
                        hasPendingAsyncQuestion = false;
                        pendingQuestionText = null;
                        pendingQuestionTimeUtc = null;
                        break;

                    case "error":
                    case "stream_error":
                    case "turn_failed":
                        phase = CodexTurnPhase.Failed;
                        turnId = GetStringProp(payload, "turn_id") ?? turnId;
                        eventTimeUtc = lineTimestamp ?? eventTimeUtc;
                        reason = payloadType;
                        errorMessage = GetStringProp(payload, "message")
                            ?? GetStringProp(payload, "error")
                            ?? GetStringProp(payload, "detail")
                            ?? payloadType;
                        pendingSyncCallId = null;
                        hasPendingAsyncQuestion = false;
                        break;
                }
            }
            catch
            {
                // Ignore truncated line at start of tail slice.
            }
        }

        return new RolloutState(
            Phase: phase,
            TurnId: turnId,
            EventTimeUtc: eventTimeUtc ?? fileLastWriteUtc,
            FileLastWriteUtc: fileLastWriteUtc,
            Reason: reason,
            ErrorMessage: errorMessage,
            LastAgentPreview: lastAgentPreview,
            HasPendingQuestion: !string.IsNullOrWhiteSpace(pendingSyncCallId) || hasPendingAsyncQuestion,
            PendingQuestionText: pendingQuestionText,
            PendingQuestionTimeUtc: pendingQuestionTimeUtc);
    }

    private static string? ExtractQuestionFromArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in questions.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        var text = GetStringProp(item, "title")
                            ?? GetStringProp(item, "question")
                            ?? GetStringProp(item, "header");
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            return text;
                        }
                    }
                }
            }

            return GetStringProp(root, "question") ?? GetStringProp(root, "title");
        }
        catch
        {
            return null;
        }
    }

    private static bool IsWaitingReplyHook(HookEventRecord hook) =>
        string.Equals(hook.EventName, "PermissionRequest", StringComparison.OrdinalIgnoreCase) ||
        (string.Equals(hook.EventName, "PreToolUse", StringComparison.OrdinalIgnoreCase) &&
         !string.IsNullOrWhiteSpace(hook.ToolName) &&
         InteractiveQuestionTools.Contains(hook.ToolName));

    private static bool IsWorkingHookEvent(string? eventName) =>
        string.Equals(eventName, "UserPromptSubmit", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(eventName, "PostToolUse", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(eventName, "SessionStart", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(eventName, "PreInvocation", StringComparison.OrdinalIgnoreCase);

    private static bool IsHookFailure(HookEventRecord hook) =>
        !string.IsNullOrWhiteSpace(hook.Error) ||
        string.Equals(hook.EventName, "Interrupt", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(hook.TerminationReason, "error", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(hook.TerminationReason, "failed", StringComparison.OrdinalIgnoreCase);

    private static string FormatHookFailure(HookEventRecord hook)
    {
        if (!string.IsNullOrWhiteSpace(hook.Error))
        {
            return TextSanitizer.Truncate(hook.Error, 110);
        }

        if (string.Equals(hook.EventName, "Interrupt", StringComparison.OrdinalIgnoreCase))
        {
            return "任务被中断 (Interrupt)";
        }

        return !string.IsNullOrWhiteSpace(hook.TerminationReason)
            ? $"任务执行失败 ({hook.TerminationReason})"
            : "任务发起或执行失败";
    }

    private static bool TableExists(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1";
        cmd.Parameters.AddWithValue("$name", tableName);
        return cmd.ExecuteScalar() is not null;
    }

    private static HashSet<string> GetTableColumns(SqliteConnection conn, string tableName)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(1))
            {
                cols.Add(reader.GetString(1));
            }
        }

        return cols;
    }

    private static string? GetStringProp(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static DateTimeOffset? TryParseUnixProp(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val) && val > 0)
        {
            return val > 10_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(val)
                : DateTimeOffset.FromUnixTimeSeconds(val);
        }

        return null;
    }

    private static DateTimeOffset? TryParseOuterTimestamp(JsonElement root)
    {
        if (root.TryGetProperty("timestamp", out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            if (DateTimeOffset.TryParse(prop.GetString(), out var dt))
            {
                return dt.ToUniversalTime();
            }
        }

        return null;
    }

    private static DateTimeOffset MaxTime(DateTimeOffset a, DateTimeOffset b, DateTimeOffset? c)
    {
        var max = a >= b ? a : b;
        if (c.HasValue && c.Value > max)
        {
            max = c.Value;
        }

        return max;
    }

    private static string ReadTailText(string filePath, int maxBytes)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        if (length == 0)
        {
            return string.Empty;
        }

        var start = Math.Max(0, length - maxBytes);
        stream.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        if (start > 0)
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0 && firstNewline + 1 < text.Length)
            {
                text = text[(firstNewline + 1)..];
            }
        }

        return text;
    }

    private sealed record DbSnapshot(List<DbRow> Rows, HashSet<string> ExcludedIds);

    private sealed record DbRow(
        string ThreadId,
        string RolloutPath,
        DateTimeOffset UpdatedAtUtc,
        string Cwd,
        string Title,
        string FirstUserMessage,
        string Preview,
        string? Name,
        bool HasReadReceipt,
        string? FirstUnreadTurn,
        string? LastPublishedTurn);

    public enum CodexTurnPhase
    {
        Unknown = 0,
        Started = 1,
        Completed = 2,
        Aborted = 3,
        Failed = 4
    }

    public sealed record RolloutState(
        CodexTurnPhase Phase,
        string? TurnId,
        DateTimeOffset? EventTimeUtc,
        DateTimeOffset? FileLastWriteUtc,
        string? Reason,
        string? ErrorMessage,
        string? LastAgentPreview,
        bool HasPendingQuestion = false,
        string? PendingQuestionText = null,
        DateTimeOffset? PendingQuestionTimeUtc = null)
    {
        public static readonly RolloutState Unknown = new(CodexTurnPhase.Unknown, null, null, null, null, null, null);
    }

    private sealed record CachedRolloutState(DateTime LastWriteUtc, long Length, RolloutState State);
}

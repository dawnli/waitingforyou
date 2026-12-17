using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using WaitingForYou.Core.Models;
using WaitingForYou.Core.Storage;

namespace WaitingForYou.Core.Providers;

/// <summary>
/// Collects live Antigravity task status by combining:
/// 1. Passive read-only SQLite reads of ~/.gemini/antigravity/conversation_summaries.db
/// 2. Native read receipts from ~/.gemini/antigravity/annotations/{id}.pbtxt (last_user_view_time)
/// 3. Tail inspection of ~/.gemini/antigravity/brain/{id}/.system_generated/logs/transcript.jsonl for unviewed failures
/// 4. Real-time lifecycle events from ~/.gemini/config/hooks.json (PreInvocation / Stop)
/// </summary>
public sealed partial class AntigravityTaskProvider : IAgentTaskProvider
{
    private const int MaxDbRows = 80;
    private const int TranscriptTailBytes = 256 * 1024;
    private static readonly TimeSpan HookOnlyWorkingTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan HookPrecedenceGrace = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ViewTimestampTolerance = TimeSpan.FromSeconds(1);

    private static readonly HashSet<string> FailureTerminationReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "ERROR",
        "MAX_INVOCATIONS",
        "MAX_FORCED_INVOCATIONS",
        "MAX_TOKEN_BUDGET_EXCEEDED",
        "TERMINAL_CUSTOM_HOOK"
    };

    private static readonly HashSet<string> InteractiveReplyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "ask_question",
        "request_user_input",
        "request_user_input_async",
        "ask_user",
        "ask_user_question"
    };

    private readonly AppPaths _paths;
    private readonly ConcurrentDictionary<string, CachedAnnotation> _annotationCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedTranscriptState> _transcriptCache = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"last_user_view_time\s*:\s*\{[^}]*seconds\s*:\s*(\d+)(?:[^}]*nanos\s*:\s*(\d+))?", RegexOptions.Compiled)]
    private static partial Regex ViewTimeRegex();

    [GeneratedRegex(@"title\s*:\s*""((?:\\.|[^""\\])*)""", RegexOptions.Compiled)]
    private static partial Regex AnnotationTitleRegex();

    [GeneratedRegex(@"['""]name['""]\s*:\s*['""](ask_question|request_user_input|request_user_input_async|ask_user|ask_user_question)['""]", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex InteractiveToolCallRegex();

    [GeneratedRegex(@"(?:""|\\""|')(?:question|title)(?:""|\\""|')\s*:\s*(?:""|\\""|')([^""'\\]{2,200})", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex QuestionPromptRegex();

    [GeneratedRegex(@"(?:""|\\""|')RequestFeedback(?:""|\\""|')\s*:\s*(?:true|True)", RegexOptions.Compiled)]
    private static partial Regex RequestFeedbackTrueRegex();

    public AntigravityTaskProvider(AppPaths paths)
    {
        _paths = paths;
    }

    public AgentKind Agent => AgentKind.Antigravity;

    public bool IsAvailable() =>
        File.Exists(_paths.AntigravityDbPath) || Directory.Exists(_paths.AntigravityDataDir);

    public IReadOnlyList<AgentTaskItem> CollectTasks(TaskQueryContext context)
    {
        var results = new List<AgentTaskItem>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var subagentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasDb = File.Exists(_paths.AntigravityDbPath);

        if (hasDb)
        {
            var snapshot = ReadDbSnapshot();
            foreach (var subId in snapshot.SubagentIds)
            {
                subagentIds.Add(subId);
            }

            foreach (var row in snapshot.TopLevelRows)
            {
                seenIds.Add(row.ConversationId);
                var task = EvaluateDbRow(row, context);
                if (task is not null)
                {
                    results.Add(task);
                }
            }
        }

        // Also evaluate hook-only conversations (e.g., brand-new turn before DB flush or CLI/IDE interface),
        // while strictly excluding subagent conversations whose hooks also hit ~/.gemini/config/hooks.json.
        foreach (var hook in context.HookEvents.Values)
        {
            if (!AgentKindExtensions.TryParseKey(hook.Agent, out var kind) || kind != AgentKind.Antigravity)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(hook.TaskId) ||
                seenIds.Contains(hook.TaskId) ||
                subagentIds.Contains(hook.TaskId))
            {
                continue;
            }

            var task = EvaluateHookOnly(hook, context, hasDb);
            if (task is not null)
            {
                results.Add(task);
            }
        }

        return results;
    }

    private AgentTaskItem? EvaluateDbRow(DbRow row, TaskQueryContext context)
    {
        var taskKey = $"{AgentKind.Antigravity.ToKey()}:{row.ConversationId}";
        context.HookEvents.TryGetValue(taskKey, out var hook);

        var annotation = ReadAnnotation(row.ConversationId);
        var workspacePath = TextSanitizer.NormalizeWorkspacePath(
            !string.IsNullOrWhiteSpace(row.WorkspaceUris) ? row.WorkspaceUris : hook?.WorkspacePath);
        var workspaceName = TextSanitizer.ExtractWorkspaceName(workspacePath);
        var rawTitle = !string.IsNullOrWhiteSpace(row.Title) ? row.Title.Trim() : annotation.Title?.Trim();
        var title = TextSanitizer.CleanTitle(
            rawTitle,
            !string.IsNullOrWhiteSpace(hook?.LastUserInput) ? hook.LastUserInput : row.Preview,
            row.ConversationId);
        var matchHint = !string.IsNullOrWhiteSpace(rawTitle) ? rawTitle : title;

        var dbWaiting = row.Status.Contains("WAITING", StringComparison.OrdinalIgnoreCase);
        var dbRunning =
            dbWaiting ||
            string.Equals(row.Status, "CASCADE_RUN_STATUS_RUNNING", StringComparison.OrdinalIgnoreCase) ||
            row.NotFullyIdle;

        var hookIsWaitingReply =
            hook is not null &&
            IsWaitingReplyHook(hook) &&
            (dbRunning || hook.TimestampUtc >= row.LastModifiedUtc - HookPrecedenceGrace) &&
            (context.NowUtc - hook.TimestampUtc) < TimeSpan.FromHours(12);

        var hookIsWorking =
            hook is not null &&
            IsWorkingHookEvent(hook.EventName) &&
            hook.TimestampUtc > row.LastModifiedUtc &&
            (context.NowUtc - hook.TimestampUtc) < TimeSpan.FromSeconds(45);

        if (dbRunning || hookIsWorking || hookIsWaitingReply)
        {
            var effectiveUpdated = hook is not null && hook.TimestampUtc > row.LastModifiedUtc
                ? hook.TimestampUtc
                : row.LastModifiedUtc;

            // Highest priority: check whether a choice/question card is currently popped up waiting for reply.
            var waitingFromHook = hookIsWaitingReply && hook is not null;
            var transcriptTail = !waitingFromHook && !dbWaiting
                ? InspectTranscriptTail(row.ConversationId, hook?.TranscriptPath)
                : TranscriptTailState.Empty;

            if ((dbWaiting || waitingFromHook || transcriptTail.IsWaitingForReply) &&
                !context.ViewedState.IsViewed(taskKey, effectiveUpdated))
            {
                var prompt = !string.IsNullOrWhiteSpace(hook?.PromptPreview)
                    ? hook.PromptPreview
                    : transcriptTail.WaitingPrompt;

                return new AgentTaskItem
                {
                    Agent = AgentKind.Antigravity,
                    TaskId = row.ConversationId,
                    Status = AgentTaskStatus.WaitingForReply,
                    Title = title,
                    WorkspaceName = workspaceName,
                    WorkspacePath = workspacePath,
                    Detail = !string.IsNullOrWhiteSpace(prompt)
                        ? $"等待选择：{TextSanitizer.Truncate(prompt, 92)}"
                        : "弹出选项卡，等待回复",
                    UpdatedAtUtc = effectiveUpdated,
                    StartedAtUtc = row.LastUserInputUtc ?? effectiveUpdated,
                    Source = waitingFromHook ? "Hook+DB" : "DB+Transcript",
                    WindowMatchHint = matchHint
                };
            }

            if (dbRunning || hookIsWorking)
            {
                var detail = !string.Equals(row.Status, "CASCADE_RUN_STATUS_RUNNING", StringComparison.OrdinalIgnoreCase) && row.NotFullyIdle
                    ? "子代理 / 后台任务执行中"
                    : "正在处理任务...";

                return new AgentTaskItem
                {
                    Agent = AgentKind.Antigravity,
                    TaskId = row.ConversationId,
                    Status = AgentTaskStatus.Working,
                    Title = title,
                    WorkspaceName = workspaceName,
                    WorkspacePath = workspacePath,
                    Detail = detail,
                    UpdatedAtUtc = effectiveUpdated,
                    StartedAtUtc = row.LastUserInputUtc ?? effectiveUpdated,
                    Source = hook is not null ? "Hook+DB" : "DB",
                    WindowMatchHint = matchHint
                };
            }
        }

        // Idle conversation: determine effective completion time and check strict viewed rules.
        var hookMatchesLatest = hook is not null && hook.TimestampUtc >= row.LastModifiedUtc - HookPrecedenceGrace;
        var effectiveTimeUtc = hookMatchesLatest && hook is not null && hook.TimestampUtc > row.LastModifiedUtc
            ? hook.TimestampUtc
            : row.LastModifiedUtc;

        // Lookback window filter (keeps ancient unviewed history from flooding the board).
        if (context.NowUtc - effectiveTimeUtc > context.LookbackWindow)
        {
            return null;
        }

        // Strict "已查看后的任务不记录其中" check #1: Native Antigravity annotation last_user_view_time.
        if (annotation.LastUserViewUtc.HasValue &&
            annotation.LastUserViewUtc.Value + ViewTimestampTolerance >= effectiveTimeUtc)
        {
            return null;
        }

        // Strict "已查看后的任务不记录其中" check #2: Manual dismiss watermark in WaitingForYou.
        if (context.ViewedState.IsViewed(taskKey, effectiveTimeUtc))
        {
            return null;
        }

        // Classify Failed vs CompletedUnviewed.
        if (hookMatchesLatest && hook is not null && string.Equals(hook.EventName, "Stop", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(hook.TerminationReason, "USER_CANCELED", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(hook.Error))
            {
                return null;
            }

            if (IsHookFailure(hook))
            {
                return new AgentTaskItem
                {
                    Agent = AgentKind.Antigravity,
                    TaskId = row.ConversationId,
                    Status = AgentTaskStatus.Failed,
                    Title = title,
                    WorkspaceName = workspaceName,
                    WorkspacePath = workspacePath,
                    Detail = FormatHookFailureDetail(hook),
                    UpdatedAtUtc = effectiveTimeUtc,
                    StartedAtUtc = row.LastUserInputUtc,
                    Source = "Hook+DB",
                    WindowMatchHint = matchHint
                };
            }

            return new AgentTaskItem
            {
                Agent = AgentKind.Antigravity,
                TaskId = row.ConversationId,
                Status = AgentTaskStatus.CompletedUnviewed,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = TextSanitizer.Truncate(row.Preview, 100),
                UpdatedAtUtc = effectiveTimeUtc,
                StartedAtUtc = row.LastUserInputUtc,
                Source = "Hook+DB",
                WindowMatchHint = matchHint
            };
        }

        // Passive fallback failure detection (works even without hooks installed).
        if (row.Killed)
        {
            return new AgentTaskItem
            {
                Agent = AgentKind.Antigravity,
                TaskId = row.ConversationId,
                Status = AgentTaskStatus.Failed,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = "任务被异常终止 (killed)",
                UpdatedAtUtc = effectiveTimeUtc,
                StartedAtUtc = row.LastUserInputUtc,
                Source = "DB",
                WindowMatchHint = matchHint
            };
        }

        var transcriptState = InspectTranscriptTail(row.ConversationId, hook?.TranscriptPath);
        if (transcriptState.IsFailed)
        {
            return new AgentTaskItem
            {
                Agent = AgentKind.Antigravity,
                TaskId = row.ConversationId,
                Status = AgentTaskStatus.Failed,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = !string.IsNullOrWhiteSpace(transcriptState.ErrorMessage)
                    ? TextSanitizer.Truncate(transcriptState.ErrorMessage, 110)
                    : "任务执行出错，请查看详情",
                UpdatedAtUtc = effectiveTimeUtc,
                StartedAtUtc = row.LastUserInputUtc,
                Source = "DB+Transcript",
                WindowMatchHint = matchHint
            };
        }

        if (transcriptState.HasPendingArtifactFeedback)
        {
            return new AgentTaskItem
            {
                Agent = AgentKind.Antigravity,
                TaskId = row.ConversationId,
                Status = AgentTaskStatus.WaitingForReply,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = "方案等待确认 / 点击 Proceed 回复",
                UpdatedAtUtc = effectiveTimeUtc,
                StartedAtUtc = row.LastUserInputUtc,
                Source = "DB+Transcript",
                WindowMatchHint = matchHint
            };
        }

        return new AgentTaskItem
        {
            Agent = AgentKind.Antigravity,
            TaskId = row.ConversationId,
            Status = AgentTaskStatus.CompletedUnviewed,
            Title = title,
            WorkspaceName = workspaceName,
            WorkspacePath = workspacePath,
            Detail = TextSanitizer.Truncate(row.Preview, 100),
            UpdatedAtUtc = effectiveTimeUtc,
            StartedAtUtc = row.LastUserInputUtc,
            Source = "DB",
            WindowMatchHint = matchHint
        };
    }

    private AgentTaskItem? EvaluateHookOnly(HookEventRecord hook, TaskQueryContext context, bool hasDb)
    {
        var taskKey = hook.Key;
        var annotation = ReadAnnotation(hook.TaskId);

        // Guard against brand-new subagent hooks arriving before SQLite writes parent_conversation_id:
        // subagent hooks have no user input, no title, and no user annotation file.
        if (hasDb &&
            string.IsNullOrWhiteSpace(hook.LastUserInput) &&
            string.IsNullOrWhiteSpace(hook.Title) &&
            string.IsNullOrWhiteSpace(annotation.Title) &&
            !annotation.LastUserViewUtc.HasValue)
        {
            return null;
        }

        var workspacePath = TextSanitizer.NormalizeWorkspacePath(hook.WorkspacePath);
        var workspaceName = TextSanitizer.ExtractWorkspaceName(workspacePath);
        var title = TextSanitizer.CleanTitle(hook.Title ?? annotation.Title, hook.LastUserInput, hook.TaskId);

        if (IsWaitingReplyHook(hook))
        {
            if (context.NowUtc - hook.TimestampUtc > TimeSpan.FromHours(12) ||
                context.ViewedState.IsViewed(taskKey, hook.TimestampUtc))
            {
                return null;
            }

            return new AgentTaskItem
            {
                Agent = AgentKind.Antigravity,
                TaskId = hook.TaskId,
                Status = AgentTaskStatus.WaitingForReply,
                Title = title,
                WorkspaceName = workspaceName,
                WorkspacePath = workspacePath,
                Detail = !string.IsNullOrWhiteSpace(hook.PromptPreview)
                    ? $"等待选择：{TextSanitizer.Truncate(hook.PromptPreview, 92)}"
                    : "弹出选项卡，等待回复",
                UpdatedAtUtc = hook.TimestampUtc,
                StartedAtUtc = hook.TimestampUtc,
                Source = "Hook",
                WindowMatchHint = title
            };
        }

        if (IsWorkingHookEvent(hook.EventName))
        {
            if (context.NowUtc - hook.TimestampUtc > HookOnlyWorkingTimeout)
            {
                return null;
            }

            return new AgentTaskItem
            {
                Agent = AgentKind.Antigravity,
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

        if (!string.Equals(hook.EventName, "Stop", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.Equals(hook.TerminationReason, "USER_CANCELED", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(hook.Error))
        {
            return null;
        }

        if (context.NowUtc - hook.TimestampUtc > context.LookbackWindow)
        {
            return null;
        }

        if (annotation.LastUserViewUtc.HasValue &&
            annotation.LastUserViewUtc.Value + ViewTimestampTolerance >= hook.TimestampUtc)
        {
            return null;
        }

        if (context.ViewedState.IsViewed(taskKey, hook.TimestampUtc))
        {
            return null;
        }

        var failed = IsHookFailure(hook);
        return new AgentTaskItem
        {
            Agent = AgentKind.Antigravity,
            TaskId = hook.TaskId,
            Status = failed ? AgentTaskStatus.Failed : AgentTaskStatus.CompletedUnviewed,
            Title = title,
            WorkspaceName = workspaceName,
            WorkspacePath = workspacePath,
            Detail = failed ? FormatHookFailureDetail(hook) : "任务已完成，等待查看",
            UpdatedAtUtc = hook.TimestampUtc,
            Source = "Hook",
            WindowMatchHint = title
        };
    }

    private DbSnapshot ReadDbSnapshot()
    {
        var rows = new List<DbRow>();
        var subagentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.AntigravityDbPath,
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

            // Collect all known subagent IDs from both conversation_summaries and conversation_parents
            // so subagent hooks never leak into EvaluateHookOnly as standalone unviewed cards.
            using (var subCmd = conn.CreateCommand())
            {
                subCmd.CommandText = "SELECT conversation_id FROM conversation_summaries WHERE parent_conversation_id != ''";
                using var subReader = subCmd.ExecuteReader();
                while (subReader.Read())
                {
                    if (!subReader.IsDBNull(0))
                    {
                        var subId = subReader.GetString(0);
                        if (!string.IsNullOrWhiteSpace(subId))
                        {
                            subagentIds.Add(subId);
                        }
                    }
                }
            }

            using (var hasParentsTable = conn.CreateCommand())
            {
                hasParentsTable.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'conversation_parents' LIMIT 1";
                if (hasParentsTable.ExecuteScalar() is not null)
                {
                    using var pCmd = conn.CreateCommand();
                    pCmd.CommandText = "SELECT conversation_id FROM conversation_parents";
                    using var pReader = pCmd.ExecuteReader();
                    while (pReader.Read())
                    {
                        if (!pReader.IsDBNull(0))
                        {
                            var subId = pReader.GetString(0);
                            if (!string.IsNullOrWhiteSpace(subId))
                            {
                                subagentIds.Add(subId);
                            }
                        }
                    }
                }
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                    conversation_id,
                    title,
                    preview,
                    last_modified_time,
                    workspace_uris,
                    status,
                    not_fully_idle,
                    killed,
                    last_user_input_time
                FROM conversation_summaries
                WHERE parent_conversation_id = ''
                ORDER BY last_modified_time DESC
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$limit", MaxDbRows);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                if (string.IsNullOrWhiteSpace(id) || subagentIds.Contains(id))
                {
                    continue;
                }

                var modStr = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
                if (!TryParseIsoTimestamp(modStr, out var modUtc))
                {
                    continue;
                }

                DateTimeOffset? lastInputUtc = null;
                if (!reader.IsDBNull(8) && TryParseIsoTimestamp(reader.GetString(8), out var parsedInput))
                {
                    lastInputUtc = parsedInput;
                }

                rows.Add(new DbRow(
                    ConversationId: id,
                    Title: reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    Preview: reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                    LastModifiedUtc: modUtc,
                    WorkspaceUris: reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                    Status: reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                    NotFullyIdle: !reader.IsDBNull(6) && reader.GetInt64(6) != 0,
                    Killed: !reader.IsDBNull(7) && reader.GetInt64(7) != 0,
                    LastUserInputUtc: lastInputUtc));
            }
        }
        catch
        {
            // Keep resilient if DB is mid-checkpoint or unavailable.
        }

        return new DbSnapshot(rows, subagentIds);
    }

    public AnnotationInfo ReadAnnotation(string conversationId)
    {
        var path = Path.Combine(_paths.AntigravityAnnotationsDir, $"{conversationId}.pbtxt");
        if (!File.Exists(path))
        {
            return AnnotationInfo.Empty;
        }

        try
        {
            var info = new FileInfo(path);
            if (_annotationCache.TryGetValue(path, out var cached) &&
                cached.LastWriteUtc == info.LastWriteTimeUtc &&
                cached.Length == info.Length)
            {
                return cached.Value;
            }

            string content;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                content = reader.ReadToEnd();
            }

            var parsed = ParseAnnotationText(content);
            _annotationCache[path] = new CachedAnnotation(info.LastWriteTimeUtc, info.Length, parsed);
            return parsed;
        }
        catch
        {
            return AnnotationInfo.Empty;
        }
    }

    public static AnnotationInfo ParseAnnotationText(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return AnnotationInfo.Empty;
        }

        DateTimeOffset? lastViewUtc = null;
        var viewMatch = ViewTimeRegex().Match(content);
        if (viewMatch.Success && long.TryParse(viewMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            long nanos = 0;
            if (viewMatch.Groups[2].Success)
            {
                long.TryParse(viewMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out nanos);
            }

            lastViewUtc = DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(nanos / 100);
        }

        string? title = null;
        var titleMatch = AnnotationTitleRegex().Match(content);
        if (titleMatch.Success)
        {
            title = Regex.Unescape(titleMatch.Groups[1].Value);
        }

        return new AnnotationInfo(title, lastViewUtc);
    }

    public TranscriptTailState InspectTranscriptTail(string conversationId, string? explicitPath = null)
    {
        var path = !string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath)
            ? explicitPath
            : Path.Combine(_paths.AntigravityBrainDir, conversationId, ".system_generated", "logs", "transcript.jsonl");

        if (!File.Exists(path))
        {
            return TranscriptTailState.Empty;
        }

        try
        {
            var info = new FileInfo(path);
            if (_transcriptCache.TryGetValue(path, out var cached) &&
                cached.LastWriteUtc == info.LastWriteTimeUtc &&
                cached.Length == info.Length)
            {
                return cached.Result;
            }

            var tail = ReadTailText(path, TranscriptTailBytes);
            var parsed = AnalyzeTranscriptTail(tail);
            _transcriptCache[path] = new CachedTranscriptState(info.LastWriteTimeUtc, info.Length, parsed);
            return parsed;
        }
        catch
        {
            return TranscriptTailState.Empty;
        }
    }

    public static TranscriptTailState AnalyzeTranscriptTail(string tailText)
    {
        if (string.IsNullOrWhiteSpace(tailText))
        {
            return TranscriptTailState.Empty;
        }

        var lines = tailText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var recentSteps = new List<(string? Type, string? Status, string? ToolCalls, string? Error, string? Message)>();

        // Collect meaningful steps in the latest user turn (newest first).
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (!line.StartsWith('{'))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;
                var status = root.TryGetProperty("status", out var sProp) ? sProp.GetString() : null;

                if (string.Equals(type, "CHECKPOINT", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(type, "USER_INPUT", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                string? toolCalls = null;
                if (root.TryGetProperty("tool_calls", out var tcProp))
                {
                    toolCalls = tcProp.ValueKind == JsonValueKind.String ? tcProp.GetString() : tcProp.GetRawText();
                }

                var error = root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                    ? errProp.GetString()
                    : null;
                var message = root.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String
                    ? msgProp.GetString()
                    : null;

                recentSteps.Add((type, status, toolCalls, error, message));
                if (recentSteps.Count >= 12)
                {
                    break;
                }
            }
            catch
            {
                // Ignore truncated first line when slicing from tail.
            }
        }

        if (recentSteps.Count == 0)
        {
            return TranscriptTailState.Empty;
        }

        var latest = recentSteps[0];

        // 1. Explicit waiting/pending status on the latest step.
        if (!string.IsNullOrWhiteSpace(latest.Status) &&
            (latest.Status.Contains("WAIT", StringComparison.OrdinalIgnoreCase) ||
             latest.Status.Contains("PEND", StringComparison.OrdinalIgnoreCase)))
        {
            return new TranscriptTailState(true, ExtractQuestionPrompt(latest.ToolCalls), false, false, null);
        }

        // 2. Active ask_question / request_user_input choice card:
        //    - Either latest step is PLANNER_RESPONSE invoking ask_question (tool step not completed yet),
        //    - Or latest step is GENERIC with status=RUNNING right after a PLANNER_RESPONSE invoking ask_question.
        if (string.Equals(latest.Type, "PLANNER_RESPONSE", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(latest.ToolCalls) &&
            InteractiveToolCallRegex().IsMatch(latest.ToolCalls))
        {
            return new TranscriptTailState(true, ExtractQuestionPrompt(latest.ToolCalls), false, false, null);
        }

        if (string.Equals(latest.Type, "GENERIC", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(latest.Status, "RUNNING", StringComparison.OrdinalIgnoreCase) &&
            recentSteps.Count >= 2 &&
            string.Equals(recentSteps[1].Type, "PLANNER_RESPONSE", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(recentSteps[1].ToolCalls) &&
            InteractiveToolCallRegex().IsMatch(recentSteps[1].ToolCalls))
        {
            return new TranscriptTailState(true, ExtractQuestionPrompt(recentSteps[1].ToolCalls), false, false, null);
        }

        // 3. Plan / artifact RequestFeedback=true awaiting Proceed confirmation at end of turn.
        var hasPendingFeedback = false;
        if (string.Equals(latest.Type, "PLANNER_RESPONSE", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(latest.Status, "DONE", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var step in recentSteps.Take(4))
            {
                if (!string.IsNullOrWhiteSpace(step.ToolCalls) && RequestFeedbackTrueRegex().IsMatch(step.ToolCalls))
                {
                    hasPendingFeedback = true;
                    break;
                }
            }

            return new TranscriptTailState(false, null, hasPendingFeedback, false, null);
        }

        // 4. Terminal unhandled error (no subsequent PLANNER_RESPONSE DONE).
        if (string.Equals(latest.Status, "ERROR", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(latest.Type, "ERROR_MESSAGE", StringComparison.OrdinalIgnoreCase))
        {
            return new TranscriptTailState(false, null, false, true, latest.Error ?? latest.Message);
        }

        return TranscriptTailState.Empty;
    }

    private static string? ExtractQuestionPrompt(string? toolCalls)
    {
        if (string.IsNullOrWhiteSpace(toolCalls))
        {
            return null;
        }

        var match = QuestionPromptRegex().Match(toolCalls);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static bool IsWaitingReplyHook(HookEventRecord hook) =>
        (string.Equals(hook.EventName, "PreToolUse", StringComparison.OrdinalIgnoreCase) &&
         !string.IsNullOrWhiteSpace(hook.ToolName) &&
         InteractiveReplyTools.Contains(hook.ToolName)) ||
        string.Equals(hook.EventName, "PermissionRequest", StringComparison.OrdinalIgnoreCase);

    private static bool IsWorkingHookEvent(string? eventName) =>
        string.Equals(eventName, "PreInvocation", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(eventName, "PostToolUse", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(eventName, "SessionStart", StringComparison.OrdinalIgnoreCase);

    private static bool IsHookFailure(HookEventRecord hook) =>
        !string.IsNullOrWhiteSpace(hook.Error) ||
        (!string.IsNullOrWhiteSpace(hook.TerminationReason) && FailureTerminationReasons.Contains(hook.TerminationReason));

    private static string FormatHookFailureDetail(HookEventRecord hook)
    {
        if (!string.IsNullOrWhiteSpace(hook.Error))
        {
            return TextSanitizer.Truncate(hook.Error, 110);
        }

        return hook.TerminationReason?.ToUpperInvariant() switch
        {
            "ERROR" => "模型或工具调用出错",
            "MAX_INVOCATIONS" => "达到最大调用轮次上限",
            "MAX_FORCED_INVOCATIONS" => "达到强制续跑轮次上限",
            "MAX_TOKEN_BUDGET_EXCEEDED" => "超出 Token 预算上限",
            "TERMINAL_CUSTOM_HOOK" => "被自定义 Hook 终止",
            _ => "任务执行失败"
        };
    }

    private static bool TryParseIsoTimestamp(string raw, out DateTimeOffset result)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            result = default;
            return false;
        }

        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out result);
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

    private sealed record DbSnapshot(List<DbRow> TopLevelRows, HashSet<string> SubagentIds);

    private sealed record DbRow(
        string ConversationId,
        string Title,
        string Preview,
        DateTimeOffset LastModifiedUtc,
        string WorkspaceUris,
        string Status,
        bool NotFullyIdle,
        bool Killed,
        DateTimeOffset? LastUserInputUtc);

    public sealed record AnnotationInfo(string? Title, DateTimeOffset? LastUserViewUtc)
    {
        public static readonly AnnotationInfo Empty = new(null, null);
    }

    public sealed record TranscriptTailState(
        bool IsWaitingForReply,
        string? WaitingPrompt,
        bool HasPendingArtifactFeedback,
        bool IsFailed,
        string? ErrorMessage)
    {
        public static readonly TranscriptTailState Empty = new(false, null, false, false, null);
    }

    private sealed record CachedAnnotation(DateTime LastWriteUtc, long Length, AnnotationInfo Value);
    private sealed record CachedTranscriptState(DateTime LastWriteUtc, long Length, TranscriptTailState Result);
}

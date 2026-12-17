using System.Text.Json;
using WaitingForYou.Core.Models;
using WaitingForYou.Core.Services;
using WaitingForYou.Core.Storage;

namespace WaitingForYou.Hook;

public static class Program
{
    public static int Main(string[] args)
    {
        var agent = "antigravity";
        string? eventOverride = null;
        string? dataDirOverride = null;
        var printStatus = false;

        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--status", StringComparison.OrdinalIgnoreCase))
            {
                printStatus = true;
            }
            else if (string.Equals(args[i], "--agent", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                agent = args[++i].Trim().ToLowerInvariant();
            }
            else if (string.Equals(args[i], "--event", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                eventOverride = args[++i].Trim();
            }
            else if (string.Equals(args[i], "--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                dataDirOverride = args[++i].Trim();
            }
        }

        if (printStatus)
        {
            return PrintLiveStatus(dataDirOverride);
        }

        string? parsedEventName = eventOverride;
        try
        {
            var payload = Console.IsInputRedirected ? Console.In.ReadToEnd() : string.Empty;
            var record = ParsePayload(agent, payload, eventOverride);
            if (record is not null)
            {
                parsedEventName = record.EventName;

                // Keep PreInvocation ultra-fast on inner tool loops: always persist turn start (0) and every 5th invocation.
                var shouldPersist =
                    !string.Equals(record.EventName, "PreInvocation", StringComparison.OrdinalIgnoreCase) ||
                    record.InvocationNum is null or 0 ||
                    record.InvocationNum.Value % 5 == 0;

                if (shouldPersist)
                {
                    var paths = new AppPaths(appDataDir: dataDirOverride);
                    var store = new HookEventStore(paths);
                    store.Upsert(record);
                }
            }
        }
        catch
        {
            // Never fail or block the calling agent loop.
        }

        // Strict protojson stdout contract for Antigravity hooks and clean JSON for Codex hooks.
        if (string.Equals(agent, "antigravity", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(parsedEventName, "Stop", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(parsedEventName, "PreToolUse", StringComparison.OrdinalIgnoreCase)))
        {
            Console.Out.Write("{\"decision\":\"allow\"}");
        }
        else
        {
            Console.Out.Write("{}");
        }

        return 0;
    }

    public static HookEventRecord? ParsePayload(string agent, string? stdinJson, string? eventOverride = null)
    {
        if (string.IsNullOrWhiteSpace(stdinJson))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(stdinJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var taskId = GetFirstString(root, "conversationId", "conversation_id", "threadId", "thread_id", "sessionId", "session_id");
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        var eventName = !string.IsNullOrWhiteSpace(eventOverride)
            ? eventOverride
            : GetFirstString(root, "hookEventName", "hook_event_name", "event", "type") ?? "Unknown";

        var terminationReason = GetFirstString(root, "terminationReason", "termination_reason", "stopReason", "stop_reason", "reason");
        var error = GetFirstString(root, "error", "errorMessage", "error_message");
        var title = GetFirstString(root, "title", "summary");
        var lastUserInput = GetFirstString(root, "lastUserInput", "last_user_input", "prompt", "userPrompt", "user_prompt");
        var transcriptPath = GetFirstString(root, "transcriptPath", "transcript_path", "rolloutPath", "rollout_path");

        var (toolName, toolCallId, promptPreview) = ExtractToolInfo(root);

        var workspacePath = GetFirstString(root, "cwd", "workspacePath", "workspace_path");
        if (string.IsNullOrWhiteSpace(workspacePath) &&
            root.TryGetProperty("workspacePaths", out var wsArr) &&
            wsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in wsArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    workspacePath = item.GetString();
                    break;
                }
            }
        }

        bool? fullyIdle = null;
        if (root.TryGetProperty("fullyIdle", out var idleProp) &&
            (idleProp.ValueKind == JsonValueKind.True || idleProp.ValueKind == JsonValueKind.False))
        {
            fullyIdle = idleProp.GetBoolean();
        }

        int? invocationNum = null;
        if (root.TryGetProperty("invocationNum", out var invProp) && invProp.ValueKind == JsonValueKind.Number && invProp.TryGetInt32(out var invVal))
        {
            invocationNum = invVal;
        }

        return new HookEventRecord
        {
            Agent = agent.Trim().ToLowerInvariant(),
            TaskId = taskId.Trim(),
            EventName = eventName.Trim(),
            ToolName = toolName,
            ToolCallId = toolCallId,
            PromptPreview = promptPreview,
            TerminationReason = terminationReason,
            Error = error,
            FullyIdle = fullyIdle,
            InvocationNum = invocationNum,
            Title = title,
            LastUserInput = lastUserInput,
            WorkspacePath = workspacePath,
            TranscriptPath = transcriptPath,
            TimestampUtc = DateTimeOffset.UtcNow
        };
    }

    private static (string? ToolName, string? ToolCallId, string? PromptPreview) ExtractToolInfo(JsonElement root)
    {
        string? toolName = GetFirstString(root, "toolName", "tool_name");
        string? toolCallId = GetFirstString(root, "toolCallId", "tool_call_id");
        string? promptPreview = GetFirstString(root, "message", "question");

        if (root.TryGetProperty("toolCall", out var toolCall) && toolCall.ValueKind == JsonValueKind.Object)
        {
            toolName ??= GetFirstString(toolCall, "name");
            toolCallId ??= GetFirstString(toolCall, "id");
            if (toolCall.TryGetProperty("args", out var argsEl))
            {
                promptPreview ??= ExtractFirstQuestionFromArgs(argsEl);
            }
        }
        else if (root.TryGetProperty("tool_input", out var toolInput))
        {
            promptPreview ??= ExtractFirstQuestionFromArgs(toolInput);
        }

        return (toolName, toolCallId, promptPreview);
    }

    private static string? ExtractFirstQuestionFromArgs(JsonElement argsEl)
    {
        if (argsEl.ValueKind == JsonValueKind.String)
        {
            var raw = argsEl.GetString();
            if (!string.IsNullOrWhiteSpace(raw) && raw.TrimStart().StartsWith('{'))
            {
                try
                {
                    using var inner = JsonDocument.Parse(raw);
                    return ExtractFirstQuestionFromArgs(inner.RootElement);
                }
                catch
                {
                    return null;
                }
            }

            return null;
        }

        if (argsEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (argsEl.TryGetProperty("questions", out var questionsEl))
        {
            if (questionsEl.ValueKind == JsonValueKind.String)
            {
                var qJson = questionsEl.GetString();
                if (!string.IsNullOrWhiteSpace(qJson))
                {
                    try
                    {
                        using var qDoc = JsonDocument.Parse(qJson);
                        return ExtractFirstQuestionFromArray(qDoc.RootElement);
                    }
                    catch
                    {
                        return null;
                    }
                }
            }
            else if (questionsEl.ValueKind == JsonValueKind.Array)
            {
                return ExtractFirstQuestionFromArray(questionsEl);
            }
        }

        return GetFirstString(argsEl, "question", "title", "prompt");
    }

    private static string? ExtractFirstQuestionFromArray(JsonElement arrayEl)
    {
        if (arrayEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var item in arrayEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                var q = GetFirstString(item, "question", "title", "header", "prompt");
                if (!string.IsNullOrWhiteSpace(q))
                {
                    return q;
                }
            }
        }

        return null;
    }

    private static int PrintLiveStatus(string? dataDirOverride)
    {
        var paths = new AppPaths(appDataDir: dataDirOverride);
        var settings = new SettingsStore(paths).Load();
        using var aggregator = new TaskAggregatorService(paths, settings);
        var snapshot = aggregator.CollectSnapshot();

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine($"AntigravityDetected={snapshot.AntigravityDetected}, CodexDetected={snapshot.CodexDetected}");
        Console.WriteLine($"WaitingForReply={snapshot.WaitingForReplyCount} | Failed={snapshot.FailedCount} | CompletedUnviewed={snapshot.CompletedUnviewedCount} | Working={snapshot.WorkingCount}");
        foreach (var item in snapshot.AllOrdered())
        {
            Console.WriteLine($"  [{item.Status.ToChineseLabel()}] [{item.Agent.ToDisplayName()}] ({item.WorkspaceName}) {item.Title} :: {item.Detail} [{item.Source}]");
        }

        return 0;
    }

    private static string? GetFirstString(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }

        return null;
    }
}

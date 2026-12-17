using System.Text.Json;
using System.Text.Json.Nodes;
using WaitingForYou.Core.Storage;

namespace WaitingForYou.Core.Services;

public sealed record HookInstallStatus(
    bool AntigravityInstalled,
    string AntigravityHooksPath,
    bool CodexInstalled,
    string CodexHooksPath,
    string HookExecutablePath);

/// <summary>
/// Safely merges or removes WaitingForYou hook entries in Antigravity (~/.gemini/config/hooks.json)
/// and optionally Codex (~/.codex/hooks.json) without touching unrelated user hooks or config.toml.
/// </summary>
public sealed class HookInstallerService
{
    public const string AntigravityHookKey = "waitingforyou";
    private const string CodexHookMarker = "WaitingForYou.Hook";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true
    };

    private readonly AppPaths _paths;

    public HookInstallerService(AppPaths paths)
    {
        _paths = paths;
    }

    public static string ResolveHookExecutablePath(string? baseDirectory = null)
    {
        var dir = !string.IsNullOrWhiteSpace(baseDirectory) ? baseDirectory : AppContext.BaseDirectory;
        var candidate = Path.Combine(dir, "WaitingForYou.Hook.exe");
        if (File.Exists(candidate))
        {
            return candidate;
        }

        var dllCandidate = Path.Combine(dir, "WaitingForYou.Hook.dll");
        if (File.Exists(dllCandidate))
        {
            return dllCandidate;
        }

        return candidate;
    }

    public HookInstallStatus GetStatus(string? hookExecutablePath = null)
    {
        var exe = !string.IsNullOrWhiteSpace(hookExecutablePath)
            ? hookExecutablePath
            : ResolveHookExecutablePath();

        return new HookInstallStatus(
            AntigravityInstalled: IsAntigravityInstalled(),
            AntigravityHooksPath: _paths.AntigravityHooksJsonPath,
            CodexInstalled: IsCodexInstalled(),
            CodexHooksPath: _paths.CodexHooksJsonPath,
            HookExecutablePath: exe);
    }

    public bool IsAntigravityInstalled()
    {
        if (!File.Exists(_paths.AntigravityHooksJsonPath))
        {
            return false;
        }

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(_paths.AntigravityHooksJsonPath)) as JsonObject;
            return root is not null && root.ContainsKey(AntigravityHookKey);
        }
        catch
        {
            return false;
        }
    }

    public bool IsCodexInstalled()
    {
        if (!File.Exists(_paths.CodexHooksJsonPath))
        {
            return false;
        }

        try
        {
            var raw = File.ReadAllText(_paths.CodexHooksJsonPath);
            return raw.Contains(CodexHookMarker, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public void InstallAntigravityHook(string? hookExecutablePath = null)
    {
        var exe = !string.IsNullOrWhiteSpace(hookExecutablePath)
            ? hookExecutablePath
            : ResolveHookExecutablePath();
        var command = BuildHookCommand(exe, "antigravity");

        Directory.CreateDirectory(_paths.AntigravityConfigDir);
        var root = LoadJsonObjectOrNew(_paths.AntigravityHooksJsonPath);

        // Antigravity hooks.json schema:
        // - PreInvocation and Stop are flat handler arrays.
        // - PreToolUse and PostToolUse are grouped arrays with matcher + hooks.
        root[AntigravityHookKey] = new JsonObject
        {
            ["enabled"] = true,
            ["PreInvocation"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = command,
                    ["timeout"] = 5
                }
            },
            ["PreToolUse"] = new JsonArray
            {
                new JsonObject
                {
                    ["matcher"] = "ask_question|request_user_input",
                    ["hooks"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "command",
                            ["command"] = command,
                            ["timeout"] = 5
                        }
                    }
                }
            },
            ["PostToolUse"] = new JsonArray
            {
                new JsonObject
                {
                    ["matcher"] = "ask_question|request_user_input",
                    ["hooks"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "command",
                            ["command"] = command,
                            ["timeout"] = 5
                        }
                    }
                }
            },
            ["Stop"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = command,
                    ["timeout"] = 5
                }
            }
        };

        SaveJsonAtomically(_paths.AntigravityHooksJsonPath, root);
    }

    public void UninstallAntigravityHook()
    {
        if (!File.Exists(_paths.AntigravityHooksJsonPath))
        {
            return;
        }

        var root = LoadJsonObjectOrNew(_paths.AntigravityHooksJsonPath);
        if (root.Remove(AntigravityHookKey))
        {
            SaveJsonAtomically(_paths.AntigravityHooksJsonPath, root);
        }
    }

    public void InstallCodexHook(string? hookExecutablePath = null)
    {
        var exe = !string.IsNullOrWhiteSpace(hookExecutablePath)
            ? hookExecutablePath
            : ResolveHookExecutablePath();
        var command = BuildHookCommand(exe, "codex");

        Directory.CreateDirectory(_paths.CodexDataDir);
        var root = LoadJsonObjectOrNew(_paths.CodexHooksJsonPath);
        if (root["hooks"] is not JsonObject hooksObj)
        {
            hooksObj = new JsonObject();
            root["hooks"] = hooksObj;
        }

        foreach (var eventName in new[] { "UserPromptSubmit", "PermissionRequest", "Stop", "Interrupt" })
        {
            if (hooksObj[eventName] is not JsonArray arr)
            {
                arr = new JsonArray();
                hooksObj[eventName] = arr;
            }

            RemoveCodexEntries(arr);
            arr.Add(new JsonObject
            {
                ["hooks"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = command
                    }
                }
            });
        }

        SaveJsonAtomically(_paths.CodexHooksJsonPath, root);
    }

    public void UninstallCodexHook()
    {
        if (!File.Exists(_paths.CodexHooksJsonPath))
        {
            return;
        }

        var root = LoadJsonObjectOrNew(_paths.CodexHooksJsonPath);
        if (root["hooks"] is not JsonObject hooksObj)
        {
            return;
        }

        var changed = false;
        foreach (var kv in hooksObj.ToList())
        {
            if (kv.Value is JsonArray arr && RemoveCodexEntries(arr))
            {
                changed = true;
            }
        }

        if (changed)
        {
            SaveJsonAtomically(_paths.CodexHooksJsonPath, root);
        }
    }

    private static bool RemoveCodexEntries(JsonArray arr)
    {
        var removed = false;
        for (var i = arr.Count - 1; i >= 0; i--)
        {
            var raw = arr[i]?.ToJsonString() ?? string.Empty;
            if (raw.Contains(CodexHookMarker, StringComparison.OrdinalIgnoreCase))
            {
                arr.RemoveAt(i);
                removed = true;
            }
        }

        return removed;
    }

    private static string BuildHookCommand(string executablePath, string agent)
    {
        if (executablePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return $"dotnet \"{executablePath}\" --agent {agent}";
        }

        return $"\"{executablePath}\" --agent {agent}";
    }

    private static JsonObject LoadJsonObjectOrNew(string path)
    {
        if (!File.Exists(path))
        {
            return new JsonObject();
        }

        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text))
        {
            return new JsonObject();
        }

        return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
    }

    private static void SaveJsonAtomically(string path, JsonObject root)
    {
        var tempPath = $"{path}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(tempPath, root.ToJsonString(WriteOptions));
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore */ }
            }
        }
    }
}

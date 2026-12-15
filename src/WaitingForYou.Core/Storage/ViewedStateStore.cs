using System.Text.Json;
using WaitingForYou.Core.Models;

namespace WaitingForYou.Core.Storage;

/// <summary>
/// Persists only minimal viewed-watermark timestamps (taskKey -> dismissedEventUtc) so viewed tasks
/// disappear immediately and are not shown again until a newer turn executes on that conversation.
/// </summary>
public sealed class ViewedStateStore
{
    private static readonly TimeSpan RetentionWindow = TimeSpan.FromDays(30);
    private static readonly TimeSpan ClockGrace = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly object _sync = new();
    private Dictionary<string, DateTimeOffset> _watermarks;

    public ViewedStateStore(AppPaths paths)
        : this(paths.ViewedStateFilePath)
    {
    }

    public ViewedStateStore(string filePath)
    {
        _filePath = filePath;
        _watermarks = LoadInternal();
    }

    public bool IsViewed(string taskKey, DateTimeOffset eventTimeUtc)
    {
        lock (_sync)
        {
            return _watermarks.TryGetValue(taskKey, out var dismissedAt) &&
                   eventTimeUtc <= dismissedAt + ClockGrace;
        }
    }

    public void MarkViewed(string taskKey, DateTimeOffset eventTimeUtc)
    {
        if (string.IsNullOrWhiteSpace(taskKey))
        {
            return;
        }

        lock (_sync)
        {
            var watermark = eventTimeUtc > DateTimeOffset.UtcNow ? eventTimeUtc : DateTimeOffset.UtcNow;
            if (!_watermarks.TryGetValue(taskKey, out var existing) || watermark > existing)
            {
                _watermarks[taskKey] = watermark;
                PruneAndSaveLocked();
            }
        }
    }

    public void MarkAllViewed(IEnumerable<AgentTaskItem> items)
    {
        lock (_sync)
        {
            var now = DateTimeOffset.UtcNow;
            var changed = false;
            foreach (var item in items)
            {
                if (item.Status == AgentTaskStatus.Working)
                {
                    continue;
                }

                var watermark = item.UpdatedAtUtc > now ? item.UpdatedAtUtc : now;
                if (!_watermarks.TryGetValue(item.Key, out var existing) || watermark > existing)
                {
                    _watermarks[item.Key] = watermark;
                    changed = true;
                }
            }

            if (changed)
            {
                PruneAndSaveLocked();
            }
        }
    }

    private Dictionary<string, DateTimeOffset> LoadInternal()
    {
        if (!File.Exists(_filePath))
        {
            return new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var data = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(stream, JsonOptions);
            return data is null
                ? new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, DateTimeOffset>(data, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void PruneAndSaveLocked()
    {
        var cutoff = DateTimeOffset.UtcNow - RetentionWindow;
        foreach (var staleKey in _watermarks.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
        {
            _watermarks.Remove(staleKey);
        }

        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{_filePath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(_watermarks, JsonOptions));
            File.Move(tempPath, _filePath, overwrite: true);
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

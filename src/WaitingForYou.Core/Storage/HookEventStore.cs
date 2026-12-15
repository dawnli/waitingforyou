using System.Text.Json;
using WaitingForYou.Core.Models;

namespace WaitingForYou.Core.Storage;

public sealed class HookEventStore
{
    private const string MutexName = @"Local\WaitingForYou.HookEvents.v1";
    private static readonly TimeSpan RetentionWindow = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _filePath;

    public HookEventStore(AppPaths paths)
        : this(paths.HookEventsFilePath)
    {
    }

    public HookEventStore(string filePath)
    {
        _filePath = filePath;
    }

    public IReadOnlyDictionary<string, HookEventRecord> LoadAll()
    {
        if (!File.Exists(_filePath))
        {
            return new Dictionary<string, HookEventRecord>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var data = JsonSerializer.Deserialize<Dictionary<string, HookEventRecord>>(stream, JsonOptions);
            return data is null
                ? new Dictionary<string, HookEventRecord>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, HookEventRecord>(data, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, HookEventRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Upsert(HookEventRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.Agent) || string.IsNullOrWhiteSpace(record.TaskId))
        {
            return;
        }

        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var mutex = new Mutex(false, MutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromMilliseconds(600));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                return;
            }

            var current = new Dictionary<string, HookEventRecord>(LoadAll(), StringComparer.OrdinalIgnoreCase);

            if (current.TryGetValue(record.Key, out var existing))
            {
                // Preserve known metadata if the newer hook event omitted it.
                record = record with
                {
                    Title = !string.IsNullOrWhiteSpace(record.Title) ? record.Title : existing.Title,
                    LastUserInput = !string.IsNullOrWhiteSpace(record.LastUserInput) ? record.LastUserInput : existing.LastUserInput,
                    WorkspacePath = !string.IsNullOrWhiteSpace(record.WorkspacePath) ? record.WorkspacePath : existing.WorkspacePath,
                    TranscriptPath = !string.IsNullOrWhiteSpace(record.TranscriptPath) ? record.TranscriptPath : existing.TranscriptPath
                };
            }

            current[record.Key] = record;

            var cutoff = DateTimeOffset.UtcNow - RetentionWindow;
            foreach (var staleKey in current.Where(kv => kv.Value.TimestampUtc < cutoff).Select(kv => kv.Key).ToList())
            {
                current.Remove(staleKey);
            }

            WriteAtomically(current);
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { /* ignore */ }
            }
        }
    }

    private void WriteAtomically(Dictionary<string, HookEventRecord> data)
    {
        var tempPath = $"{_filePath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            var json = JsonSerializer.Serialize(data, JsonOptions);
            File.WriteAllText(tempPath, json);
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

using System.Diagnostics;
using WaitingForYou.Core.Models;
using WaitingForYou.Core.Providers;
using WaitingForYou.Core.Storage;

namespace WaitingForYou.Core.Services;

/// <summary>
/// Orchestrates periodic polling + real-time file watchers across all AI agent providers,
/// categorizing tasks strictly by priority: Failed -> CompletedUnviewed -> Working.
/// Viewed tasks are never retained in snapshots.
/// </summary>
public sealed class TaskAggregatorService : IDisposable
{
    private readonly AppPaths _paths;
    private readonly HookEventStore _hookStore;
    private readonly ViewedStateStore _viewedStore;
    private readonly IReadOnlyList<IAgentTaskProvider> _providers;
    private readonly object _refreshLock = new();
    private readonly List<FileSystemWatcher> _watchers = [];

    private System.Threading.Timer? _pollTimer;
    private System.Threading.Timer? _debounceTimer;
    private AppSettings _settings;
    private DashboardSnapshot _latestSnapshot = DashboardSnapshot.Empty;
    private bool _disposed;

    public event EventHandler<DashboardSnapshot>? SnapshotUpdated;

    public DashboardSnapshot LatestSnapshot => _latestSnapshot;

    public TaskAggregatorService(
        AppPaths paths,
        AppSettings settings,
        HookEventStore? hookStore = null,
        ViewedStateStore? viewedStore = null,
        IReadOnlyList<IAgentTaskProvider>? providers = null)
    {
        _paths = paths;
        _settings = settings;
        _hookStore = hookStore ?? new HookEventStore(paths);
        _viewedStore = viewedStore ?? new ViewedStateStore(paths);
        _providers = providers ??
        [
            new AntigravityTaskProvider(paths),
            new CodexTaskProvider(paths)
        ];
    }

    public void Start()
    {
        _paths.EnsureAppDataDir();
        SetupWatchers();

        _debounceTimer = new System.Threading.Timer(_ => RefreshNow(), null, Timeout.Infinite, Timeout.Infinite);
        _pollTimer = new System.Threading.Timer(
            _ => RefreshNow(),
            null,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(Math.Clamp(_settings.PollIntervalMs, 500, 10000)));
    }

    public void UpdateSettings(AppSettings settings)
    {
        _settings = settings;
        _pollTimer?.Change(
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(Math.Clamp(_settings.PollIntervalMs, 500, 10000)));
    }

    public void MarkTaskViewed(AgentTaskItem item)
    {
        if (item.Status == AgentTaskStatus.Working)
        {
            return;
        }

        _viewedStore.MarkViewed(item.Key, item.UpdatedAtUtc);
        RefreshNow();
    }

    public void MarkAllPendingViewed()
    {
        var current = _latestSnapshot;
        var pending = current.FailedTasks.Concat(current.CompletedUnviewedTasks);
        _viewedStore.MarkAllViewed(pending);
        RefreshNow();
    }

    public DashboardSnapshot CollectSnapshot(DateTimeOffset? nowUtcOverride = null)
    {
        var nowUtc = nowUtcOverride ?? DateTimeOffset.UtcNow;
        var hookEvents = _hookStore.LoadAll();
        var (agyRunning, codexRunning) = DetectRunningAgentProcesses();

        var context = new TaskQueryContext
        {
            NowUtc = nowUtc,
            LookbackWindow = TimeSpan.FromHours(Math.Clamp(_settings.LookbackHours, 1, 720)),
            HookEvents = hookEvents,
            ViewedState = _viewedStore,
            IsAntigravityProcessRunning = agyRunning,
            IsCodexProcessRunning = codexRunning
        };

        var agyDetected = false;
        var codexDetected = false;
        var dedup = new Dictionary<string, AgentTaskItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var provider in _providers)
        {
            var available = provider.IsAvailable();
            if (provider.Agent == AgentKind.Antigravity) agyDetected |= available;
            if (provider.Agent == AgentKind.Codex) codexDetected |= available;

            if (!MatchesAgentFilter(provider.Agent, _settings.AgentFilter))
            {
                continue;
            }

            IReadOnlyList<AgentTaskItem> items;
            try
            {
                items = provider.CollectTasks(context);
            }
            catch
            {
                continue;
            }

            foreach (var item in items)
            {
                if (!dedup.TryGetValue(item.Key, out var existing) ||
                    item.Status < existing.Status ||
                    (item.Status == existing.Status && item.UpdatedAtUtc > existing.UpdatedAtUtc))
                {
                    dedup[item.Key] = item;
                }
            }
        }

        var waitingForReply = dedup.Values
            .Where(t => t.Status == AgentTaskStatus.WaitingForReply)
            .OrderByDescending(t => t.UpdatedAtUtc)
            .ToList();

        var failed = dedup.Values
            .Where(t => t.Status == AgentTaskStatus.Failed)
            .OrderByDescending(t => t.UpdatedAtUtc)
            .ToList();

        var completedUnviewed = dedup.Values
            .Where(t => t.Status == AgentTaskStatus.CompletedUnviewed)
            .OrderByDescending(t => t.UpdatedAtUtc)
            .ToList();

        var working = dedup.Values
            .Where(t => t.Status == AgentTaskStatus.Working)
            .OrderByDescending(t => t.UpdatedAtUtc)
            .ToList();

        return new DashboardSnapshot
        {
            CapturedAtUtc = nowUtc,
            WaitingForReplyTasks = waitingForReply,
            FailedTasks = failed,
            CompletedUnviewedTasks = completedUnviewed,
            WorkingTasks = working,
            AntigravityDetected = agyDetected,
            CodexDetected = codexDetected
        };
    }

    public DashboardSnapshot RefreshNow()
    {
        if (_disposed)
        {
            return _latestSnapshot;
        }

        DashboardSnapshot snapshot;
        lock (_refreshLock)
        {
            if (_disposed)
            {
                return _latestSnapshot;
            }

            snapshot = CollectSnapshot();
            _latestSnapshot = snapshot;
        }

        SnapshotUpdated?.Invoke(this, snapshot);
        return snapshot;
    }

    private void SetupWatchers()
    {
        TryAddWatcher(_paths.AppDataDir, "hook-events.json");
        TryAddWatcher(_paths.AntigravityAnnotationsDir, "*.pbtxt");
    }

    private void TryAddWatcher(string directory, string filter)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(directory, filter)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };

            FileSystemEventHandler handler = (_, _) => ScheduleDebouncedRefresh();
            RenamedEventHandler renameHandler = (_, _) => ScheduleDebouncedRefresh();

            watcher.Changed += handler;
            watcher.Created += handler;
            watcher.Deleted += handler;
            watcher.Renamed += renameHandler;
            _watchers.Add(watcher);
        }
        catch
        {
            // Fall back cleanly to timer polling.
        }
    }

    private void ScheduleDebouncedRefresh()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _debounceTimer?.Change(120, Timeout.Infinite);
        }
        catch
        {
            // Ignore timer races during shutdown.
        }
    }

    private static bool MatchesAgentFilter(AgentKind kind, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter) || string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return AgentKindExtensions.TryParseKey(filter, out var parsed) && parsed == kind;
    }

    private static (bool AntigravityRunning, bool CodexRunning) DetectRunningAgentProcesses()
    {
        var agy = false;
        var codex = false;
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    var name = proc.ProcessName;
                    if (!agy && name.Contains("antigravity", StringComparison.OrdinalIgnoreCase))
                    {
                        agy = true;
                    }
                    else if (!codex && name.Contains("codex", StringComparison.OrdinalIgnoreCase))
                    {
                        codex = true;
                    }
                }
                catch
                {
                    // Ignore inaccessible processes.
                }
                finally
                {
                    proc.Dispose();
                }

                if (agy && codex)
                {
                    break;
                }
            }
        }
        catch
        {
            // Ignore process enumeration issues.
        }

        return (agy, codex);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pollTimer?.Dispose();
        _debounceTimer?.Dispose();
        foreach (var watcher in _watchers)
        {
            try { watcher.Dispose(); } catch { /* ignore */ }
        }

        _watchers.Clear();
    }
}

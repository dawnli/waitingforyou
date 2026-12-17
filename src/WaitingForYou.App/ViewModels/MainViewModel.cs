using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using WpfColor = System.Windows.Media.Color;
using System.Windows.Media;
using WaitingForYou.App.Services;
using WaitingForYou.Core.Models;
using WaitingForYou.Core.Services;
using WaitingForYou.Core.Storage;

namespace WaitingForYou.App.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private static readonly SolidColorBrush PurpleDot = Freeze(WpfColor.FromRgb(0xE8, 0x79, 0xF9));
    private static readonly SolidColorBrush RedDot = Freeze(WpfColor.FromRgb(0xFB, 0x71, 0x85));
    private static readonly SolidColorBrush AmberDot = Freeze(WpfColor.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly SolidColorBrush CyanDot = Freeze(WpfColor.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush IdleDot = Freeze(WpfColor.FromRgb(0x34, 0xD3, 0x99));
    private static readonly SolidColorBrush OfflineDot = Freeze(WpfColor.FromRgb(0x47, 0x55, 0x69));

    private static readonly SolidColorBrush WaitingReplyBorder = Freeze(WpfColor.FromArgb(0xB3, 0xE8, 0x79, 0xF9));
    private static readonly SolidColorBrush FailedBorder = Freeze(WpfColor.FromArgb(0x99, 0xFB, 0x71, 0x85));
    private static readonly SolidColorBrush CompletedBorder = Freeze(WpfColor.FromArgb(0x99, 0xFB, 0xBF, 0x24));
    private static readonly SolidColorBrush WorkingBorder = Freeze(WpfColor.FromArgb(0x88, 0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush DefaultBorder = Freeze(WpfColor.FromArgb(0x30, 0xFF, 0xFF, 0xFF));

    private readonly TaskAggregatorService _aggregator;
    private readonly SettingsStore _settingsStore;
    private readonly HookInstallerService _hookInstaller;
    private readonly WindowActivatorService _windowActivator;
    private readonly AutoStartService _autoStart;
    private readonly AppSettings _settings;

    private bool _isCollapsed;
    private bool _isSettingsOpen;
    private bool _alwaysOnTop;
    private bool _autoResizeHeight;
    private double _windowOpacity;
    private double _taskListMaxHeight = 820;
    private double _taskListHeight = double.NaN;
    private int _lookbackHours;
    private string _agentFilter;
    private bool _markViewedOnFocus;
    private bool _autoLocateAntigravityConversation;
    private bool _startWithWindows;

    private int _waitingForReplyCount;
    private int _failedCount;
    private int _completedUnviewedCount;
    private int _workingCount;
    private bool _antigravityDetected;
    private bool _codexDetected;
    private bool _antigravityHookInstalled;
    private bool _codexHookInstalled;
    private string _statusMessage = string.Empty;
    private DateTimeOffset _lastUpdatedLocal = DateTimeOffset.Now;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? CollapseModeChanged;
    public event Action? HideToTrayRequested;

    public ObservableCollection<TaskCardViewModel> WaitingForReplyTasks { get; } = [];
    public ObservableCollection<TaskCardViewModel> FailedTasks { get; } = [];
    public ObservableCollection<TaskCardViewModel> CompletedUnviewedTasks { get; } = [];
    public ObservableCollection<TaskCardViewModel> WorkingTasks { get; } = [];

    public RelayCommand ToggleCollapseCommand { get; }
    public RelayCommand ToggleSettingsCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand MarkAllViewedCommand { get; }
    public RelayCommand HideToTrayCommand { get; }
    public RelayCommand SetFilterCommand { get; }
    public RelayCommand SetLookbackCommand { get; }
    public RelayCommand MarkTaskViewedCommand { get; }
    public RelayCommand FocusTaskCommand { get; }
    public RelayCommand ToggleAntigravityHookCommand { get; }
    public RelayCommand ToggleCodexHookCommand { get; }

    public MainViewModel(
        TaskAggregatorService aggregator,
        SettingsStore settingsStore,
        HookInstallerService hookInstaller,
        WindowActivatorService windowActivator,
        AutoStartService autoStart,
        AppSettings settings)
    {
        _aggregator = aggregator;
        _settingsStore = settingsStore;
        _hookInstaller = hookInstaller;
        _windowActivator = windowActivator;
        _autoStart = autoStart;
        _settings = settings;

        _isCollapsed = settings.IsCollapsed;
        _alwaysOnTop = settings.AlwaysOnTop;
        _autoResizeHeight = settings.AutoResizeHeight;
        _windowOpacity = settings.Opacity;
        _lookbackHours = settings.LookbackHours;
        _agentFilter = settings.AgentFilter;
        _markViewedOnFocus = settings.MarkViewedOnFocus;
        _autoLocateAntigravityConversation = settings.AutoLocateAntigravityConversation;
        _startWithWindows = autoStart.IsEnabled() || settings.StartWithWindows;

        ToggleCollapseCommand = new RelayCommand(() => IsCollapsed = !IsCollapsed);
        ToggleSettingsCommand = new RelayCommand(() =>
        {
            IsSettingsOpen = !IsSettingsOpen;
            if (IsSettingsOpen)
            {
                RefreshHookStatuses();
            }
        });
        RefreshCommand = new RelayCommand(() => _aggregator.RefreshNow());
        MarkAllViewedCommand = new RelayCommand(() =>
        {
            _aggregator.MarkAllPendingViewed();
            SetStatusMessage("已清除全部待处理任务");
        });
        HideToTrayCommand = new RelayCommand(() => HideToTrayRequested?.Invoke());
        SetFilterCommand = new RelayCommand(p =>
        {
            if (p is string filter)
            {
                AgentFilter = filter;
            }
        });
        SetLookbackCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out var hrs))
            {
                LookbackHours = hrs;
            }
        });
        MarkTaskViewedCommand = new RelayCommand(p =>
        {
            if (p is TaskCardViewModel card)
            {
                _aggregator.MarkTaskViewed(card.Model);
            }
        });
        FocusTaskCommand = new RelayCommand(p =>
        {
            if (p is TaskCardViewModel card)
            {
                _ = NavigateToCardAsync(card);
            }
        });
        ToggleAntigravityHookCommand = new RelayCommand(ToggleAntigravityHook);
        ToggleCodexHookCommand = new RelayCommand(ToggleCodexHook);

        RefreshHookStatuses();
    }

    public AppSettings Settings => _settings;

    public bool IsCollapsed
    {
        get => _isCollapsed;
        set
        {
            if (SetField(ref _isCollapsed, value))
            {
                if (value)
                {
                    IsSettingsOpen = false;
                }

                _settings.IsCollapsed = value;
                _settingsStore.Save(_settings);
                OnPropertyChanged(nameof(IsExpanded));
                CollapseModeChanged?.Invoke();
            }
        }
    }

    public bool IsExpanded => !_isCollapsed;

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set => SetField(ref _isSettingsOpen, value);
    }

    public bool AlwaysOnTop
    {
        get => _alwaysOnTop;
        set
        {
            if (SetField(ref _alwaysOnTop, value))
            {
                _settings.AlwaysOnTop = value;
                _settingsStore.Save(_settings);
            }
        }
    }

    public bool AutoResizeHeight
    {
        get => _autoResizeHeight;
        set
        {
            if (SetField(ref _autoResizeHeight, value))
            {
                _settings.AutoResizeHeight = value;
                _settingsStore.Save(_settings);
            }
        }
    }

    public double TaskListMaxHeight
    {
        get => _taskListMaxHeight;
        private set => SetField(ref _taskListMaxHeight, value);
    }

    public double TaskListHeight
    {
        get => _taskListHeight;
        private set => SetField(ref _taskListHeight, value);
    }

    public void UpdateTaskListSizing(double maxAvailableHeight)
    {
        const double compactFixedHeight = 450.0;
        var safeMax = Math.Max(200.0, maxAvailableHeight);

        if (_autoResizeHeight)
        {
            TaskListHeight = double.NaN; // Auto: smoothly expands & shrinks to exact task count
            TaskListMaxHeight = safeMax; // Capped safely above taskbar / screen bottom
        }
        else
        {
            var fixedCap = Math.Min(compactFixedHeight, safeMax);
            TaskListMaxHeight = fixedCap;
            TaskListHeight = fixedCap;
        }
    }

    public double WindowOpacity
    {
        get => _windowOpacity;
        set
        {
            var clamped = Math.Clamp(value, 0.65, 1.0);
            if (SetField(ref _windowOpacity, clamped))
            {
                _settings.Opacity = clamped;
                _settingsStore.Save(_settings);
                OnPropertyChanged(nameof(OpacityPercentText));
            }
        }
    }

    public string OpacityPercentText => $"{(int)Math.Round(_windowOpacity * 100)}%";

    public int LookbackHours
    {
        get => _lookbackHours;
        set
        {
            if (SetField(ref _lookbackHours, value))
            {
                _settings.LookbackHours = value;
                _settingsStore.Save(_settings);
                _aggregator.UpdateSettings(_settings);
                OnPropertyChanged(nameof(IsLookback6));
                OnPropertyChanged(nameof(IsLookback24));
                OnPropertyChanged(nameof(IsLookback72));
                OnPropertyChanged(nameof(IsLookback168));
            }
        }
    }

    public bool IsLookback6 => _lookbackHours == 6;
    public bool IsLookback24 => _lookbackHours == 24;
    public bool IsLookback72 => _lookbackHours == 72;
    public bool IsLookback168 => _lookbackHours == 168;

    public string AgentFilter
    {
        get => _agentFilter;
        set
        {
            if (SetField(ref _agentFilter, value))
            {
                _settings.AgentFilter = value;
                _settingsStore.Save(_settings);
                _aggregator.UpdateSettings(_settings);
                OnPropertyChanged(nameof(IsFilterAll));
                OnPropertyChanged(nameof(IsFilterAntigravity));
                OnPropertyChanged(nameof(IsFilterCodex));
            }
        }
    }

    public bool IsFilterAll => string.Equals(_agentFilter, "all", StringComparison.OrdinalIgnoreCase);
    public bool IsFilterAntigravity => string.Equals(_agentFilter, "antigravity", StringComparison.OrdinalIgnoreCase);
    public bool IsFilterCodex => string.Equals(_agentFilter, "codex", StringComparison.OrdinalIgnoreCase);

    public bool MarkViewedOnFocus
    {
        get => _markViewedOnFocus;
        set
        {
            if (SetField(ref _markViewedOnFocus, value))
            {
                _settings.MarkViewedOnFocus = value;
                _settingsStore.Save(_settings);
            }
        }
    }

    public bool AutoLocateAntigravityConversation
    {
        get => _autoLocateAntigravityConversation;
        set
        {
            if (SetField(ref _autoLocateAntigravityConversation, value))
            {
                _settings.AutoLocateAntigravityConversation = value;
                _settingsStore.Save(_settings);
            }
        }
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (SetField(ref _startWithWindows, value))
            {
                _settings.StartWithWindows = value;
                _settingsStore.Save(_settings);
                _autoStart.SetEnabled(value);
            }
        }
    }

    public int WaitingForReplyCount
    {
        get => _waitingForReplyCount;
        private set => SetField(ref _waitingForReplyCount, value);
    }

    public int FailedCount
    {
        get => _failedCount;
        private set => SetField(ref _failedCount, value);
    }

    public int CompletedUnviewedCount
    {
        get => _completedUnviewedCount;
        private set => SetField(ref _completedUnviewedCount, value);
    }

    public int WorkingCount
    {
        get => _workingCount;
        private set => SetField(ref _workingCount, value);
    }

    public bool HasWaitingForReply => _waitingForReplyCount > 0;
    public bool HasFailed => _failedCount > 0;
    public bool HasCompletedUnviewed => _completedUnviewedCount > 0;
    public bool HasWorking => _workingCount > 0;
    public bool HasPendingToClear => _failedCount + _completedUnviewedCount > 0;
    public bool IsAllEmpty => _waitingForReplyCount + _failedCount + _completedUnviewedCount + _workingCount == 0;

    public SolidColorBrush PrimaryStatusDotBrush =>
        _waitingForReplyCount > 0 ? PurpleDot
        : _failedCount > 0 ? RedDot
        : _completedUnviewedCount > 0 ? AmberDot
        : _workingCount > 0 ? CyanDot
        : IdleDot;

    public SolidColorBrush CapsuleBorderBrush =>
        _waitingForReplyCount > 0 ? WaitingReplyBorder
        : _failedCount > 0 ? FailedBorder
        : _completedUnviewedCount > 0 ? CompletedBorder
        : _workingCount > 0 ? WorkingBorder
        : DefaultBorder;

    public bool AntigravityDetected
    {
        get => _antigravityDetected;
        private set
        {
            if (SetField(ref _antigravityDetected, value))
            {
                OnPropertyChanged(nameof(AntigravityDotBrush));
            }
        }
    }

    public bool CodexDetected
    {
        get => _codexDetected;
        private set
        {
            if (SetField(ref _codexDetected, value))
            {
                OnPropertyChanged(nameof(CodexDotBrush));
            }
        }
    }

    public SolidColorBrush AntigravityDotBrush => _antigravityDetected ? IdleDot : OfflineDot;
    public SolidColorBrush CodexDotBrush => _codexDetected ? IdleDot : OfflineDot;

    public bool AntigravityHookInstalled
    {
        get => _antigravityHookInstalled;
        private set
        {
            if (SetField(ref _antigravityHookInstalled, value))
            {
                OnPropertyChanged(nameof(AntigravityHookButtonText));
                OnPropertyChanged(nameof(AntigravityHookStatusText));
            }
        }
    }

    public bool CodexHookInstalled
    {
        get => _codexHookInstalled;
        private set
        {
            if (SetField(ref _codexHookInstalled, value))
            {
                OnPropertyChanged(nameof(CodexHookButtonText));
                OnPropertyChanged(nameof(CodexHookStatusText));
            }
        }
    }

    public string AntigravityHookStatusText => _antigravityHookInstalled ? "已接入全局 Hook + 本地状态" : "当前为本地只读直连";
    public string AntigravityHookButtonText => _antigravityHookInstalled ? "移除 Hook" : "一键接入";

    public string CodexHookStatusText => _codexHookInstalled ? "已接入 Hook + 本地直连" : "本地只读直连（推荐）";
    public string CodexHookButtonText => _codexHookInstalled ? "移除 Hook" : "接入 Hook";

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetField(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatusMessage));
            }
        }
    }

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(_statusMessage);

    public string LastUpdatedText => $"同步于 {_lastUpdatedLocal:HH:mm:ss}";

    public void ApplySnapshot(DashboardSnapshot snapshot)
    {
        SyncCollection(WaitingForReplyTasks, snapshot.WaitingForReplyTasks, snapshot.CapturedAtUtc);
        SyncCollection(FailedTasks, snapshot.FailedTasks, snapshot.CapturedAtUtc);
        SyncCollection(CompletedUnviewedTasks, snapshot.CompletedUnviewedTasks, snapshot.CapturedAtUtc);
        SyncCollection(WorkingTasks, snapshot.WorkingTasks, snapshot.CapturedAtUtc);

        WaitingForReplyCount = snapshot.WaitingForReplyCount;
        FailedCount = snapshot.FailedCount;
        CompletedUnviewedCount = snapshot.CompletedUnviewedCount;
        WorkingCount = snapshot.WorkingCount;
        AntigravityDetected = snapshot.AntigravityDetected;
        CodexDetected = snapshot.CodexDetected;
        _lastUpdatedLocal = snapshot.CapturedAtUtc.ToLocalTime();

        OnPropertyChanged(nameof(HasWaitingForReply));
        OnPropertyChanged(nameof(HasFailed));
        OnPropertyChanged(nameof(HasCompletedUnviewed));
        OnPropertyChanged(nameof(HasWorking));
        OnPropertyChanged(nameof(HasPendingToClear));
        OnPropertyChanged(nameof(IsAllEmpty));
        OnPropertyChanged(nameof(PrimaryStatusDotBrush));
        OnPropertyChanged(nameof(CapsuleBorderBrush));
        OnPropertyChanged(nameof(LastUpdatedText));
    }

    public void RefreshHookStatuses()
    {
        var status = _hookInstaller.GetStatus();
        AntigravityHookInstalled = status.AntigravityInstalled;
        CodexHookInstalled = status.CodexInstalled;
    }

    private async Task NavigateToCardAsync(TaskCardViewModel card)
    {
        var result = await _windowActivator.NavigateToTaskAsync(card.Model, AutoLocateAntigravityConversation);
        if (MarkViewedOnFocus && card.CanMarkViewed)
        {
            _aggregator.MarkTaskViewed(card.Model);
        }

        if (!string.IsNullOrWhiteSpace(result.FeedbackMessage))
        {
            SetStatusMessage(result.FeedbackMessage);
        }
        else if (!result.Succeeded)
        {
            SetStatusMessage($"未找到正在运行的 {card.AgentBadgeText} 窗口");
        }
    }

    private void ToggleAntigravityHook()
    {
        try
        {
            if (AntigravityHookInstalled)
            {
                _hookInstaller.UninstallAntigravityHook();
                SetStatusMessage("已移除 Antigravity 全局 Hook");
            }
            else
            {
                _hookInstaller.InstallAntigravityHook();
                SetStatusMessage("已接入 Antigravity 全局 Hook");
            }

            RefreshHookStatuses();
        }
        catch (Exception ex)
        {
            SetStatusMessage($"操作失败: {ex.Message}");
        }
    }

    private void ToggleCodexHook()
    {
        try
        {
            if (CodexHookInstalled)
            {
                _hookInstaller.UninstallCodexHook();
                SetStatusMessage("已移除 Codex Hook");
            }
            else
            {
                _hookInstaller.InstallCodexHook();
                SetStatusMessage("已写入 ~/.codex/hooks.json（需在 Codex /hooks 信任）");
            }

            RefreshHookStatuses();
        }
        catch (Exception ex)
        {
            SetStatusMessage($"操作失败: {ex.Message}");
        }
    }

    private void SetStatusMessage(string message)
    {
        StatusMessage = message;
        _ = ClearStatusAfterDelayAsync(message);
    }

    private async Task ClearStatusAfterDelayAsync(string expected)
    {
        await Task.Delay(3500);
        if (string.Equals(StatusMessage, expected, StringComparison.Ordinal))
        {
            StatusMessage = string.Empty;
        }
    }

    private static void SyncCollection(
        ObservableCollection<TaskCardViewModel> target,
        IReadOnlyList<AgentTaskItem> source,
        DateTimeOffset nowUtc)
    {
        var next = source.Select(item => new TaskCardViewModel(item, nowUtc)).ToList();

        // Avoid needless collection resets if keys, status, title, detail, and time label are identical.
        if (target.Count == next.Count)
        {
            var identical = true;
            for (var i = 0; i < next.Count; i++)
            {
                var a = target[i];
                var b = next[i];
                if (!string.Equals(a.Key, b.Key, StringComparison.OrdinalIgnoreCase) ||
                    a.Status != b.Status ||
                    a.Model.UpdatedAtUtc != b.Model.UpdatedAtUtc ||
                    !string.Equals(a.Title, b.Title, StringComparison.Ordinal) ||
                    !string.Equals(a.Model.WindowMatchHint, b.Model.WindowMatchHint, StringComparison.Ordinal) ||
                    !string.Equals(a.Detail, b.Detail, StringComparison.Ordinal) ||
                    !string.Equals(a.RelativeTimeText, b.RelativeTimeText, StringComparison.Ordinal))
                {
                    identical = false;
                    break;
                }
            }

            if (identical)
            {
                return;
            }
        }

        target.Clear();
        foreach (var item in next)
        {
            target.Add(item);
        }
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static SolidColorBrush Freeze(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

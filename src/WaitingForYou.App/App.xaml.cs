using System.Windows;
using WaitingForYou.App.Services;
using WaitingForYou.App.ViewModels;
using WaitingForYou.Core.Models;
using WaitingForYou.Core.Services;
using WaitingForYou.Core.Storage;

namespace WaitingForYou.App;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\WaitingForYou.App.SingleInstance.v1";
    private const string ActivateEventName = @"Local\WaitingForYou.App.Activate.v1";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _activateListenerCts;

    private TaskAggregatorService? _aggregator;
    private TrayIconService? _trayIcon;
    private MainWindow? _mainWindow;
    private MainViewModel? _viewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            TrySignalExistingInstance();
            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        StartActivationListener();

        var paths = AppPaths.Default;
        var settingsStore = new SettingsStore(paths);
        var settings = settingsStore.Load();
        var hookInstaller = new HookInstallerService(paths);
        var windowActivator = new WindowActivatorService();
        var autoStart = new AutoStartService();

        _aggregator = new TaskAggregatorService(paths, settings);
        _viewModel = new MainViewModel(_aggregator, settingsStore, hookInstaller, windowActivator, autoStart, settings);
        _mainWindow = new MainWindow(_viewModel, settingsStore);
        _trayIcon = new TrayIconService();

        _viewModel.HideToTrayRequested += () => _mainWindow.Hide();
        _viewModel.CollapseModeChanged += () =>
        {
            _trayIcon.UpdateSnapshot(_aggregator.LatestSnapshot, _viewModel.IsCollapsed, _viewModel.AlwaysOnTop);
        };

        _trayIcon.ShowRequested += ShowMainWindow;
        _trayIcon.ToggleCollapseRequested += () => Dispatcher.Invoke(() =>
        {
            _viewModel.IsCollapsed = !_viewModel.IsCollapsed;
            ShowMainWindow();
        });
        _trayIcon.ToggleAlwaysOnTopRequested += () => Dispatcher.Invoke(() =>
        {
            _viewModel.AlwaysOnTop = !_viewModel.AlwaysOnTop;
            _trayIcon.UpdateSnapshot(_aggregator.LatestSnapshot, _viewModel.IsCollapsed, _viewModel.AlwaysOnTop);
        });
        _trayIcon.RefreshRequested += () => _aggregator.RefreshNow();
        _trayIcon.MarkAllViewedRequested += () => _aggregator.MarkAllPendingViewed();
        _trayIcon.ExitRequested += () => Dispatcher.Invoke(Shutdown);

        _aggregator.SnapshotUpdated += (_, snapshot) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _viewModel.ApplySnapshot(snapshot);
                _trayIcon.UpdateSnapshot(snapshot, _viewModel.IsCollapsed, _viewModel.AlwaysOnTop);
            });
        };

        _mainWindow.Show();
        _aggregator.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateListenerCts?.Cancel();
        _aggregator?.Dispose();
        _trayIcon?.Dispose();
        _activateEvent?.Dispose();

        if (_singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { /* ignore */ }
            _singleInstanceMutex.Dispose();
        }

        base.OnExit(e);
    }

    private void ShowMainWindow()
    {
        Dispatcher.Invoke(() =>
        {
            if (_mainWindow is null)
            {
                return;
            }

            if (!_mainWindow.IsVisible)
            {
                _mainWindow.Show();
            }

            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }

            _mainWindow.EnsureWithinWorkingArea();
            _mainWindow.Activate();
        });
    }

    private void StartActivationListener()
    {
        _activateListenerCts = new CancellationTokenSource();
        var token = _activateListenerCts.Token;
        Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (_activateEvent is not null && _activateEvent.WaitOne(500))
                    {
                        ShowMainWindow();
                    }
                }
                catch
                {
                    break;
                }
            }
        }, token);
    }

    private static void TrySignalExistingInstance()
    {
        try
        {
            using var existing = EventWaitHandle.OpenExisting(ActivateEventName);
            existing.Set();
        }
        catch
        {
            // Ignore if existing instance is still starting up.
        }
    }
}

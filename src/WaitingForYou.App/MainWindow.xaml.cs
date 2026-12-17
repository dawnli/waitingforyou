using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WaitingForYou.App.ViewModels;
using WaitingForYou.Core.Storage;

namespace WaitingForYou.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly SettingsStore _settingsStore;
    private bool _hasInitializedPosition;
    private string? _pressedCardKey;

    public MainWindow(MainViewModel viewModel, SettingsStore settingsStore)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _settingsStore = settingsStore;
        DataContext = _viewModel;

        _viewModel.CollapseModeChanged += OnCollapseModeChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loaded += (_, _) =>
        {
            ApplySavedOrDefaultPosition();
            UpdateTaskListSizing();
            _hasInitializedPosition = true;
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.AutoResizeHeight)
            or nameof(MainViewModel.IsSettingsOpen)
            or nameof(MainViewModel.HasStatusMessage)
            or nameof(MainViewModel.IsCollapsed))
        {
            Dispatcher.BeginInvoke(UpdateTaskListSizing, System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void OnCollapseModeChanged()
    {
        if (!_hasInitializedPosition)
        {
            return;
        }

        // Wait for WPF layout pass to compute the new width/height before anchoring position.
        Dispatcher.BeginInvoke(() =>
        {
            ApplySavedOrDefaultPosition();
            UpdateTaskListSizing();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void UpdateTaskListSizing()
    {
        if (_viewModel.IsCollapsed)
        {
            return;
        }

        var workArea = GetCurrentMonitorWorkAreaDip();
        var topAnchor = double.IsNaN(Top) ? workArea.Top + 18.0 : Math.Max(workArea.Top, Top);

        // Reserve space for window drop-shadow margin, header, 3-tier summary strip, filter bar, footer,
        // and optionally the inline settings drawer or transient status toast.
        var chromeReserve = 196.0
            + (_viewModel.IsSettingsOpen ? 372.0 : 0.0)
            + (_viewModel.HasStatusMessage ? 38.0 : 0.0);

        var available = workArea.Bottom - topAnchor - chromeReserve;
        _viewModel.UpdateTaskListSizing(available);
    }

    private Rect GetCurrentMonitorWorkAreaDip()
    {
        try
        {
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget is not null)
            {
                var toDevice = source.CompositionTarget.TransformToDevice;
                var fromDevice = source.CompositionTarget.TransformFromDevice;

                var centerDip = new System.Windows.Point(
                    (double.IsNaN(Left) ? SystemParameters.WorkArea.Right - 200 : Left + Math.Max(ActualWidth, 372) / 2.0),
                    (double.IsNaN(Top) ? SystemParameters.WorkArea.Top + 100 : Top + 80));
                var centerPx = toDevice.Transform(centerDip);

                var screen = System.Windows.Forms.Screen.FromPoint(
                    new System.Drawing.Point((int)Math.Round(centerPx.X), (int)Math.Round(centerPx.Y)));
                var wa = screen.WorkingArea;
                var topLeft = fromDevice.Transform(new System.Windows.Point(wa.Left, wa.Top));
                var bottomRight = fromDevice.Transform(new System.Windows.Point(wa.Right, wa.Bottom));
                return new Rect(topLeft, bottomRight);
            }
        }
        catch
        {
            // Fall back to primary monitor WorkArea.
        }

        return SystemParameters.WorkArea;
    }

    private void ApplySavedOrDefaultPosition()
    {
        var settings = _viewModel.Settings;
        var workArea = SystemParameters.WorkArea;

        if (_viewModel.IsCollapsed)
        {
            if (settings.CapsuleLeft.HasValue && settings.CapsuleTop.HasValue)
            {
                Left = settings.CapsuleLeft.Value;
                Top = settings.CapsuleTop.Value;
            }
            else
            {
                var width = ActualWidth > 20 ? ActualWidth : 230;
                Left = workArea.Right - width - 16;
                Top = workArea.Top + 18;
            }
        }
        else
        {
            if (settings.WindowLeft.HasValue && settings.WindowTop.HasValue)
            {
                Left = settings.WindowLeft.Value;
                Top = settings.WindowTop.Value;
            }
            else
            {
                var width = ActualWidth > 20 ? ActualWidth : 396;
                Left = workArea.Right - width - 16;
                Top = workArea.Top + 18;
            }
        }

        EnsureWithinWorkingArea();
    }

    public void EnsureWithinWorkingArea()
    {
        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

        var w = ActualWidth > 20 ? ActualWidth : 240;
        var h = ActualHeight > 20 ? ActualHeight : 60;

        if (Left + w < virtualLeft + 40) Left = SystemParameters.WorkArea.Right - w - 16;
        if (Left > virtualRight - 40) Left = SystemParameters.WorkArea.Right - w - 16;
        if (Top + h < virtualTop + 30) Top = SystemParameters.WorkArea.Top + 18;
        if (Top > virtualBottom - 30) Top = SystemParameters.WorkArea.Top + 18;
    }

    private void SaveCurrentPosition()
    {
        var settings = _viewModel.Settings;
        if (_viewModel.IsCollapsed)
        {
            settings.CapsuleLeft = Left;
            settings.CapsuleTop = Top;
        }
        else
        {
            settings.WindowLeft = Left;
            settings.WindowTop = Top;
        }

        _settingsStore.Save(settings);
        UpdateTaskListSizing();
    }

    private void DragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _viewModel.IsCollapsed = !_viewModel.IsCollapsed;
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
                SaveCurrentPosition();
            }
            catch
            {
                // Ignore if mouse was released before DragMove started.
            }
        }
    }

    private void Capsule_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _viewModel.IsCollapsed = false;
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
                SaveCurrentPosition();
            }
            catch
            {
                // Ignore transient DragMove cancellation.
            }
        }
    }

    private void TaskCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && HasAncestorButton(source))
        {
            _pressedCardKey = null;
            return;
        }

        if (sender is FrameworkElement { DataContext: TaskCardViewModel card })
        {
            _pressedCardKey = card.Key;
            e.Handled = true;
        }
    }

    private void TaskCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var pressedKey = _pressedCardKey;
        _pressedCardKey = null;

        if (e.OriginalSource is DependencyObject source && HasAncestorButton(source))
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: TaskCardViewModel card } &&
            string.Equals(pressedKey, card.Key, StringComparison.OrdinalIgnoreCase))
        {
            _viewModel.FocusTaskCommand.Execute(card);
            e.Handled = true;
        }
    }

    private static bool HasAncestorButton(DependencyObject current)
    {
        var node = current;
        while (node is not null)
        {
            if (node is System.Windows.Controls.Primitives.ButtonBase)
            {
                return true;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return false;
    }
}

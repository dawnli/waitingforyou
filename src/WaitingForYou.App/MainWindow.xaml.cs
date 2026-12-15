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
        Loaded += (_, _) =>
        {
            ApplySavedOrDefaultPosition();
            _hasInitializedPosition = true;
        };
    }

    private void OnCollapseModeChanged()
    {
        if (!_hasInitializedPosition)
        {
            return;
        }

        // Wait for WPF layout pass to compute the new width/height before anchoring position.
        Dispatcher.BeginInvoke(ApplySavedOrDefaultPosition, System.Windows.Threading.DispatcherPriority.Loaded);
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

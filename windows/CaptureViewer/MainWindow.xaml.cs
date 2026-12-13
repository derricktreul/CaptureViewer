using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CaptureViewer.Models;
using CaptureViewer.Services;

namespace CaptureViewer;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly CaptureManager _manager;
    private readonly DispatcherTimer _idleTimer;

    private bool _isFullscreen;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private ResizeMode _savedResizeMode;
    private Point _lastMousePosition;
    private bool _controlsVisible = true;

    public MainWindow()
    {
        InitializeComponent();

        _manager = new CaptureManager(Dispatcher);
        DataContext = _manager;
        _manager.PropertyChanged += Manager_PropertyChanged;
        _manager.LiveMetrics.PropertyChanged += LiveMetrics_PropertyChanged;

        _idleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2.5)
        };
        _idleTimer.Tick += (_, _) => HideControlsIfAllowed();

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;

        UpdateDynamicUiState();
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        int useDark = 1;
        if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
        {
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref useDark, sizeof(int));
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await _manager.InitializeAsync();
        UpdateDynamicUiState();
        ResetIdleTimer();
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        _idleTimer.Stop();
        _manager.PropertyChanged -= Manager_PropertyChanged;
        _manager.LiveMetrics.PropertyChanged -= LiveMetrics_PropertyChanged;
        _manager.Dispose();
        Application.Current.Shutdown();
    }

    private void Manager_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CaptureManager.IsCapturing):
            case nameof(CaptureManager.ShowEmptyState):
            case nameof(CaptureManager.SelectedAudioInput):
            case nameof(CaptureManager.IsMuted):
            case nameof(CaptureManager.HasAudioError):
            case nameof(CaptureManager.AudioStatusMessage):
                UpdateDynamicUiState();
                break;

            case nameof(CaptureManager.LeftLevel):
            case nameof(CaptureManager.RightLevel):
                UpdateMeterWidths();
                break;
        }
    }

    private void LiveMetrics_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        LiveMetricsText.Visibility = _manager.LiveMetrics.HasMetrics
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateDynamicUiState()
    {
        EmptyStatePanel.Visibility = _manager.ShowEmptyState
            ? Visibility.Visible
            : Visibility.Collapsed;

        bool hasAudioInput = _manager.SelectedAudioInput is not null && !_manager.SelectedAudioInput.IsNone;
        AudioChannelsSection.Visibility = hasAudioInput
            ? Visibility.Visible
            : Visibility.Collapsed;

        LiveMetricsText.Visibility = _manager.LiveMetrics.HasMetrics
            ? Visibility.Visible
            : Visibility.Collapsed;

        SpeakerUnmutedIcon.Visibility = _manager.IsMuted ? Visibility.Collapsed : Visibility.Visible;
        SpeakerMutedIcon.Visibility = _manager.IsMuted ? Visibility.Visible : Visibility.Collapsed;
        AudioStatusText.Visibility = _manager.HasAudioError ? Visibility.Visible : Visibility.Collapsed;

        UpdateMeterWidths();
    }

    private void UpdateMeterWidths()
    {
        double leftTrackWidth = LeftMeterTrack.ActualWidth;
        if (leftTrackWidth > 0)
        {
            LeftMeterFill.Width = leftTrackWidth * Math.Clamp(_manager.LeftLevel, 0.0, 1.0);
        }

        double rightTrackWidth = RightMeterTrack.ActualWidth;
        if (rightTrackWidth > 0)
        {
            RightMeterFill.Width = rightTrackWidth * Math.Clamp(_manager.RightLevel, 0.0, 1.0);
        }
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _manager.ToggleMute();
        ResetIdleTimer();
    }

    private void FitFillButton_Click(object sender, RoutedEventArgs e)
    {
        _manager.ToggleFillScreen();
        ResetIdleTimer();
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullscreen();
        ResetIdleTimer();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await _manager.RefreshDevicesAsync();
        ResetIdleTimer();
    }

    private void PinControlsButton_Changed(object sender, RoutedEventArgs e)
    {
        if (PinControlsButton.IsChecked == true)
        {
            ShowControls();
        }
        else
        {
            ResetIdleTimer();
        }
    }

    private void SettingsToggleButton_Changed(object sender, RoutedEventArgs e)
    {
        bool open = SettingsToggleButton.IsChecked == true;
        SettingsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        OverlayDismissBackdrop.Visibility = open ? Visibility.Visible : Visibility.Collapsed;

        if (!open)
        {
            AudioHelpButton.IsChecked = false;
            AudioHelpPanel.Visibility = Visibility.Collapsed;
            ResetIdleTimer();
        }
        else
        {
            ShowControls();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateMeterWidths);
        }
    }

    private void AudioHelpButton_Changed(object sender, RoutedEventArgs e)
    {
        AudioHelpPanel.Visibility = AudioHelpButton.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OverlayDismissBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        SettingsToggleButton.IsChecked = false;
    }

    private void VideoSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleFullscreen();
        }

        ResetIdleTimer();
    }

    private async void Window_KeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;

        if (e.Key == Key.F11 || (ctrl && e.Key == Key.F))
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (SettingsToggleButton.IsChecked == true)
            {
                SettingsToggleButton.IsChecked = false;
                e.Handled = true;
                return;
            }

            if (_isFullscreen)
            {
                ExitFullscreen();
                e.Handled = true;
                return;
            }
        }

        if (ctrl && e.Key == Key.M)
        {
            _manager.ToggleMute();
            ShowControls();
            ResetIdleTimer();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.H && !ctrl)
        {
            PinControlsButton.IsChecked = !(PinControlsButton.IsChecked == true);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F5 || (ctrl && e.Key == Key.R))
        {
            await _manager.RefreshDevicesAsync();
            e.Handled = true;
        }
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        Point pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _lastMousePosition.X) < 1.5 &&
            Math.Abs(pos.Y - _lastMousePosition.Y) < 1.5)
        {
            return;
        }

        _lastMousePosition = pos;
        ShowControls();
        ResetIdleTimer();
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        HideControlsIfAllowed();
    }

    private void ToggleFullscreen()
    {
        if (_isFullscreen)
        {
            ExitFullscreen();
        }
        else
        {
            EnterFullscreen();
        }
    }

    private void EnterFullscreen()
    {
        if (_isFullscreen)
        {
            return;
        }

        _savedWindowStyle = WindowStyle;
        _savedWindowState = WindowState;
        _savedResizeMode = ResizeMode;

        _isFullscreen = true;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
        }
        WindowState = WindowState.Maximized;
    }

    private void ExitFullscreen()
    {
        if (!_isFullscreen)
        {
            return;
        }

        _isFullscreen = false;
        WindowStyle = _savedWindowStyle;
        ResizeMode = _savedResizeMode;
        WindowState = _savedWindowState;
    }

    private void ResetIdleTimer()
    {
        _idleTimer.Stop();
        if (ShouldKeepControlsVisible())
        {
            return;
        }

        _idleTimer.Start();
    }

    private bool ShouldKeepControlsVisible() =>
        PinControlsButton.IsChecked == true ||
        SettingsToggleButton.IsChecked == true;

    private void ShowControls()
    {
        Cursor = Cursors.Arrow;
        if (_controlsVisible)
        {
            return;
        }

        _controlsVisible = true;
        ControlPill.IsHitTestVisible = true;
        AnimateOpacity(ControlPill, 1.0, 150);
    }

    private void HideControlsIfAllowed()
    {
        _idleTimer.Stop();
        if (ShouldKeepControlsVisible())
        {
            ShowControls();
            return;
        }

        if (ControlPill.IsMouseOver)
        {
            _idleTimer.Start();
            return;
        }

        _controlsVisible = false;
        ControlPill.IsHitTestVisible = false;
        AnimateOpacity(ControlPill, 0.0, 220);
        if (IsMouseOver)
        {
            Cursor = Cursors.None;
        }
    }

    private static void AnimateOpacity(UIElement element, double target, int durationMs)
    {
        var anim = new DoubleAnimation
        {
            To = target,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        element.BeginAnimation(OpacityProperty, anim);
    }
}

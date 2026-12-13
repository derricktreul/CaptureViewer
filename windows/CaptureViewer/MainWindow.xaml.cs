using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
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

        ControlPillPopup.CustomPopupPlacementCallback = PlaceControlPillPopup;
        SettingsPopup.CustomPopupPlacementCallback = PlaceSettingsPopup;

        VideoHost.SurfaceReady += VideoHost_SurfaceReady;
        VideoHost.SurfaceResized += VideoHost_SurfaceResized;
        VideoHost.VideoMouseMove += VideoHost_VideoMouseMove;
        VideoHost.VideoClick += VideoHost_VideoClick;
        VideoHost.VideoDoubleClick += VideoHost_VideoDoubleClick;

        _idleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2.5)
        };
        _idleTimer.Tick += (_, _) => HideControlsIfAllowed();

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        LocationChanged += (_, _) => RepositionOpenPopups();
        SizeChanged += (_, _) => RepositionOpenPopups();
        StateChanged += MainWindow_StateChanged;
        Activated += MainWindow_Activated;
        Deactivated += MainWindow_Deactivated;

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
        ShowControls();
        await _manager.InitializeAsync();
        UpdateDynamicUiState();
        ResetIdleTimer();
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        _idleTimer.Stop();
        VideoHost.HideCursor = false;
        Cursor = Cursors.Arrow;
        ControlPillPopup.IsOpen = false;
        SettingsPopup.IsOpen = false;

        VideoHost.SurfaceReady -= VideoHost_SurfaceReady;
        VideoHost.SurfaceResized -= VideoHost_SurfaceResized;
        VideoHost.VideoMouseMove -= VideoHost_VideoMouseMove;
        VideoHost.VideoClick -= VideoHost_VideoClick;
        VideoHost.VideoDoubleClick -= VideoHost_VideoDoubleClick;

        _manager.PropertyChanged -= Manager_PropertyChanged;
        _manager.LiveMetrics.PropertyChanged -= LiveMetrics_PropertyChanged;
        _manager.Dispose();
        Application.Current.Shutdown();
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            _idleTimer.Stop();
            ControlPillPopup.IsOpen = false;
            SettingsToggleButton.IsChecked = false;
            return;
        }

        if (IsActive && _controlsVisible)
        {
            ControlPillPopup.IsOpen = true;
            RepositionOpenPopups();
        }
    }

    private void MainWindow_Activated(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized)
        {
            ShowControls();
            ResetIdleTimer();
        }
    }

    private void MainWindow_Deactivated(object? sender, EventArgs e)
    {
        _idleTimer.Stop();
        VideoHost.HideCursor = false;
        Cursor = Cursors.Arrow;
        SettingsToggleButton.IsChecked = false;
        ControlPillPopup.IsOpen = false;
    }

    private CustomPopupPlacement[] PlaceControlPillPopup(Size popupSize, Size targetSize, Point offset)
    {
        double scaleY = VisualTreeHelper.GetDpi(this).DpiScaleY;
        double bottomOffset = 12.0 * scaleY; // Border has 12 DIP bottom margin inside popup
        double x = (targetSize.Width - popupSize.Width) / 2.0;
        double y = Math.Max(0, targetSize.Height - popupSize.Height - bottomOffset);
        return new[] { new CustomPopupPlacement(new Point(x, y), PopupPrimaryAxis.Horizontal) };
    }

    private CustomPopupPlacement[] PlaceSettingsPopup(Size popupSize, Size targetSize, Point offset)
    {
        double scaleY = VisualTreeHelper.GetDpi(this).DpiScaleY;
        double bottomOffset = 70.0 * scaleY;
        double x = (targetSize.Width - popupSize.Width) / 2.0;
        double y = Math.Max(0, targetSize.Height - popupSize.Height - bottomOffset);
        return new[] { new CustomPopupPlacement(new Point(x, y), PopupPrimaryAxis.Vertical) };
    }

    private void RepositionOpenPopups()
    {
        if (ControlPillPopup.IsOpen)
        {
            ControlPillPopup.HorizontalOffset = 0.01;
            ControlPillPopup.HorizontalOffset = 0;
        }

        if (SettingsPopup.IsOpen)
        {
            SettingsPopup.HorizontalOffset = 0.01;
            SettingsPopup.HorizontalOffset = 0;
        }
    }

    private void VideoHost_SurfaceReady(IntPtr hwnd, uint width, uint height)
    {
        _manager.AttachVideoWindow(hwnd, width, height);
    }

    private void VideoHost_SurfaceResized(uint width, uint height)
    {
        _manager.ResizeVideoWindow(width, height);
        RepositionOpenPopups();
    }

    private void VideoHost_VideoMouseMove()
    {
        ShowControls();
        ResetIdleTimer();
    }

    private void VideoHost_VideoClick()
    {
        if (SettingsToggleButton.IsChecked == true)
        {
            SettingsToggleButton.IsChecked = false;
        }

        ShowControls();
        ResetIdleTimer();
    }

    private void VideoHost_VideoDoubleClick()
    {
        ToggleFullscreen();
        ShowControls();
        ResetIdleTimer();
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
        RepositionOpenPopups();
    }

    private void UpdateDynamicUiState()
    {
        VideoHost.Visibility = _manager.IsCapturing ? Visibility.Visible : Visibility.Collapsed;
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
        SettingsPopup.IsOpen = open;
        OverlayDismissBackdrop.Visibility = open && !_manager.IsCapturing ? Visibility.Visible : Visibility.Collapsed;

        if (!open)
        {
            AudioHelpButton.IsChecked = false;
            AudioHelpPanel.Visibility = Visibility.Collapsed;
            ResetIdleTimer();
        }
        else
        {
            ShowControls();
            RepositionOpenPopups();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateMeterWidths);
        }
    }

    private void AudioHelpButton_Changed(object sender, RoutedEventArgs e)
    {
        AudioHelpPanel.Visibility = AudioHelpButton.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RepositionOpenPopups);
    }

    private void OverlayDismissBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        SettingsToggleButton.IsChecked = false;
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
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
        if (VideoHost.IsCursorOverVideo())
        {
            return;
        }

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
        VideoHost.HideCursor = false;

        if (!_controlsVisible || (!ControlPillPopup.IsOpen && WindowState != WindowState.Minimized && IsActive))
        {
            _controlsVisible = true;
            if (WindowState != WindowState.Minimized && IsActive)
            {
                ControlPillPopup.IsOpen = true;
                RepositionOpenPopups();
            }
        }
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
        ControlPillPopup.IsOpen = false;
        if (IsMouseOver || VideoHost.IsCursorOverVideo())
        {
            Cursor = Cursors.None;
            VideoHost.HideCursor = true;
        }
    }
}

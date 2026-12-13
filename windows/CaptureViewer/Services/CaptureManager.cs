using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Threading;
using CaptureViewer.Models;

namespace CaptureViewer.Services;

/// <summary>
/// Central coordinator binding Media Foundation + D3D11 SwapChain video capture, WASAPI audio passthrough,
/// device hot-plugging, and persisted user settings to the WPF UI.
/// </summary>
public sealed class CaptureManager : ObservableObject, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly SettingsStore _settingsStore = new();
    private readonly CaptureSettingsData _settings;
    private readonly DisplaySleepGuard _sleepGuard = new();
    private readonly D3D11VideoRenderer _renderer = new();
    private readonly VideoCaptureEngine _videoEngine;
    private readonly AudioPassthroughEngine _audioEngine = new();

    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _deviceDebounceTimer;

    private uint _pendingWidth;
    private uint _pendingHeight;
    private double _pendingFps;
    private string _pendingFormat = string.Empty;
    private long _lastMetricsUpdateTick;
    private int _metricsScheduled;
    private bool _isInitializing = true;

    private VideoDeviceOption? _selectedVideoDevice;
    private VideoFormatOption? _selectedVideoFormat;
    private AudioDeviceOption? _selectedAudioInput;
    private ChannelPairOption? _selectedChannelPair;
    private AudioDeviceOption? _selectedAudioOutput;

    private float _volume;
    private bool _isMuted;
    private int _audioDelayMs;
    private bool _fillScreen;
    private bool _isCapturing;
    private string _statusMessage = "Scanning capture devices...";
    private string _audioStatusMessage = string.Empty;
    private double _leftLevel;
    private double _rightLevel;

    public ObservableCollection<VideoDeviceOption> VideoDevices { get; } = new();
    public ObservableCollection<VideoFormatOption> VideoFormats { get; } = new();
    public ObservableCollection<AudioDeviceOption> AudioInputs { get; } = new();
    public ObservableCollection<ChannelPairOption> ChannelPairs { get; } = new();
    public ObservableCollection<AudioDeviceOption> AudioOutputs { get; } = new();

    public CaptureLiveMetrics LiveMetrics { get; } = new();

    public CaptureManager(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _settings = _settingsStore.Load();
        _videoEngine = new VideoCaptureEngine(_renderer);

        _volume = _settings.Volume;
        _isMuted = _settings.IsMuted;
        _audioDelayMs = _settings.AudioDelayMs;
        _fillScreen = _settings.FillScreen;
        _renderer.SetFillScreen(_fillScreen);

        VideoFormats.Add(VideoFormatOption.Auto);
        _selectedVideoFormat = VideoFormatOption.Auto;

        _meterTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _meterTimer.Tick += (_, _) => UpdateAudioLevels();
        _meterTimer.Start();

        _deviceDebounceTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(350)
        };
        _deviceDebounceTimer.Tick += async (_, _) =>
        {
            _deviceDebounceTimer.Stop();
            await RefreshDevicesAsync();
        };

        _videoEngine.FrameRendered += OnVideoFrameRendered;
        _videoEngine.DevicesChanged += ScheduleDeviceRefresh;
        _videoEngine.StreamError += OnVideoStreamError;
        _audioEngine.DevicesChanged += ScheduleDeviceRefresh;
        _audioEngine.DefaultOutputChanged += OnDefaultOutputChanged;
        _audioEngine.AudioError += OnAudioError;
    }

    public VideoDeviceOption? SelectedVideoDevice
    {
        get => _selectedVideoDevice;
        set
        {
            if (SetProperty(ref _selectedVideoDevice, value) && !_isInitializing)
            {
                _settings.SelectedVideoDeviceId = value?.Id;
                _settingsStore.Save(_settings);
                _ = StartSelectedVideoAsync();
            }
        }
    }

    public VideoFormatOption? SelectedVideoFormat
    {
        get => _selectedVideoFormat;
        set
        {
            if (SetProperty(ref _selectedVideoFormat, value) && !_isInitializing && value is not null)
            {
                _settings.SelectedVideoFormatId = value.Id;
                _settingsStore.Save(_settings);
                _ = StartSelectedVideoAsync();
            }
        }
    }

    public AudioDeviceOption? SelectedAudioInput
    {
        get => _selectedAudioInput;
        set
        {
            if (SetProperty(ref _selectedAudioInput, value) && !_isInitializing)
            {
                _settings.SelectedAudioInputId = value?.Id;
                _settingsStore.Save(_settings);
                RebuildChannelPairsForSelectedInput();
                RestartAudioPassthrough();
            }
        }
    }

    public ChannelPairOption? SelectedChannelPair
    {
        get => _selectedChannelPair;
        set
        {
            if (SetProperty(ref _selectedChannelPair, value) && !_isInitializing && value is not null)
            {
                if (_selectedAudioInput is not null && !_selectedAudioInput.IsNone)
                {
                    _settings.ChannelPairByDevice[_selectedAudioInput.Id] = value.Key;
                    _settingsStore.Save(_settings);
                }

                _audioEngine.SetChannelPair(value.LeftChannel, value.RightChannel);
            }
        }
    }

    public AudioDeviceOption? SelectedAudioOutput
    {
        get => _selectedAudioOutput;
        set
        {
            if (SetProperty(ref _selectedAudioOutput, value) && !_isInitializing)
            {
                _settings.SelectedAudioOutputId = value?.Id;
                _settingsStore.Save(_settings);
                RestartAudioPassthrough();
            }
        }
    }

    public float Volume
    {
        get => _volume;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1f);
            if (SetProperty(ref _volume, clamped))
            {
                _audioEngine.SetGain(clamped, _isMuted);
                _settings.Volume = clamped;
                _settingsStore.Save(_settings);
            }
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value))
            {
                _audioEngine.SetGain(_volume, value);
                _settings.IsMuted = value;
                _settingsStore.Save(_settings);
            }
        }
    }

    public int AudioDelayMs
    {
        get => _audioDelayMs;
        set
        {
            int clamped = Math.Clamp(value, 0, 250);
            if (SetProperty(ref _audioDelayMs, clamped))
            {
                _audioEngine.SetDelayMs(clamped);
                _settings.AudioDelayMs = clamped;
                _settingsStore.Save(_settings);
            }
        }
    }

    public bool FillScreen
    {
        get => _fillScreen;
        set
        {
            if (SetProperty(ref _fillScreen, value))
            {
                _renderer.SetFillScreen(value);
                _settings.FillScreen = value;
                _settingsStore.Save(_settings);
                OnPropertyChanged(nameof(VideoStretch));
                OnPropertyChanged(nameof(FitFillLabel));
            }
        }
    }

    public Stretch VideoStretch => FillScreen ? Stretch.UniformToFill : Stretch.Uniform;

    public string FitFillLabel => FillScreen ? "Fill" : "Fit";

    public bool IsCapturing
    {
        get => _isCapturing;
        private set
        {
            if (SetProperty(ref _isCapturing, value))
            {
                _sleepGuard.SetActive(value);
                OnPropertyChanged(nameof(ShowEmptyState));
            }
        }
    }

    public bool ShowEmptyState => !IsCapturing;

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string AudioStatusMessage
    {
        get => _audioStatusMessage;
        private set
        {
            if (SetProperty(ref _audioStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasAudioError));
            }
        }
    }

    public bool HasAudioError => !string.IsNullOrWhiteSpace(AudioStatusMessage);

    public double LeftLevel
    {
        get => _leftLevel;
        private set => SetProperty(ref _leftLevel, value);
    }

    public double RightLevel
    {
        get => _rightLevel;
        private set => SetProperty(ref _rightLevel, value);
    }

    public bool HasMultipleChannelPairs => ChannelPairs.Count > 1;

    public void AttachVideoWindow(IntPtr hwnd, uint width, uint height)
    {
        _renderer.AttachWindow(hwnd, width, height);
    }

    public void ResizeVideoWindow(uint width, uint height)
    {
        _renderer.Resize(width, height);
    }

    public async Task InitializeAsync()
    {
        _isInitializing = true;
        try
        {
            await RefreshDevicesAsync();
        }
        finally
        {
            _isInitializing = false;
        }

        await StartSelectedVideoAsync();
        RestartAudioPassthrough();
    }

    public async Task RefreshDevicesAsync()
    {
        IReadOnlyList<VideoDeviceOption> newVideos = await _videoEngine.EnumerateDevicesAsync();
        (IReadOnlyList<AudioDeviceOption> newInputs, IReadOnlyList<AudioDeviceOption> newOutputs) = _audioEngine.EnumerateDevices();

        bool wasInitializing = _isInitializing;
        _isInitializing = true;

        string? previousVideoId = _selectedVideoDevice?.Id ?? _settings.SelectedVideoDeviceId;
        string? previousInputId = _selectedAudioInput?.Id ?? _settings.SelectedAudioInputId;
        string? previousOutputId = _selectedAudioOutput?.Id ?? _settings.SelectedAudioOutputId;

        try
        {
            ReplaceCollection(VideoDevices, newVideos);
            ReplaceCollection(AudioInputs, newInputs);
            ReplaceCollection(AudioOutputs, newOutputs);

            VideoDeviceOption? nextVideo = VideoDevices.FirstOrDefault(d => d.Id == previousVideoId)
                ?? VideoDevices.FirstOrDefault();
            SetProperty(ref _selectedVideoDevice, nextVideo, nameof(SelectedVideoDevice));

            AudioDeviceOption nextInput = AudioInputs.FirstOrDefault(d => d.Id == previousInputId)
                ?? AudioInputs.FirstOrDefault(d => !d.IsNone)
                ?? AudioDeviceOption.None;
            SetProperty(ref _selectedAudioInput, nextInput, nameof(SelectedAudioInput));

            AudioDeviceOption nextOutput = AudioOutputs.FirstOrDefault(d => d.Id == previousOutputId)
                ?? AudioDeviceOption.SystemDefault;
            SetProperty(ref _selectedAudioOutput, nextOutput, nameof(SelectedAudioOutput));

            RebuildChannelPairsForSelectedInput();
        }
        finally
        {
            _isInitializing = wasInitializing;
        }

        if (!_isInitializing)
        {
            if (SelectedVideoDevice is null || (previousVideoId != SelectedVideoDevice.Id) || !IsCapturing)
            {
                await StartSelectedVideoAsync();
            }

            RestartAudioPassthrough();
        }
    }

    public void ToggleMute() => IsMuted = !IsMuted;

    public void ToggleFillScreen() => FillScreen = !FillScreen;

    private async Task StartSelectedVideoAsync()
    {
        if (SelectedVideoDevice is null)
        {
            await _videoEngine.StopAsync();
            IsCapturing = false;
            _renderer.ClearFrame();
            LiveMetrics.Reset();
            StatusMessage = "No capture device detected.\nConnect a capture card and click Refresh.";
            return;
        }

        StatusMessage = $"Starting {SelectedVideoDevice.Name}...";
        string? requestedFormatId = SelectedVideoFormat?.Id ?? _settings.SelectedVideoFormatId ?? VideoFormatOption.AutoId;

        (IReadOnlyList<VideoFormatOption> formats, string? error) =
            await _videoEngine.StartAsync(SelectedVideoDevice.Id, requestedFormatId);

        bool wasInitializing = _isInitializing;
        _isInitializing = true;
        try
        {
            ReplaceCollection(VideoFormats, formats);
            VideoFormatOption chosen = VideoFormats.FirstOrDefault(f => f.Id == requestedFormatId)
                ?? VideoFormats.First();
            SetProperty(ref _selectedVideoFormat, chosen, nameof(SelectedVideoFormat));
        }
        finally
        {
            _isInitializing = wasInitializing;
        }

        if (error is not null)
        {
            IsCapturing = false;
            _renderer.ClearFrame();
            LiveMetrics.Reset();
            StatusMessage = error;
        }
        else
        {
            IsCapturing = true;
            StatusMessage = string.Empty;
        }
    }

    private void RebuildChannelPairsForSelectedInput()
    {
        int channels = _selectedAudioInput?.ChannelCount ?? 0;
        IReadOnlyList<ChannelPairOption> pairs = channels > 0
            ? AudioPassthroughEngine.BuildChannelPairs(channels)
            : Array.Empty<ChannelPairOption>();

        ReplaceCollection(ChannelPairs, pairs);
        OnPropertyChanged(nameof(HasMultipleChannelPairs));

        ChannelPairOption? target = null;
        if (_selectedAudioInput is not null &&
            !_selectedAudioInput.IsNone &&
            _settings.ChannelPairByDevice.TryGetValue(_selectedAudioInput.Id, out string? savedKey))
        {
            target = ChannelPairs.FirstOrDefault(p => p.Key == savedKey);
        }

        target ??= ChannelPairs.FirstOrDefault();
        SetProperty(ref _selectedChannelPair, target, nameof(SelectedChannelPair));
    }

    private void RestartAudioPassthrough()
    {
        AudioStatusMessage = string.Empty;

        if (_selectedAudioInput is null || _selectedAudioInput.IsNone)
        {
            _audioEngine.Stop();
            LeftLevel = 0;
            RightLevel = 0;
            return;
        }

        int leftCh = _selectedChannelPair?.LeftChannel ?? 0;
        int rightCh = _selectedChannelPair?.RightChannel ?? 1;

        try
        {
            _audioEngine.Start(
                _selectedAudioInput.Id,
                leftCh,
                rightCh,
                _selectedAudioOutput?.Id,
                _volume,
                _isMuted,
                _audioDelayMs);
        }
        catch (Exception ex)
        {
            _audioEngine.Stop();
            AudioStatusMessage = $"Audio unavailable: {ex.Message}";
        }
    }

    private void OnDefaultOutputChanged()
    {
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (_selectedAudioOutput is null || _selectedAudioOutput.IsSystemDefault)
            {
                RestartAudioPassthrough();
            }
        });
    }

    private void OnAudioError(string message)
    {
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            AudioStatusMessage = message;
        });
    }

    private void OnVideoStreamError(string message)
    {
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            IsCapturing = false;
            _renderer.ClearFrame();
            LiveMetrics.Reset();
            StatusMessage = message;
        });
    }

    private void ScheduleDeviceRefresh()
    {
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _deviceDebounceTimer.Stop();
            _deviceDebounceTimer.Start();
        });
    }

    private void OnVideoFrameRendered(uint width, uint height, double fps, string formatName)
    {
        long now = Environment.TickCount64;
        bool dimsChanged = Volatile.Read(ref _pendingWidth) != width || Volatile.Read(ref _pendingHeight) != height;
        if (!dimsChanged && now - Volatile.Read(ref _lastMetricsUpdateTick) < 100)
        {
            return;
        }

        Volatile.Write(ref _lastMetricsUpdateTick, now);
        Volatile.Write(ref _pendingWidth, width);
        Volatile.Write(ref _pendingHeight, height);
        Volatile.Write(ref _pendingFps, fps);
        _pendingFormat = formatName;

        if (Interlocked.Exchange(ref _metricsScheduled, 1) == 0)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Background, PublishLiveMetrics);
        }
    }

    private void PublishLiveMetrics()
    {
        Interlocked.Exchange(ref _metricsScheduled, 0);
        LiveMetrics.Width = Volatile.Read(ref _pendingWidth);
        LiveMetrics.Height = Volatile.Read(ref _pendingHeight);
        LiveMetrics.Fps = Volatile.Read(ref _pendingFps);
        LiveMetrics.Format = _pendingFormat;
    }

    private void UpdateAudioLevels()
    {
        if (_selectedAudioInput is null || _selectedAudioInput.IsNone)
        {
            LeftLevel = 0;
            RightLevel = 0;
            return;
        }

        (double left, double right) = _audioEngine.ReadLevels();
        LeftLevel = left;
        RightLevel = right;
    }

    private static void ReplaceCollection<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        target.Clear();
        foreach (T item in source)
        {
            target.Add(item);
        }
    }

    public void Dispose()
    {
        _meterTimer.Stop();
        _deviceDebounceTimer.Stop();
        _videoEngine.FrameRendered -= OnVideoFrameRendered;
        _videoEngine.DevicesChanged -= ScheduleDeviceRefresh;
        _videoEngine.StreamError -= OnVideoStreamError;
        _audioEngine.DevicesChanged -= ScheduleDeviceRefresh;
        _audioEngine.DefaultOutputChanged -= OnDefaultOutputChanged;
        _audioEngine.AudioError -= OnAudioError;
        _audioEngine.Dispose();
        _videoEngine.Dispose();
        _renderer.Dispose();
        _sleepGuard.Dispose();
    }
}

using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CaptureViewer.Models;

namespace CaptureViewer.Services;

/// <summary>
/// Central coordinator binding Windows video capture, WASAPI audio passthrough,
/// device hot-plugging, and persisted user settings to the WPF UI.
/// </summary>
public sealed class CaptureManager : ObservableObject, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly SettingsStore _settingsStore = new();
    private readonly CaptureSettingsData _settings;
    private readonly DisplaySleepGuard _sleepGuard = new();
    private readonly VideoCaptureEngine _videoEngine = new();
    private readonly AudioPassthroughEngine _audioEngine = new();

    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _deviceDebounceTimer;
    private readonly object _frameLock = new();

    private byte[] _latestFrameBytes = Array.Empty<byte>();
    private int _latestFrameWidth;
    private int _latestFrameHeight;
    private double _latestFps;
    private string _latestFormat = string.Empty;
    private bool _hasPendingFrame;
    private int _renderScheduled;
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
    private double _leftLevel;
    private double _rightLevel;
    private WriteableBitmap? _videoBitmap;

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

        _volume = _settings.Volume;
        _isMuted = _settings.IsMuted;
        _audioDelayMs = _settings.AudioDelayMs;
        _fillScreen = _settings.FillScreen;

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

        _videoEngine.FrameReady += OnVideoFrameReady;
        _videoEngine.DevicesChanged += ScheduleDeviceRefresh;
        _audioEngine.DevicesChanged += ScheduleDeviceRefresh;
        _audioEngine.DefaultOutputChanged += OnDefaultOutputChanged;
    }

    public WriteableBitmap? VideoBitmap
    {
        get => _videoBitmap;
        private set => SetProperty(ref _videoBitmap, value);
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
            VideoBitmap = null;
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
        catch
        {
            _audioEngine.Stop();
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

    private void ScheduleDeviceRefresh()
    {
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _deviceDebounceTimer.Stop();
            _deviceDebounceTimer.Start();
        });
    }

    private void OnVideoFrameReady(byte[] bgraBytes, int width, int height, double fps, string formatName)
    {
        int byteCount = width * height * 4;
        lock (_frameLock)
        {
            if (_latestFrameBytes.Length < byteCount)
            {
                _latestFrameBytes = new byte[byteCount];
            }

            Buffer.BlockCopy(bgraBytes, 0, _latestFrameBytes, 0, byteCount);
            _latestFrameWidth = width;
            _latestFrameHeight = height;
            _latestFps = fps;
            _latestFormat = formatName;
            _hasPendingFrame = true;
        }

        if (Interlocked.Exchange(ref _renderScheduled, 1) == 0)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render, RenderLatestFrame);
        }
    }

    private void RenderLatestFrame()
    {
        Interlocked.Exchange(ref _renderScheduled, 0);

        int width;
        int height;
        double fps;
        string formatName;
        int byteCount;

        lock (_frameLock)
        {
            if (!_hasPendingFrame)
            {
                return;
            }

            _hasPendingFrame = false;
            width = _latestFrameWidth;
            height = _latestFrameHeight;
            fps = _latestFps;
            formatName = _latestFormat;
            byteCount = width * height * 4;

            if (width <= 0 || height <= 0 || _latestFrameBytes.Length < byteCount)
            {
                return;
            }

            if (_videoBitmap is null ||
                _videoBitmap.PixelWidth != width ||
                _videoBitmap.PixelHeight != height)
            {
                VideoBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            }

            _videoBitmap!.WritePixels(
                new Int32Rect(0, 0, width, height),
                _latestFrameBytes,
                width * 4,
                0);
        }

        LiveMetrics.Width = (uint)width;
        LiveMetrics.Height = (uint)height;
        LiveMetrics.Fps = fps;
        LiveMetrics.Format = formatName;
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
        _videoEngine.FrameReady -= OnVideoFrameReady;
        _videoEngine.DevicesChanged -= ScheduleDeviceRefresh;
        _audioEngine.DevicesChanged -= ScheduleDeviceRefresh;
        _audioEngine.DefaultOutputChanged -= OnDefaultOutputChanged;
        _audioEngine.Dispose();
        _videoEngine.Dispose();
        _sleepGuard.Dispose();
    }
}

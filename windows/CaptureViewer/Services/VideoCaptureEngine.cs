using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using CaptureViewer.Models;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace CaptureViewer.Services;

/// <summary>
/// Low-latency Windows MediaCapture + MediaFrameReader video capture engine with USB hot-plugging
/// and hardware format control.
/// </summary>
public sealed class VideoCaptureEngine : IDisposable
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private DeviceWatcher? _watcher;

    private MediaCapture? _mediaCapture;
    private MediaFrameReader? _frameReader;
    private byte[] _pixelBuffer = Array.Empty<byte>();
    private string _activeSourceFormatName = string.Empty;

    private readonly Stopwatch _fpsWatch = Stopwatch.StartNew();
    private long _fpsFrameCount;
    private double _currentFps;

    public event Action? DevicesChanged;
    public event Action<byte[], int, int, double, string>? FrameReady;

    public VideoCaptureEngine()
    {
        StartDeviceWatcher();
    }

    public async Task<IReadOnlyList<VideoDeviceOption>> EnumerateDevicesAsync()
    {
        DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
        return devices
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new VideoDeviceOption(d.Id, d.Name))
            .ToList();
    }

    public async Task<(IReadOnlyList<VideoFormatOption> Formats, string? ErrorMessage)> StartAsync(
        string deviceId,
        string? requestedFormatId)
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync();

            var capture = await InitializeCaptureAsync(deviceId);
            _mediaCapture = capture;

            MediaFrameSource? frameSource = capture.FrameSources.Values
                .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
                ?? capture.FrameSources.Values.FirstOrDefault();

            if (frameSource is null)
            {
                await StopInternalAsync();
                return (new[] { VideoFormatOption.Auto }, "No color video stream was exposed by this capture device.");
            }

            List<(VideoFormatOption Option, MediaFrameFormat Native)> formatMap = BuildRankedFormats(frameSource);
            var options = new List<VideoFormatOption> { VideoFormatOption.Auto };
            options.AddRange(formatMap.Select(x => x.Option));

            MediaFrameFormat? chosenNative = SelectNativeFormat(formatMap, requestedFormatId);
            if (chosenNative is not null)
            {
                try
                {
                    await frameSource.SetFormatAsync(chosenNative);
                }
                catch
                {
                    // Continue with current stream format if driver rejects explicit SetFormatAsync.
                }

                _activeSourceFormatName = FriendlySubtype(chosenNative.Subtype);
            }
            else if (frameSource.CurrentFormat is not null)
            {
                _activeSourceFormatName = FriendlySubtype(frameSource.CurrentFormat.Subtype);
            }

            MediaFrameReader reader;
            try
            {
                reader = await capture.CreateFrameReaderAsync(frameSource, MediaEncodingSubtypes.Bgra8);
            }
            catch
            {
                reader = await capture.CreateFrameReaderAsync(frameSource);
            }

            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            reader.FrameArrived += OnFrameArrived;
            _frameReader = reader;

            _fpsFrameCount = 0;
            _currentFps = 0;
            _fpsWatch.Restart();

            MediaFrameReaderStartStatus status = await reader.StartAsync();
            if (status != MediaFrameReaderStartStatus.Success)
            {
                await StopInternalAsync();
                return (options, $"Unable to start video stream ({status}).");
            }

            return (options, null);
        }
        catch (UnauthorizedAccessException)
        {
            await StopInternalAsync();
            return (new[] { VideoFormatOption.Auto }, "Camera access is disabled in Windows Privacy & Security settings.");
        }
        catch (Exception ex)
        {
            await StopInternalAsync();
            return (new[] { VideoFormatOption.Auto }, $"Could not start video capture: {ex.Message}");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopInternalAsync()
    {
        if (_frameReader is not null)
        {
            _frameReader.FrameArrived -= OnFrameArrived;
            try { await _frameReader.StopAsync(); } catch { }
            try { _frameReader.Dispose(); } catch { }
            _frameReader = null;
        }

        if (_mediaCapture is not null)
        {
            try { _mediaCapture.Dispose(); } catch { }
            _mediaCapture = null;
        }

        _fpsFrameCount = 0;
        _currentFps = 0;
    }

    private static async Task<MediaCapture> InitializeCaptureAsync(string deviceId)
    {
        var exclusive = new MediaCaptureInitializationSettings
        {
            VideoDeviceId = deviceId,
            StreamingCaptureMode = StreamingCaptureMode.Video,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            SharingMode = MediaCaptureSharingMode.ExclusiveControl
        };

        var capture = new MediaCapture();
        try
        {
            await capture.InitializeAsync(exclusive);
            return capture;
        }
        catch
        {
            capture.Dispose();
        }

        // Fallback to shared mode if another process holds control over camera settings.
        var shared = new MediaCaptureInitializationSettings
        {
            VideoDeviceId = deviceId,
            StreamingCaptureMode = StreamingCaptureMode.Video,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            SharingMode = MediaCaptureSharingMode.SharedReadOnly
        };

        var sharedCapture = new MediaCapture();
        await sharedCapture.InitializeAsync(shared);
        return sharedCapture;
    }

    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        using MediaFrameReference? frame = sender.TryAcquireLatestFrame();
        SoftwareBitmap? rawBitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
        if (rawBitmap is null)
        {
            return;
        }

        SoftwareBitmap? converted = null;
        try
        {
            SoftwareBitmap sourceBitmap = rawBitmap;
            if (rawBitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8 ||
                rawBitmap.BitmapAlphaMode == BitmapAlphaMode.Premultiplied)
            {
                converted = SoftwareBitmap.Convert(rawBitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                sourceBitmap = converted;
            }

            int width = sourceBitmap.PixelWidth;
            int height = sourceBitmap.PixelHeight;
            int requiredBytes = width * height * 4;
            if (requiredBytes <= 0)
            {
                return;
            }

            if (_pixelBuffer.Length < requiredBytes)
            {
                _pixelBuffer = new byte[requiredBytes];
            }

            sourceBitmap.CopyToBuffer(_pixelBuffer.AsBuffer(0, requiredBytes));

            _fpsFrameCount++;
            double elapsed = _fpsWatch.Elapsed.TotalSeconds;
            if (elapsed >= 0.5)
            {
                _currentFps = _fpsFrameCount / elapsed;
                _fpsFrameCount = 0;
                _fpsWatch.Restart();
            }

            FrameReady?.Invoke(_pixelBuffer, width, height, _currentFps, _activeSourceFormatName);
        }
        catch
        {
            // Skip malformed or interrupted frames without crashing the capture reader.
        }
        finally
        {
            converted?.Dispose();
            rawBitmap.Dispose();
        }
    }

    private static List<(VideoFormatOption Option, MediaFrameFormat Native)> BuildRankedFormats(MediaFrameSource source)
    {
        var grouped = new Dictionary<(uint Width, uint Height, int RoundedFps), (int Rank, VideoFormatOption Option, MediaFrameFormat Native)>();

        foreach (MediaFrameFormat fmt in source.SupportedFormats)
        {
            if (fmt.VideoFormat is null || fmt.FrameRate is null || fmt.FrameRate.Denominator == 0)
            {
                continue;
            }

            uint w = fmt.VideoFormat.Width;
            uint h = fmt.VideoFormat.Height;
            if (w == 0 || h == 0)
            {
                continue;
            }

            double fps = (double)fmt.FrameRate.Numerator / fmt.FrameRate.Denominator;
            if (fps <= 0)
            {
                continue;
            }

            int roundedFps = (int)Math.Round(fps * 10);
            int rank = RankSubtype(fmt.Subtype);
            string friendly = FriendlySubtype(fmt.Subtype);
            string id = $"{w}x{h}@{fps:F2}:{fmt.Subtype}";
            var option = new VideoFormatOption(id, w, h, fps, fmt.Subtype, friendly);

            var key = (w, h, roundedFps);
            if (!grouped.TryGetValue(key, out var existing) || rank > existing.Rank)
            {
                grouped[key] = (rank, option, fmt);
            }
        }

        return grouped.Values
            .OrderByDescending(x => x.Option.Width * x.Option.Height)
            .ThenByDescending(x => x.Option.FrameRate)
            .ThenByDescending(x => x.Rank)
            .Select(x => (x.Option, x.Native))
            .ToList();
    }

    private static MediaFrameFormat? SelectNativeFormat(
        List<(VideoFormatOption Option, MediaFrameFormat Native)> ranked,
        string? requestedFormatId)
    {
        if (ranked.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(requestedFormatId) && requestedFormatId != VideoFormatOption.AutoId)
        {
            var exact = ranked.FirstOrDefault(x => x.Option.Id == requestedFormatId);
            if (exact.Native is not null)
            {
                return exact.Native;
            }
        }

        // Auto (Best 60fps): prefer highest resolution achieving >= 59 fps and best pixel format rank.
        var atLeast60 = ranked
            .Where(x => x.Option.FrameRate >= 59.0)
            .OrderByDescending(x => x.Option.Width * x.Option.Height)
            .ThenByDescending(x => RankSubtype(x.Option.Subtype))
            .ThenByDescending(x => x.Option.FrameRate)
            .FirstOrDefault();

        if (atLeast60.Native is not null)
        {
            return atLeast60.Native;
        }

        return ranked
            .OrderByDescending(x => x.Option.FrameRate)
            .ThenByDescending(x => x.Option.Width * x.Option.Height)
            .ThenByDescending(x => RankSubtype(x.Option.Subtype))
            .First()
            .Native;
    }

    private static int RankSubtype(string subtype)
    {
        string upper = subtype.ToUpperInvariant();
        if (upper.Contains("NV12")) return 60;
        if (upper.Contains("YUY2")) return 55;
        if (upper.Contains("BGRA8") || upper.Contains("ARGB32") || upper.Contains("RGB32")) return 50;
        if (upper.Contains("RGB24")) return 45;
        if (upper.Contains("I420") || upper.Contains("IYUV") || upper.Contains("YV12")) return 40;
        if (upper.Contains("MJPG")) return 20;
        return 10;
    }

    private static string FriendlySubtype(string subtype)
    {
        string upper = subtype.ToUpperInvariant();
        if (upper.Contains("NV12")) return "NV12";
        if (upper.Contains("YUY2")) return "YUY2";
        if (upper.Contains("BGRA8")) return "BGRA";
        if (upper.Contains("ARGB32") || upper.Contains("RGB32")) return "RGB32";
        if (upper.Contains("RGB24")) return "RGB24";
        if (upper.Contains("I420") || upper.Contains("IYUV")) return "I420";
        if (upper.Contains("MJPG")) return "MJPEG";
        return string.IsNullOrWhiteSpace(subtype) ? "RAW" : subtype;
    }

    private void StartDeviceWatcher()
    {
        try
        {
            _watcher = DeviceInformation.CreateWatcher(DeviceClass.VideoCapture);
            _watcher.Added += (_, _) => DevicesChanged?.Invoke();
            _watcher.Removed += (_, _) => DevicesChanged?.Invoke();
            _watcher.Updated += (_, _) => DevicesChanged?.Invoke();
            _watcher.Start();
        }
        catch
        {
            // Watcher is optional; Refresh button still triggers manual enumeration.
        }
    }

    public void Dispose()
    {
        if (_watcher is not null)
        {
            try
            {
                if (_watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                {
                    _watcher.Stop();
                }
            }
            catch
            {
                // Ignore watcher stop exceptions on shutdown.
            }

            _watcher = null;
        }

        StopAsync().GetAwaiter().GetResult();
        _lifecycleLock.Dispose();
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using CaptureViewer.Models;
using Windows.Devices.Enumeration;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com;

namespace CaptureViewer.Services;

/// <summary>
/// Native Windows Media Foundation (IMFSourceReader + MF_LOW_LATENCY) video capture engine
/// feeding directly into <see cref="D3D11VideoRenderer"/> on a dedicated high-priority thread.
/// </summary>
public sealed class VideoCaptureEngine : IDisposable
{
    private const uint FirstVideoStreamIndex = 0xFFFFFFFC; // MF_SOURCE_READER_FIRST_VIDEO_STREAM

    private sealed record FormatEntry(
        VideoFormatOption Option,
        Guid Subtype,
        uint Width,
        uint Height,
        uint FpsNum,
        uint FpsDen);

    private readonly D3D11VideoRenderer _renderer;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private DeviceWatcher? _watcher;

    private CancellationTokenSource? _captureCts;
    private Thread? _captureThread;
    private volatile bool _mfStarted;
    private bool _disposed;

    public event Action? DevicesChanged;
    public event Action<uint, uint, double, string>? FrameRendered;
    public event Action<string>? StreamError;

    public VideoCaptureEngine(D3D11VideoRenderer renderer)
    {
        _renderer = renderer;

        HRESULT hr = PInvoke.MFStartup(PInvoke.MF_VERSION, PInvoke.MFSTARTUP_NOSOCKET);
        _mfStarted = hr.Succeeded;

        StartDeviceWatcher();
    }

    public Task<IReadOnlyList<VideoDeviceOption>> EnumerateDevicesAsync()
    {
        return Task.Run(EnumerateDevicesNative);
    }

    private static unsafe IReadOnlyList<VideoDeviceOption> EnumerateDevicesNative()
    {
        var results = new List<VideoDeviceOption>();
        bool coInit = PInvoke.CoInitializeEx(null, COINIT.COINIT_MULTITHREADED).Succeeded;

        try
        {
            IMFAttributes* attrs = null;
            if (PInvoke.MFCreateAttributes(&attrs, 1).Failed || attrs == null)
            {
                return results;
            }

            try
            {
                Guid srcType = PInvoke.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE;
                Guid vidCap = PInvoke.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID;
                if (attrs->SetGUID(&srcType, &vidCap).Failed)
                {
                    return results;
                }

                IMFActivate** devices = null;
                uint count = 0;
                if (PInvoke.MFEnumDeviceSources(attrs, &devices, &count).Failed || devices == null)
                {
                    return results;
                }

                try
                {
                    for (uint i = 0; i < count; i++)
                    {
                        IMFActivate* act = devices[i];
                        if (act == null)
                        {
                            continue;
                        }

                        try
                        {
                            string? symLink = GetAllocatedString(act, PInvoke.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK);
                            string? friendly = GetAllocatedString(act, PInvoke.MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME);

                            if (!string.IsNullOrWhiteSpace(symLink))
                            {
                                results.Add(new VideoDeviceOption(symLink, friendly ?? "Capture Device"));
                            }
                        }
                        finally
                        {
                            act->Release();
                        }
                    }
                }
                finally
                {
                    PInvoke.CoTaskMemFree(devices);
                }
            }
            finally
            {
                attrs->Release();
            }

            return results
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        finally
        {
            if (coInit)
            {
                PInvoke.CoUninitialize();
            }
        }
    }

    public async Task<(IReadOnlyList<VideoFormatOption> Formats, string? ErrorMessage)> StartAsync(
        string deviceId,
        string? requestedFormatId)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);

            var readyTcs = new TaskCompletionSource<(IReadOnlyList<VideoFormatOption>, string?)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var cts = new CancellationTokenSource();
            _captureCts = cts;

            var thread = new Thread(() => CaptureLoop(deviceId, requestedFormatId, readyTcs, cts.Token))
            {
                IsBackground = true,
                Name = "CaptureViewer.VideoCapture",
                Priority = ThreadPriority.AboveNormal
            };
            thread.SetApartmentState(ApartmentState.MTA);
            _captureThread = thread;
            thread.Start();

            return await readyTcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private Task StopInternalAsync()
    {
        CancellationTokenSource? cts = _captureCts;
        Thread? thread = _captureThread;
        _captureCts = null;
        _captureThread = null;

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (thread is not null && thread.IsAlive)
        {
            return Task.Run(() =>
            {
                thread.Join(TimeSpan.FromSeconds(2));
                cts?.Dispose();
            });
        }

        cts?.Dispose();
        return Task.CompletedTask;
    }

    private unsafe void CaptureLoop(
        string deviceId,
        string? requestedFormatId,
        TaskCompletionSource<(IReadOnlyList<VideoFormatOption>, string?)> readyTcs,
        CancellationToken token)
    {
        bool coInit = PInvoke.CoInitializeEx(null, COINIT.COINIT_MULTITHREADED).Succeeded;

        IMFMediaSource* mediaSource = null;
        IMFSourceReader* reader = null;

        try
        {
            mediaSource = CreateDeviceMediaSource(deviceId);
            if (mediaSource == null)
            {
                readyTcs.TrySetResult((new[] { VideoFormatOption.Auto }, "Could not open the selected capture device."));
                return;
            }

            reader = CreateLowLatencyReader(mediaSource);
            if (reader == null)
            {
                readyTcs.TrySetResult((new[] { VideoFormatOption.Auto }, "Unable to create Media Foundation Source Reader."));
                return;
            }

            List<FormatEntry> ranked = EnumerateNativeFormats(reader);
            var options = new List<VideoFormatOption> { VideoFormatOption.Auto };
            options.AddRange(ranked.Select(r => r.Option));

            FormatEntry? selected = SelectTargetFormat(ranked, requestedFormatId);
            DXGI_FORMAT activeDxgiFormat = DXGI_FORMAT.DXGI_FORMAT_NV12;
            uint activeWidth = selected?.Width ?? 0;
            uint activeHeight = selected?.Height ?? 0;
            string activeFormatName = selected?.Option.FriendlyFormat ?? "NV12";

            if (selected is not null)
            {
                ApplyNativeAndOutputType(reader, selected, out activeDxgiFormat);
            }
            else
            {
                activeDxgiFormat = ConfigureFallbackOutputType(reader, out activeWidth, out activeHeight, out activeFormatName);
            }

            // Refresh actual negotiated dimensions & format
            QueryActiveMediaFormat(reader, ref activeWidth, ref activeHeight, ref activeDxgiFormat);
            readyTcs.TrySetResult((options, null));

            var fpsWatch = Stopwatch.StartNew();
            long fpsFrameCount = 0;
            double currentFps = 0;
            int consecutiveRenderFailures = 0;
            bool triedRgbFallback = false;

            while (!token.IsCancellationRequested)
            {
                uint actualStream = 0;
                uint flags = 0;
                long timestamp = 0;
                IMFSample* sample = null;

                HRESULT hr = reader->ReadSample(
                    FirstVideoStreamIndex,
                    0,
                    &actualStream,
                    &flags,
                    &timestamp,
                    &sample);

                if (token.IsCancellationRequested)
                {
                    if (sample != null) sample->Release();
                    break;
                }

                if (hr.Failed)
                {
                    if (sample != null) sample->Release();
                    StreamError?.Invoke($"Capture device stream disconnected (0x{hr.Value:X8}).");
                    break;
                }

                if ((flags & (uint)MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0)
                {
                    QueryActiveMediaFormat(reader, ref activeWidth, ref activeHeight, ref activeDxgiFormat);
                }

                if ((flags & (uint)MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                {
                    if (sample != null) sample->Release();
                    break;
                }

                if (sample != null)
                {
                    try
                    {
                        if (!_renderer.HasWindow)
                        {
                            continue;
                        }

                        if (activeWidth > 0 && activeHeight > 0 &&
                            _renderer.RenderSample(sample, activeWidth, activeHeight, activeDxgiFormat))
                        {
                            consecutiveRenderFailures = 0;
                            fpsFrameCount++;
                            double elapsed = fpsWatch.Elapsed.TotalSeconds;
                            if (elapsed >= 0.5)
                            {
                                currentFps = fpsFrameCount / elapsed;
                                fpsFrameCount = 0;
                                fpsWatch.Restart();
                            }

                            FrameRendered?.Invoke(activeWidth, activeHeight, currentFps, activeFormatName);
                        }
                        else
                        {
                            consecutiveRenderFailures++;

                            if (!triedRgbFallback &&
                                activeDxgiFormat != DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM &&
                                consecutiveRenderFailures >= 2)
                            {
                                triedRgbFallback = true;
                                if (TrySetOutputSubtype(reader, PInvoke.MFVideoFormat_RGB32))
                                {
                                    activeDxgiFormat = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
                                    QueryActiveMediaFormat(reader, ref activeWidth, ref activeHeight, ref activeDxgiFormat);
                                    consecutiveRenderFailures = 0;
                                }
                            }
                            else if (consecutiveRenderFailures == 10)
                            {
                                StreamError?.Invoke(_renderer.LastError ?? "Video frame rendering failed.");
                            }
                        }
                    }
                    finally
                    {
                        sample->Release();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            readyTcs.TrySetResult((new[] { VideoFormatOption.Auto }, $"Could not start video capture: {ex.Message}"));
        }
        finally
        {
            if (reader != null)
            {
                reader->Release();
            }

            if (mediaSource != null)
            {
                try { mediaSource->Shutdown(); } catch { }
                mediaSource->Release();
            }

            if (coInit)
            {
                PInvoke.CoUninitialize();
            }
        }
    }

    private unsafe IMFMediaSource* CreateDeviceMediaSource(string symbolicLink)
    {
        IMFAttributes* attrs = null;
        if (PInvoke.MFCreateAttributes(&attrs, 2).Failed || attrs == null)
        {
            return null;
        }

        try
        {
            Guid srcTypeKey = PInvoke.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE;
            Guid vidCapGuid = PInvoke.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID;
            if (attrs->SetGUID(&srcTypeKey, &vidCapGuid).Failed)
            {
                return null;
            }

            Guid symKey = PInvoke.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK;
            fixed (char* pSym = symbolicLink)
            {
                if (attrs->SetString(&symKey, new PCWSTR(pSym)).Failed)
                {
                    return null;
                }
            }

            IMFMediaSource* source = null;
            if (PInvoke.MFCreateDeviceSource(attrs, &source).Failed)
            {
                return null;
            }

            return source;
        }
        finally
        {
            attrs->Release();
        }
    }

    private unsafe IMFSourceReader* CreateLowLatencyReader(IMFMediaSource* mediaSource)
    {
        IMFSourceReader* reader = TryCreateReader(mediaSource, includeD3dManager: true);
        if (reader != null)
        {
            return reader;
        }

        return TryCreateReader(mediaSource, includeD3dManager: false);
    }

    private unsafe IMFSourceReader* TryCreateReader(IMFMediaSource* mediaSource, bool includeD3dManager)
    {
        IMFAttributes* attrs = null;
        if (PInvoke.MFCreateAttributes(&attrs, 4).Failed || attrs == null)
        {
            return null;
        }

        try
        {
            Guid lowLatencyKey = PInvoke.MF_LOW_LATENCY;
            attrs->SetUINT32(&lowLatencyKey, 1);

            Guid hwTransformsKey = PInvoke.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS;
            attrs->SetUINT32(&hwTransformsKey, 1);

            Guid avpKey = PInvoke.MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING;
            attrs->SetUINT32(&avpKey, 1);

            if (includeD3dManager && _renderer.DxgiDeviceManager != null)
            {
                Guid d3dMgrKey = PInvoke.MF_SOURCE_READER_D3D_MANAGER;
                attrs->SetUnknown(&d3dMgrKey, (IUnknown*)_renderer.DxgiDeviceManager);
            }

            IMFSourceReader* reader = null;
            if (PInvoke.MFCreateSourceReaderFromMediaSource(mediaSource, attrs, &reader).Failed)
            {
                return null;
            }

            return reader;
        }
        finally
        {
            attrs->Release();
        }
    }

    private static unsafe List<FormatEntry> EnumerateNativeFormats(IMFSourceReader* reader)
    {
        var grouped = new Dictionary<(uint Width, uint Height, int RoundedFps), (int Rank, FormatEntry Entry)>();

        for (uint i = 0; ; i++)
        {
            IMFMediaType* mediaType = null;
            HRESULT hr = reader->GetNativeMediaType(FirstVideoStreamIndex, i, &mediaType);
            if (hr.Failed || mediaType == null)
            {
                break;
            }

            try
            {
                Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
                Guid subtype = default;
                if (mediaType->GetGUID(&subtypeKey, &subtype).Failed)
                {
                    continue;
                }

                Guid frameSizeKey = PInvoke.MF_MT_FRAME_SIZE;
                ulong packedSize = 0;
                if (mediaType->GetUINT64(&frameSizeKey, &packedSize).Failed)
                {
                    continue;
                }

                uint width = (uint)(packedSize >> 32);
                uint height = (uint)(packedSize & 0xFFFFFFFF);
                if (width == 0 || height == 0)
                {
                    continue;
                }

                Guid frameRateKey = PInvoke.MF_MT_FRAME_RATE;
                ulong packedRate = 0;
                if (mediaType->GetUINT64(&frameRateKey, &packedRate).Failed)
                {
                    continue;
                }

                uint fpsNum = (uint)(packedRate >> 32);
                uint fpsDen = (uint)(packedRate & 0xFFFFFFFF);
                if (fpsDen == 0 || fpsNum == 0)
                {
                    continue;
                }

                double fps = (double)fpsNum / fpsDen;
                int roundedFps = (int)Math.Round(fps * 10);
                int rank = RankSubtype(subtype);
                string friendly = FriendlySubtype(subtype);
                string id = $"{width}x{height}@{fps:F2}:{friendly}";
                var option = new VideoFormatOption(id, width, height, fps, friendly, friendly);
                var entry = new FormatEntry(option, subtype, width, height, fpsNum, fpsDen);

                var key = (width, height, roundedFps);
                if (!grouped.TryGetValue(key, out var existing) || rank > existing.Rank)
                {
                    grouped[key] = (rank, entry);
                }
            }
            finally
            {
                mediaType->Release();
            }
        }

        return grouped.Values
            .OrderByDescending(x => x.Entry.Width * x.Entry.Height)
            .ThenByDescending(x => x.Entry.Option.FrameRate)
            .ThenByDescending(x => x.Rank)
            .Select(x => x.Entry)
            .ToList();
    }

    private static FormatEntry? SelectTargetFormat(List<FormatEntry> ranked, string? requestedFormatId)
    {
        if (ranked.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(requestedFormatId) && requestedFormatId != VideoFormatOption.AutoId)
        {
            FormatEntry? exact = ranked.FirstOrDefault(x => x.Option.Id == requestedFormatId);
            if (exact is not null)
            {
                return exact;
            }
        }

        FormatEntry? atLeast60 = ranked
            .Where(x => x.Option.FrameRate >= 59.0)
            .OrderByDescending(x => x.Width * x.Height)
            .ThenByDescending(x => RankSubtype(x.Subtype))
            .ThenByDescending(x => x.Option.FrameRate)
            .FirstOrDefault();

        if (atLeast60 is not null)
        {
            return atLeast60;
        }

        return ranked
            .OrderByDescending(x => x.Option.FrameRate)
            .ThenByDescending(x => x.Width * x.Height)
            .ThenByDescending(x => RankSubtype(x.Subtype))
            .First();
    }

    private static unsafe void ApplyNativeAndOutputType(IMFSourceReader* reader, FormatEntry target, out DXGI_FORMAT outputDxgi)
    {
        // Set device native capture resolution/FPS/subtype first
        bool nativeApplied = TrySetMatchingNativeType(reader, target);
        if (!nativeApplied)
        {
            IMFMediaType* nativeType = null;
            if (PInvoke.MFCreateMediaType(&nativeType).Succeeded && nativeType != null)
            {
                try
                {
                    Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
                    Guid videoMajor = PInvoke.MFMediaType_Video;
                    nativeType->SetGUID(&majorKey, &videoMajor);

                    Guid subKey = PInvoke.MF_MT_SUBTYPE;
                    Guid subVal = target.Subtype;
                    nativeType->SetGUID(&subKey, &subVal);

                    Guid sizeKey = PInvoke.MF_MT_FRAME_SIZE;
                    ulong packedSize = ((ulong)target.Width << 32) | target.Height;
                    nativeType->SetUINT64(&sizeKey, packedSize);

                    Guid rateKey = PInvoke.MF_MT_FRAME_RATE;
                    ulong packedRate = ((ulong)target.FpsNum << 32) | target.FpsDen;
                    nativeType->SetUINT64(&rateKey, packedRate);

                    nativeApplied = reader->SetCurrentMediaType(FirstVideoStreamIndex, null, nativeType).Succeeded;
                }
                finally
                {
                    nativeType->Release();
                }
            }
        }

        // Prefer zero-conversion uncompressed formats supported directly by ID3D11VideoProcessor
        Guid desiredOut = target.Subtype;
        if (target.Subtype == PInvoke.MFVideoFormat_NV12)
        {
            outputDxgi = DXGI_FORMAT.DXGI_FORMAT_NV12;
        }
        else if (target.Subtype == PInvoke.MFVideoFormat_YUY2)
        {
            outputDxgi = DXGI_FORMAT.DXGI_FORMAT_YUY2;
        }
        else if (target.Subtype == PInvoke.MFVideoFormat_RGB32 || target.Subtype == PInvoke.MFVideoFormat_ARGB32)
        {
            desiredOut = PInvoke.MFVideoFormat_RGB32;
            outputDxgi = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
        }
        else
        {
            // Compressed/unpacked formats (MJPG, RGB24, I420): hardware-decode to NV12
            desiredOut = PInvoke.MFVideoFormat_NV12;
            outputDxgi = DXGI_FORMAT.DXGI_FORMAT_NV12;
        }

        // Preserve exact resolution/FPS when native format is already NV12/YUY2/RGB32
        if (nativeApplied && desiredOut == target.Subtype)
        {
            return;
        }

        if (!TrySetOutputSubtype(reader, desiredOut))
        {
            if (TrySetOutputSubtype(reader, PInvoke.MFVideoFormat_NV12))
            {
                outputDxgi = DXGI_FORMAT.DXGI_FORMAT_NV12;
            }
            else if (TrySetOutputSubtype(reader, PInvoke.MFVideoFormat_RGB32))
            {
                outputDxgi = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
            }
        }
    }

    private static unsafe bool TrySetMatchingNativeType(IMFSourceReader* reader, FormatEntry target)
    {
        for (uint i = 0; ; i++)
        {
            IMFMediaType* mediaType = null;
            if (reader->GetNativeMediaType(FirstVideoStreamIndex, i, &mediaType).Failed || mediaType == null)
            {
                break;
            }

            try
            {
                Guid subKey = PInvoke.MF_MT_SUBTYPE;
                Guid sizeKey = PInvoke.MF_MT_FRAME_SIZE;
                Guid rateKey = PInvoke.MF_MT_FRAME_RATE;
                Guid sub = default;
                ulong size = 0;
                ulong rate = 0;

                if (mediaType->GetGUID(&subKey, &sub).Succeeded &&
                    mediaType->GetUINT64(&sizeKey, &size).Succeeded &&
                    mediaType->GetUINT64(&rateKey, &rate).Succeeded)
                {
                    uint w = (uint)(size >> 32);
                    uint h = (uint)(size & 0xFFFFFFFF);
                    uint num = (uint)(rate >> 32);
                    uint den = (uint)(rate & 0xFFFFFFFF);

                    if (sub == target.Subtype && w == target.Width && h == target.Height && num == target.FpsNum && den == target.FpsDen)
                    {
                        return reader->SetCurrentMediaType(FirstVideoStreamIndex, null, mediaType).Succeeded;
                    }
                }
            }
            finally
            {
                mediaType->Release();
            }
        }

        return false;
    }

    private static unsafe DXGI_FORMAT ConfigureFallbackOutputType(IMFSourceReader* reader, out uint width, out uint height, out string formatName)
    {
        width = 0;
        height = 0;
        formatName = "NV12";

        if (TrySetOutputSubtype(reader, PInvoke.MFVideoFormat_NV12))
        {
            return DXGI_FORMAT.DXGI_FORMAT_NV12;
        }

        if (TrySetOutputSubtype(reader, PInvoke.MFVideoFormat_YUY2))
        {
            formatName = "YUY2";
            return DXGI_FORMAT.DXGI_FORMAT_YUY2;
        }

        TrySetOutputSubtype(reader, PInvoke.MFVideoFormat_RGB32);
        formatName = "BGRA";
        return DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
    }

    private static unsafe bool TrySetOutputSubtype(IMFSourceReader* reader, Guid subtype)
    {
        IMFMediaType* outType = null;
        if (PInvoke.MFCreateMediaType(&outType).Failed || outType == null)
        {
            return false;
        }

        try
        {
            Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
            Guid videoMajor = PInvoke.MFMediaType_Video;
            outType->SetGUID(&majorKey, &videoMajor);

            Guid subKey = PInvoke.MF_MT_SUBTYPE;
            Guid subVal = subtype;
            outType->SetGUID(&subKey, &subVal);

            return reader->SetCurrentMediaType(FirstVideoStreamIndex, null, outType).Succeeded;
        }
        finally
        {
            outType->Release();
        }
    }

    private static unsafe void QueryActiveMediaFormat(IMFSourceReader* reader, ref uint width, ref uint height, ref DXGI_FORMAT dxgiFormat)
    {
        IMFMediaType* current = null;
        if (reader->GetCurrentMediaType(FirstVideoStreamIndex, &current).Failed || current == null)
        {
            return;
        }

        try
        {
            Guid sizeKey = PInvoke.MF_MT_FRAME_SIZE;
            ulong packedSize = 0;
            if (current->GetUINT64(&sizeKey, &packedSize).Succeeded)
            {
                width = (uint)(packedSize >> 32);
                height = (uint)(packedSize & 0xFFFFFFFF);
            }

            Guid subKey = PInvoke.MF_MT_SUBTYPE;
            Guid sub = default;
            if (current->GetGUID(&subKey, &sub).Succeeded)
            {
                if (sub == PInvoke.MFVideoFormat_NV12)
                    dxgiFormat = DXGI_FORMAT.DXGI_FORMAT_NV12;
                else if (sub == PInvoke.MFVideoFormat_YUY2)
                    dxgiFormat = DXGI_FORMAT.DXGI_FORMAT_YUY2;
                else if (sub == PInvoke.MFVideoFormat_RGB32 || sub == PInvoke.MFVideoFormat_ARGB32)
                    dxgiFormat = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
            }
        }
        finally
        {
            current->Release();
        }
    }

    private static unsafe string? GetAllocatedString(IMFActivate* activate, Guid key)
    {
        PWSTR str = default;
        uint len = 0;
        if (activate->GetAllocatedString(&key, &str, &len).Failed || str.Value == null)
        {
            return null;
        }

        try
        {
            return new string(str.Value, 0, (int)len);
        }
        finally
        {
            PInvoke.CoTaskMemFree(str.Value);
        }
    }

    private static int RankSubtype(Guid subtype)
    {
        if (subtype == PInvoke.MFVideoFormat_NV12) return 60;
        if (subtype == PInvoke.MFVideoFormat_YUY2) return 55;
        if (subtype == PInvoke.MFVideoFormat_RGB32 || subtype == PInvoke.MFVideoFormat_ARGB32) return 50;
        if (subtype == PInvoke.MFVideoFormat_RGB24) return 45;
        if (subtype == PInvoke.MFVideoFormat_I420 || subtype == PInvoke.MFVideoFormat_IYUV) return 40;
        if (subtype == PInvoke.MFVideoFormat_MJPG) return 20;
        return 10;
    }

    private static string FriendlySubtype(Guid subtype)
    {
        if (subtype == PInvoke.MFVideoFormat_NV12) return "NV12";
        if (subtype == PInvoke.MFVideoFormat_YUY2) return "YUY2";
        if (subtype == PInvoke.MFVideoFormat_RGB32 || subtype == PInvoke.MFVideoFormat_ARGB32) return "BGRA";
        if (subtype == PInvoke.MFVideoFormat_RGB24) return "RGB24";
        if (subtype == PInvoke.MFVideoFormat_I420 || subtype == PInvoke.MFVideoFormat_IYUV) return "I420";
        if (subtype == PInvoke.MFVideoFormat_MJPG) return "MJPEG";
        return "RAW";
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
            // Manual Refresh stays available if DeviceWatcher fails.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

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
                // Ignore watcher stop exceptions.
            }

            _watcher = null;
        }

        CancellationTokenSource? cts = _captureCts;
        Thread? thread = _captureThread;
        _captureCts = null;
        _captureThread = null;

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (thread is not null && thread.IsAlive)
        {
            thread.Join(TimeSpan.FromMilliseconds(250));
        }

        try { cts?.Dispose(); } catch { }

        if (_mfStarted)
        {
            _mfStarted = false;
            PInvoke.MFShutdown();
        }

        _lifecycleLock.Dispose();
    }
}

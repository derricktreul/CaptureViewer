using System.Runtime.InteropServices;
using CaptureViewer.Models;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CaptureViewer.Services;

/// <summary>
/// WASAPI low-latency audio passthrough engine with multichannel channel-pair isolation,
/// ring-buffered delay, sample-rate conversion, exact render MixFormat matching, and endpoint notifications.
/// </summary>
public sealed class AudioPassthroughEngine : IDisposable
{
    private sealed class NotificationClient : IMMNotificationClient
    {
        private readonly AudioPassthroughEngine _owner;

        public NotificationClient(AudioPassthroughEngine owner)
        {
            _owner = owner;
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
            => _owner.DevicesChanged?.Invoke();

        public void OnDeviceAdded(string pwstrDeviceId)
            => _owner.DevicesChanged?.Invoke();

        public void OnDeviceRemoved(string deviceId)
            => _owner.DevicesChanged?.Invoke();

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia)
            {
                _owner.DefaultOutputChanged?.Invoke();
            }

            _owner.DevicesChanged?.Invoke();
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    private sealed class RingBufferSampleProvider : ISampleProvider
    {
        private readonly StereoAudioRingBuffer _ringBuffer;
        private readonly AudioPassthroughEngine _owner;

        public RingBufferSampleProvider(StereoAudioRingBuffer ringBuffer, AudioPassthroughEngine owner)
        {
            _ringBuffer = ringBuffer;
            _owner = owner;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(ringBuffer.SampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            float gain = _owner.EffectiveGain;
            return _ringBuffer.ReadStereo(buffer, offset, count, gain);
        }
    }

    /// <summary>
    /// Outputs stereo samples formatted byte-for-byte as the render endpoint's native MixFormat
    /// so WasapiOut.Init matches directly without invoking the Media Foundation ResamplerDmoStream.
    /// </summary>
    private sealed class MixFormatWaveProvider : IWaveProvider
    {
        private readonly ISampleProvider _stereoSource;
        private readonly bool _isIeeeFloat;
        private float[] _stereoScratch = Array.Empty<float>();

        public MixFormatWaveProvider(ISampleProvider stereoSource, WaveFormat targetMixFormat)
        {
            _stereoSource = stereoSource;
            WaveFormat = targetMixFormat;
            _isIeeeFloat = IsIeeeFloat(targetMixFormat);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            int blockAlign = WaveFormat.BlockAlign;
            if (blockAlign <= 0)
            {
                return 0;
            }

            int frames = count / blockAlign;
            if (frames <= 0)
            {
                return 0;
            }

            int stereoSamplesNeeded = frames * 2;
            if (_stereoScratch.Length < stereoSamplesNeeded)
            {
                _stereoScratch = new float[stereoSamplesNeeded];
            }

            int readSamples = _stereoSource.Read(_stereoScratch, 0, stereoSamplesNeeded);
            if (readSamples < stereoSamplesNeeded)
            {
                Array.Clear(_stereoScratch, readSamples, stereoSamplesNeeded - readSamples);
            }

            int outChannels = Math.Max(1, WaveFormat.Channels);
            int bits = WaveFormat.BitsPerSample;

            if (_isIeeeFloat && bits == 32)
            {
                Span<float> dst = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, frames * blockAlign));
                WriteFloatFrames(_stereoScratch, dst, frames, outChannels);
                return frames * blockAlign;
            }

            if (bits == 16)
            {
                Span<short> dst = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(offset, frames * blockAlign));
                WriteInt16Frames(_stereoScratch, dst, frames, outChannels);
                return frames * blockAlign;
            }

            if (bits == 24)
            {
                WriteInt24Frames(_stereoScratch, buffer, offset, frames, outChannels);
                return frames * blockAlign;
            }

            if (!_isIeeeFloat && bits == 32)
            {
                Span<int> dst = MemoryMarshal.Cast<byte, int>(buffer.AsSpan(offset, frames * blockAlign));
                WriteInt32Frames(_stereoScratch, dst, frames, outChannels);
                return frames * blockAlign;
            }

            Array.Clear(buffer, offset, frames * blockAlign);
            return frames * blockAlign;
        }

        private static void WriteFloatFrames(float[] stereo, Span<float> dst, int frames, int channels)
        {
            if (channels == 2)
            {
                stereo.AsSpan(0, frames * 2).CopyTo(dst);
                return;
            }

            if (channels == 1)
            {
                for (int f = 0; f < frames; f++)
                {
                    dst[f] = 0.5f * (stereo[f * 2] + stereo[f * 2 + 1]);
                }

                return;
            }

            dst.Clear();
            for (int f = 0; f < frames; f++)
            {
                int baseIdx = f * channels;
                dst[baseIdx] = stereo[f * 2];
                dst[baseIdx + 1] = stereo[f * 2 + 1];
            }
        }

        private static void WriteInt16Frames(float[] stereo, Span<short> dst, int frames, int channels)
        {
            if (channels == 1)
            {
                for (int f = 0; f < frames; f++)
                {
                    float mono = 0.5f * (stereo[f * 2] + stereo[f * 2 + 1]);
                    dst[f] = (short)(Math.Clamp(mono, -1f, 1f) * 32767f);
                }

                return;
            }

            dst.Clear();
            for (int f = 0; f < frames; f++)
            {
                int baseIdx = f * channels;
                dst[baseIdx] = (short)(Math.Clamp(stereo[f * 2], -1f, 1f) * 32767f);
                dst[baseIdx + 1] = (short)(Math.Clamp(stereo[f * 2 + 1], -1f, 1f) * 32767f);
            }
        }

        private static void WriteInt24Frames(float[] stereo, byte[] dst, int offset, int frames, int channels)
        {
            Array.Clear(dst, offset, frames * channels * 3);
            for (int f = 0; f < frames; f++)
            {
                int frameOffset = offset + (f * channels * 3);
                if (channels == 1)
                {
                    float mono = 0.5f * (stereo[f * 2] + stereo[f * 2 + 1]);
                    WriteInt24Sample(dst, frameOffset, mono);
                }
                else
                {
                    WriteInt24Sample(dst, frameOffset, stereo[f * 2]);
                    WriteInt24Sample(dst, frameOffset + 3, stereo[f * 2 + 1]);
                }
            }
        }

        private static void WriteInt24Sample(byte[] dst, int offset, float sample)
        {
            int val = (int)(Math.Clamp(sample, -1f, 1f) * 8388607f);
            dst[offset] = (byte)(val & 0xFF);
            dst[offset + 1] = (byte)((val >> 8) & 0xFF);
            dst[offset + 2] = (byte)((val >> 16) & 0xFF);
        }

        private static void WriteInt32Frames(float[] stereo, Span<int> dst, int frames, int channels)
        {
            if (channels == 1)
            {
                for (int f = 0; f < frames; f++)
                {
                    float mono = 0.5f * (stereo[f * 2] + stereo[f * 2 + 1]);
                    dst[f] = (int)(Math.Clamp(mono, -1f, 1f) * 2147483647f);
                }

                return;
            }

            dst.Clear();
            for (int f = 0; f < frames; f++)
            {
                int baseIdx = f * channels;
                dst[baseIdx] = (int)(Math.Clamp(stereo[f * 2], -1f, 1f) * 2147483647f);
                dst[baseIdx + 1] = (int)(Math.Clamp(stereo[f * 2 + 1], -1f, 1f) * 2147483647f);
            }
        }
    }

    private static readonly Guid MediaSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid MediaSubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly NotificationClient _notificationClient;
    private readonly object _stateLock = new();

    private MMDevice? _captureDevice;
    private MMDevice? _renderDevice;
    private WasapiCapture? _capture;
    private WasapiOut? _render;
    private StereoAudioRingBuffer? _ringBuffer;
    private float[] _scratchStereo = Array.Empty<float>();

    private volatile int _leftChannel;
    private volatile int _rightChannel = 1;
    private volatile float _volume = 1.0f;
    private volatile bool _isMuted;
    private volatile int _delayMs;

    public event Action? DevicesChanged;
    public event Action? DefaultOutputChanged;
    public event Action<string>? AudioError;

    public AudioPassthroughEngine()
    {
        _notificationClient = new NotificationClient(this);
        try
        {
            _enumerator.RegisterEndpointNotificationCallback(_notificationClient);
        }
        catch
        {
            // Ignore notification registration failure in restricted environments.
        }
    }

    internal float EffectiveGain => _isMuted ? 0f : _volume;

    public void SetGain(float volume, bool isMuted)
    {
        _volume = Math.Clamp(volume, 0f, 1f);
        _isMuted = isMuted;
    }

    public void SetChannelPair(int leftChannel, int rightChannel)
    {
        _leftChannel = Math.Max(0, leftChannel);
        _rightChannel = Math.Max(0, rightChannel);
    }

    public void SetDelayMs(int delayMs)
    {
        _delayMs = Math.Clamp(delayMs, 0, 250);
        lock (_stateLock)
        {
            _ringBuffer?.SetDelayMs(_delayMs);
        }
    }

    public (IReadOnlyList<AudioDeviceOption> Inputs, IReadOnlyList<AudioDeviceOption> Outputs) EnumerateDevices()
    {
        var inputs = new List<AudioDeviceOption> { AudioDeviceOption.None };
        var outputs = new List<AudioDeviceOption> { AudioDeviceOption.SystemDefault };

        try
        {
            foreach (MMDevice dev in _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (dev)
                {
                    int channels = GetEndpointChannels(dev);
                    inputs.Add(new AudioDeviceOption(dev.ID, dev.FriendlyName, ChannelCount: channels));
                }
            }
        }
        catch
        {
            // Keep None option if endpoint enumeration fails.
        }

        try
        {
            foreach (MMDevice dev in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (dev)
                {
                    int channels = GetEndpointChannels(dev);
                    outputs.Add(new AudioDeviceOption(dev.ID, dev.FriendlyName, ChannelCount: channels));
                }
            }
        }
        catch
        {
            // Keep System Default option if endpoint enumeration fails.
        }

        return (inputs, outputs);
    }

    public static IReadOnlyList<ChannelPairOption> BuildChannelPairs(int channelCount)
    {
        if (channelCount <= 2)
        {
            return new[]
            {
                new ChannelPairOption(0, channelCount == 1 ? 0 : 1, "Ch 1–2")
            };
        }

        var pairs = new List<ChannelPairOption>();
        for (int ch = 0; ch < channelCount; ch += 2)
        {
            int right = Math.Min(ch + 1, channelCount - 1);
            string label = right == ch ? $"Ch {ch + 1}" : $"Ch {ch + 1}–{right + 1}";
            pairs.Add(new ChannelPairOption(ch, right, label));
        }

        return pairs;
    }

    public void Start(
        string? captureDeviceId,
        int leftChannel,
        int rightChannel,
        string? renderDeviceId,
        float volume,
        bool isMuted,
        int delayMs)
    {
        Stop();

        SetGain(volume, isMuted);
        SetChannelPair(leftChannel, rightChannel);
        _delayMs = Math.Clamp(delayMs, 0, 250);

        if (string.IsNullOrEmpty(captureDeviceId) || captureDeviceId == AudioDeviceOption.NoneId)
        {
            return;
        }

        MMDevice? captureDevice = null;
        MMDevice? renderDevice = null;
        WasapiCapture? capture = null;
        WasapiOut? render = null;

        try
        {
            captureDevice = _enumerator.GetDevice(captureDeviceId);
            if (captureDevice.State != DeviceState.Active)
            {
                captureDevice.Dispose();
                return;
            }

            if (string.IsNullOrEmpty(renderDeviceId) || renderDeviceId == AudioDeviceOption.SystemDefaultId)
            {
                renderDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            }
            else
            {
                renderDevice = _enumerator.GetDevice(renderDeviceId);
                if (renderDevice.State != DeviceState.Active)
                {
                    renderDevice.Dispose();
                    renderDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                }
            }

            capture = CreateCapture(captureDevice);
            WaveFormat capFormat = capture.WaveFormat;
            WaveFormat renderMixFormat = renderDevice.AudioClient.MixFormat;

            var ringBuffer = new StereoAudioRingBuffer(capFormat.SampleRate, capacityMs: 1000, initialDelayMs: _delayMs);
            ISampleProvider sampleProvider = new RingBufferSampleProvider(ringBuffer, this);
            if (capFormat.SampleRate != renderMixFormat.SampleRate)
            {
                sampleProvider = new WdlResamplingSampleProvider(sampleProvider, renderMixFormat.SampleRate);
            }

            var outputProvider = new MixFormatWaveProvider(sampleProvider, renderMixFormat);
            render = CreateAndStartRender(renderDevice, outputProvider);

            capture.DataAvailable += OnCaptureDataAvailable;
            capture.RecordingStopped += OnCaptureStopped;
            render.PlaybackStopped += OnRenderStopped;

            lock (_stateLock)
            {
                _captureDevice = captureDevice;
                _renderDevice = renderDevice;
                _ringBuffer = ringBuffer;
                _capture = capture;
                _render = render;
            }

            capture.StartRecording();
        }
        catch (Exception ex)
        {
            Stop();
            try { capture?.Dispose(); } catch { }
            try { render?.Dispose(); } catch { }
            try { captureDevice?.Dispose(); } catch { }
            try { renderDevice?.Dispose(); } catch { }
            AudioError?.Invoke($"Audio routing failed: {ex.Message}");
            throw;
        }
    }

    private static WasapiCapture CreateCapture(MMDevice captureDevice)
    {
        try
        {
            return new WasapiCapture(captureDevice, useEventSync: true, audioBufferMillisecondsLength: 20)
            {
                ShareMode = AudioClientShareMode.Shared
            };
        }
        catch
        {
            return new WasapiCapture(captureDevice, useEventSync: false, audioBufferMillisecondsLength: 50)
            {
                ShareMode = AudioClientShareMode.Shared
            };
        }
    }

    private static WasapiOut CreateAndStartRender(MMDevice renderDevice, IWaveProvider provider)
    {
        WasapiOut render = new(renderDevice, AudioClientShareMode.Shared, useEventSync: false, latency: 30);
        try
        {
            render.Init(provider);
            render.Play();
            return render;
        }
        catch
        {
            render.Dispose();
            WasapiOut fallback = new(renderDevice, AudioClientShareMode.Shared, useEventSync: false, latency: 60);
            fallback.Init(provider);
            fallback.Play();
            return fallback;
        }
    }

    public void Stop()
    {
        WasapiCapture? cap;
        WasapiOut? ren;
        MMDevice? capDev;
        MMDevice? renDev;

        lock (_stateLock)
        {
            cap = _capture;
            ren = _render;
            capDev = _captureDevice;
            renDev = _renderDevice;
            _capture = null;
            _render = null;
            _captureDevice = null;
            _renderDevice = null;
            _ringBuffer = null;
        }

        if (cap is not null)
        {
            cap.DataAvailable -= OnCaptureDataAvailable;
            cap.RecordingStopped -= OnCaptureStopped;
            try { cap.StopRecording(); } catch { }
            try { cap.Dispose(); } catch { }
        }

        if (ren is not null)
        {
            ren.PlaybackStopped -= OnRenderStopped;
            try { ren.Stop(); } catch { }
            try { ren.Dispose(); } catch { }
        }

        try { capDev?.Dispose(); } catch { }
        try { renDev?.Dispose(); } catch { }
    }

    public (double Left, double Right) ReadLevels()
    {
        lock (_stateLock)
        {
            return _ringBuffer is null ? (0.0, 0.0) : _ringBuffer.GetNormalizedLevels();
        }
    }

    private void OnCaptureStopped(object? sender, StoppedEventArgs e)
    {
        _ringBuffer?.Clear();
        if (e.Exception is not null)
        {
            AudioError?.Invoke($"Audio capture stopped: {e.Exception.Message}");
        }
    }

    private void OnRenderStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            AudioError?.Invoke($"Audio output stopped: {e.Exception.Message}");
        }
    }

    private void OnCaptureDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || sender is not WasapiCapture cap)
        {
            return;
        }

        StereoAudioRingBuffer? ring = _ringBuffer;
        if (ring is null)
        {
            return;
        }

        WaveFormat fmt = cap.WaveFormat;
        int channels = Math.Max(1, fmt.Channels);
        int bytesPerFrame = fmt.BlockAlign;
        if (bytesPerFrame <= 0)
        {
            return;
        }

        int frameCount = e.BytesRecorded / bytesPerFrame;
        if (frameCount <= 0)
        {
            return;
        }

        int neededFloats = frameCount * 2;
        if (_scratchStereo.Length < neededFloats)
        {
            _scratchStereo = new float[neededFloats];
        }

        int leftIdx = Math.Clamp(_leftChannel, 0, channels - 1);
        int rightIdx = Math.Clamp(_rightChannel, 0, channels - 1);
        ExtractStereoSamples(e.Buffer, frameCount, fmt, channels, leftIdx, rightIdx, _scratchStereo);
        ring.WriteStereoFrames(_scratchStereo.AsSpan(0, neededFloats), frameCount);
    }

    private static void ExtractStereoSamples(
        byte[] buffer,
        int frameCount,
        WaveFormat fmt,
        int channels,
        int leftIdx,
        int rightIdx,
        float[] dstStereo)
    {
        bool isFloat = IsIeeeFloat(fmt);
        int bits = fmt.BitsPerSample;
        int bytesPerSample = Math.Max(1, bits / 8);
        int stride = channels * bytesPerSample;

        if (isFloat && bits == 32)
        {
            ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, frameCount * stride));
            for (int f = 0; f < frameCount; f++)
            {
                int baseIdx = f * channels;
                dstStereo[f * 2] = floats[baseIdx + leftIdx];
                dstStereo[f * 2 + 1] = floats[baseIdx + rightIdx];
            }

            return;
        }

        if (bits == 16)
        {
            ReadOnlySpan<short> shorts = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, frameCount * stride));
            const float scale = 1f / 32768f;
            for (int f = 0; f < frameCount; f++)
            {
                int baseIdx = f * channels;
                dstStereo[f * 2] = shorts[baseIdx + leftIdx] * scale;
                dstStereo[f * 2 + 1] = shorts[baseIdx + rightIdx] * scale;
            }

            return;
        }

        if (bits == 24)
        {
            const float scale = 1f / 8388608f;
            for (int f = 0; f < frameCount; f++)
            {
                int frameOffset = f * stride;
                dstStereo[f * 2] = ReadInt24(buffer, frameOffset + (leftIdx * 3)) * scale;
                dstStereo[f * 2 + 1] = ReadInt24(buffer, frameOffset + (rightIdx * 3)) * scale;
            }

            return;
        }

        if (!isFloat && bits == 32)
        {
            ReadOnlySpan<int> ints = MemoryMarshal.Cast<byte, int>(buffer.AsSpan(0, frameCount * stride));
            const float scale = 1f / 2147483648f;
            for (int f = 0; f < frameCount; f++)
            {
                int baseIdx = f * channels;
                dstStereo[f * 2] = ints[baseIdx + leftIdx] * scale;
                dstStereo[f * 2 + 1] = ints[baseIdx + rightIdx] * scale;
            }
        }
    }

    private static int ReadInt24(byte[] buffer, int offset)
    {
        int value = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
        if ((value & 0x800000) != 0)
        {
            value |= unchecked((int)0xFF000000);
        }

        return value;
    }

    private static bool IsIeeeFloat(WaveFormat fmt)
    {
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            return true;
        }

        if (fmt is WaveFormatExtensible ext)
        {
            if (ext.SubFormat == MediaSubtypeIeeeFloat)
            {
                return true;
            }

            if (ext.SubFormat == MediaSubtypePcm)
            {
                return false;
            }
        }

        return false;
    }

    private static int GetEndpointChannels(MMDevice device)
    {
        try
        {
            return Math.Max(1, device.AudioClient.MixFormat.Channels);
        }
        catch
        {
            return 2;
        }
    }

    public void Dispose()
    {
        Stop();
        try
        {
            _enumerator.UnregisterEndpointNotificationCallback(_notificationClient);
        }
        catch
        {
            // Ignore errors during teardown.
        }

        _enumerator.Dispose();
    }
}

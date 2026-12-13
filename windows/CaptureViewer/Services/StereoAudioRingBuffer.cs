namespace CaptureViewer.Services;

/// <summary>
/// Thread-safe interleaved stereo float ring buffer supporting configurable audio delay (0-250 ms),
/// low-latency drift trimming, and real-time peak level metering.
/// </summary>
public sealed class StereoAudioRingBuffer
{
    private readonly object _lock = new();
    private readonly float[] _buffer;
    private readonly int _capacityFrames;
    private readonly int _sampleRate;

    private int _writeFrame;
    private int _readFrame;
    private int _availableFrames;
    private int _targetDelayFrames;
    private bool _priming;

    private volatile float _leftPeak;
    private volatile float _rightPeak;

    public StereoAudioRingBuffer(int sampleRate, int capacityMs = 1000, int initialDelayMs = 0)
    {
        _sampleRate = Math.Max(8000, sampleRate);
        _capacityFrames = Math.Max(4096, (_sampleRate * capacityMs) / 1000);
        _buffer = new float[_capacityFrames * 2];
        SetDelayMs(initialDelayMs);
    }

    public int SampleRate => _sampleRate;

    public void SetDelayMs(int delayMs)
    {
        int clamped = Math.Clamp(delayMs, 0, 250);
        lock (_lock)
        {
            _targetDelayFrames = (_sampleRate * clamped) / 1000;
            if (_targetDelayFrames > 0 && _availableFrames < _targetDelayFrames)
            {
                _priming = true;
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _writeFrame = 0;
            _readFrame = 0;
            _availableFrames = 0;
            _priming = _targetDelayFrames > 0;
        }

        _leftPeak = 0f;
        _rightPeak = 0f;
    }

    public void WriteStereoFrames(ReadOnlySpan<float> interleavedStereoFrames, int frameCount)
    {
        if (frameCount <= 0)
        {
            return;
        }

        float blockPeakL = 0f;
        float blockPeakR = 0f;
        for (int i = 0; i < frameCount; i++)
        {
            float absL = MathF.Abs(interleavedStereoFrames[i * 2]);
            float absR = MathF.Abs(interleavedStereoFrames[i * 2 + 1]);
            if (absL > blockPeakL) blockPeakL = absL;
            if (absR > blockPeakR) blockPeakR = absR;
        }

        _leftPeak = MathF.Max(blockPeakL, _leftPeak * 0.65f);
        _rightPeak = MathF.Max(blockPeakR, _rightPeak * 0.65f);

        lock (_lock)
        {
            if (frameCount >= _capacityFrames)
            {
                int skip = frameCount - _capacityFrames + 1;
                interleavedStereoFrames = interleavedStereoFrames.Slice(skip * 2);
                frameCount = _capacityFrames - 1;
                _readFrame = 0;
                _writeFrame = 0;
                _availableFrames = 0;
            }

            // If buffer overflows, advance read pointer to drop oldest frames.
            int overflow = (_availableFrames + frameCount) - _capacityFrames;
            if (overflow > 0)
            {
                _readFrame = (_readFrame + overflow) % _capacityFrames;
                _availableFrames -= overflow;
            }

            int firstChunk = Math.Min(frameCount, _capacityFrames - _writeFrame);
            interleavedStereoFrames.Slice(0, firstChunk * 2).CopyTo(_buffer.AsSpan(_writeFrame * 2, firstChunk * 2));

            int remaining = frameCount - firstChunk;
            if (remaining > 0)
            {
                interleavedStereoFrames.Slice(firstChunk * 2, remaining * 2).CopyTo(_buffer.AsSpan(0, remaining * 2));
            }

            _writeFrame = (_writeFrame + frameCount) % _capacityFrames;
            _availableFrames += frameCount;

            // Keep latency tightly bounded near targetDelayFrames + small jitter cushion.
            int maxAllowedFrames = _targetDelayFrames + ((_sampleRate * 45) / 1000);
            if (_availableFrames > maxAllowedFrames)
            {
                int trim = _availableFrames - (_targetDelayFrames + ((_sampleRate * 15) / 1000));
                if (trim > 0)
                {
                    _readFrame = (_readFrame + trim) % _capacityFrames;
                    _availableFrames -= trim;
                }
            }

            if (_priming && _availableFrames >= _targetDelayFrames)
            {
                _priming = false;
            }
        }
    }

    public int ReadStereo(float[] dest, int offset, int sampleCount, float gain)
    {
        int requestedFrames = sampleCount / 2;
        if (requestedFrames <= 0)
        {
            return 0;
        }

        lock (_lock)
        {
            if (_priming)
            {
                if (_availableFrames < _targetDelayFrames)
                {
                    Array.Clear(dest, offset, sampleCount);
                    return sampleCount;
                }

                _priming = false;
            }

            int framesToRead = Math.Min(requestedFrames, _availableFrames);
            if (framesToRead > 0)
            {
                int firstChunk = Math.Min(framesToRead, _capacityFrames - _readFrame);
                CopyWithGain(_buffer, _readFrame * 2, dest, offset, firstChunk * 2, gain);

                int remaining = framesToRead - firstChunk;
                if (remaining > 0)
                {
                    CopyWithGain(_buffer, 0, dest, offset + (firstChunk * 2), remaining * 2, gain);
                }

                _readFrame = (_readFrame + framesToRead) % _capacityFrames;
                _availableFrames -= framesToRead;
            }

            if (framesToRead < requestedFrames)
            {
                int zeroOffset = offset + (framesToRead * 2);
                int zeroCount = (requestedFrames - framesToRead) * 2;
                Array.Clear(dest, zeroOffset, zeroCount);
                if (_targetDelayFrames > 0)
                {
                    _priming = true;
                }
            }
        }

        return sampleCount;
    }

    public (double LeftNormalized, double RightNormalized) GetNormalizedLevels()
    {
        return (PeakToNormalized(_leftPeak), PeakToNormalized(_rightPeak));
    }

    private static void CopyWithGain(float[] src, int srcIdx, float[] dst, int dstIdx, int sampleCount, float gain)
    {
        if (gain == 0f)
        {
            Array.Clear(dst, dstIdx, sampleCount);
            return;
        }

        if (MathF.Abs(gain - 1.0f) < 0.0001f)
        {
            Array.Copy(src, srcIdx, dst, dstIdx, sampleCount);
            return;
        }

        for (int i = 0; i < sampleCount; i++)
        {
            dst[dstIdx + i] = src[srcIdx + i] * gain;
        }
    }

    private static double PeakToNormalized(float peak)
    {
        if (peak <= 0.0001f)
        {
            return 0.0;
        }

        double db = 20.0 * Math.Log10(peak);
        return Math.Clamp((db + 60.0) / 60.0, 0.0, 1.0);
    }
}

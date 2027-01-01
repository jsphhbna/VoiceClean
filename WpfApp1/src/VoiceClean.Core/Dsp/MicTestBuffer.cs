using System.Threading;

namespace VoiceClean.Core.Dsp;

/// <summary>
/// Pre-allocated fixed-size in-memory recorder for the built-in 5-second zero-feedback mic test.
/// Holds separate mono Raw (INPUT) and Cleaned (OUTPUT) buffers (&lt;= 2 MB total at 48 kHz float32),
/// performs zero disk writes and zero allocations during capture, and frees buffers cleanly on close.
/// </summary>
public sealed class MicTestBuffer
{
    public const double MaxDurationSeconds = 5.0;

    private readonly object _lifecycleLock = new();
    private float[]? _raw;
    private float[]? _cleaned;
    private int _rawSampleRate;
    private int _cleanedSampleRate;
    private int _rawWritten;
    private int _cleanedWritten;
    private float _rawPeak;
    private float _cleanedPeak;
    private int _rawAccepting;
    private int _cleanedAccepting;

    public bool IsRecording => Volatile.Read(ref _rawAccepting) != 0 || Volatile.Read(ref _cleanedAccepting) != 0;

    public int RawSampleRate => Volatile.Read(ref _rawSampleRate);

    public int CleanedSampleRate => Volatile.Read(ref _cleanedSampleRate);

    public int RawCapacity => _raw?.Length ?? 0;

    public int CleanedCapacity => _cleaned?.Length ?? 0;

    public int RawRecordedSamples => Volatile.Read(ref _rawWritten);

    public int CleanedRecordedSamples => Volatile.Read(ref _cleanedWritten);

    public double RecordedSeconds
    {
        get
        {
            var sr = RawSampleRate;
            var rawSec = sr > 0 ? (double)RawRecordedSamples / sr : 0.0;
            var csr = CleanedSampleRate;
            var cleanSec = csr > 0 ? (double)CleanedRecordedSamples / csr : 0.0;
            return Math.Max(rawSec, cleanSec);
        }
    }

    public bool IsFull
    {
        get
        {
            var raw = _raw;
            return raw is not null && raw.Length > 0 && RawRecordedSamples >= raw.Length;
        }
    }

    public float RawPeakDb
    {
        get
        {
            var p = Volatile.Read(ref _rawPeak);
            return p <= 1e-6f ? -120f : 20f * MathF.Log10(p);
        }
    }

    public float CleanedPeakDb
    {
        get
        {
            var p = Volatile.Read(ref _cleanedPeak);
            return p <= 1e-6f ? -120f : 20f * MathF.Log10(p);
        }
    }

    public string LevelHint
    {
        get
        {
            if (RawRecordedSamples == 0)
            {
                return "Press Record (5 s) and speak naturally.";
            }

            var rawDb = RawPeakDb;
            if (rawDb <= -70f)
            {
                return "No signal detected — check mic selection or mute switch.";
            }

            if (rawDb < -30f)
            {
                return $"Quiet input ({rawDb:0.0} dB) — try Loud Mic or check headset/system mic level.";
            }

            return $"Healthy level — Raw {rawDb:0.0} dB · Cleaned {CleanedPeakDb:0.0} dB";
        }
    }

    public void BeginRecording(int rawSampleRate, int cleanedSampleRate)
    {
        var safeRawRate = Math.Clamp(rawSampleRate, 8_000, 48_000);
        var safeCleanRate = Math.Clamp(cleanedSampleRate, 8_000, 48_000);
        var rawCap = (int)Math.Round(safeRawRate * MaxDurationSeconds);
        var cleanCap = (int)Math.Round(safeCleanRate * MaxDurationSeconds);

        lock (_lifecycleLock)
        {
            _raw = new float[rawCap];
            _cleaned = new float[cleanCap];
            Volatile.Write(ref _rawSampleRate, safeRawRate);
            Volatile.Write(ref _cleanedSampleRate, safeCleanRate);
            Volatile.Write(ref _rawWritten, 0);
            Volatile.Write(ref _cleanedWritten, 0);
            Volatile.Write(ref _rawPeak, 0f);
            Volatile.Write(ref _cleanedPeak, 0f);
            Volatile.Write(ref _rawAccepting, 1);
            Volatile.Write(ref _cleanedAccepting, 1);
        }
    }

    public void StopRecording()
    {
        Volatile.Write(ref _rawAccepting, 0);
        Volatile.Write(ref _cleanedAccepting, 0);
    }

    /// <summary>
    /// Zero-allocation audio-thread write for raw mono capture audio.
    /// </summary>
    public void WriteRaw(ReadOnlySpan<float> samples)
    {
        if (Volatile.Read(ref _rawAccepting) == 0 || samples.IsEmpty)
        {
            return;
        }

        var buf = Volatile.Read(ref _raw);
        if (buf is null)
        {
            return;
        }

        var offset = Volatile.Read(ref _rawWritten);
        var remaining = buf.Length - offset;
        if (remaining <= 0)
        {
            Volatile.Write(ref _rawAccepting, 0);
            return;
        }

        var count = Math.Min(samples.Length, remaining);
        var peak = Volatile.Read(ref _rawPeak);
        for (var i = 0; i < count; i++)
        {
            var s = float.IsFinite(samples[i]) ? samples[i] : 0f;
            buf[offset + i] = s;
            var a = MathF.Abs(s);
            if (a > peak) peak = a;
        }

        Volatile.Write(ref _rawPeak, peak);
        var nextOffset = offset + count;
        Volatile.Write(ref _rawWritten, nextOffset);
        if (nextOffset >= buf.Length)
        {
            Volatile.Write(ref _rawAccepting, 0);
        }
    }

    /// <summary>
    /// Zero-allocation audio-thread write for processed/cleaned mono output audio.
    /// Tracks capacity independently from Raw so the ~40 ms delayed Cleaned tail finishes cleanly.
    /// </summary>
    public void WriteCleaned(ReadOnlySpan<float> samples)
    {
        if (Volatile.Read(ref _cleanedAccepting) == 0 || samples.IsEmpty)
        {
            return;
        }

        var buf = Volatile.Read(ref _cleaned);
        if (buf is null)
        {
            return;
        }

        var offset = Volatile.Read(ref _cleanedWritten);
        var remaining = buf.Length - offset;
        if (remaining <= 0)
        {
            Volatile.Write(ref _cleanedAccepting, 0);
            return;
        }

        var count = Math.Min(samples.Length, remaining);
        var peak = Volatile.Read(ref _cleanedPeak);
        for (var i = 0; i < count; i++)
        {
            var s = float.IsFinite(samples[i]) ? samples[i] : 0f;
            buf[offset + i] = s;
            var a = MathF.Abs(s);
            if (a > peak) peak = a;
        }

        Volatile.Write(ref _cleanedPeak, peak);
        var nextOffset = offset + count;
        Volatile.Write(ref _cleanedWritten, nextOffset);
        if (nextOffset >= buf.Length)
        {
            Volatile.Write(ref _cleanedAccepting, 0);
        }
    }

    public float[] SnapshotRaw()
    {
        lock (_lifecycleLock)
        {
            if (_raw is null || _rawWritten <= 0) return [];
            var copy = new float[_rawWritten];
            Array.Copy(_raw, copy, _rawWritten);
            return copy;
        }
    }

    public float[] SnapshotCleaned()
    {
        lock (_lifecycleLock)
        {
            if (_cleaned is null || _cleanedWritten <= 0) return [];
            var copy = new float[_cleanedWritten];
            Array.Copy(_cleaned, copy, _cleanedWritten);
            return copy;
        }
    }

    public void ClearAndFree()
    {
        StopRecording();
        lock (_lifecycleLock)
        {
            if (_raw is not null) Array.Clear(_raw);
            if (_cleaned is not null) Array.Clear(_cleaned);
            _raw = null;
            _cleaned = null;
            Volatile.Write(ref _rawWritten, 0);
            Volatile.Write(ref _cleanedWritten, 0);
            Volatile.Write(ref _rawPeak, 0f);
            Volatile.Write(ref _cleanedPeak, 0f);
        }
    }
}

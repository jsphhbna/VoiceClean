namespace VoiceClean.Core.Dsp;

/// <summary>
/// Safe silence idle-skip gate for AI denoiser pipelines:
/// - Tracks RMS and peak of each incoming frame.
/// - After ~280 ms of continuous near-digital silence (&lt; -65 dBFS RMS and &lt; -55 dBFS peak),
///   signals idle so ONNX inference is skipped completely (0% AI CPU while quiet).
/// - Wakes up immediately on the very first active frame so speech onsets are never clipped.
/// </summary>
public sealed class SilenceIdleGate
{
    public const float SilenceRmsThreshold = 0.0005623413f;  // -65 dBFS RMS
    public const float WakePeakThreshold = 0.0017782794f;    // -55 dBFS peak (catches sharp plosives immediately)

    private double _silenceHoldSeconds;
    private double _silentAccumSeconds;
    private double _idleDurationSeconds;
    private bool _isIdle;

    public SilenceIdleGate(double silenceHoldSeconds = 0.280)
    {
        _silenceHoldSeconds = Math.Max(0.05, silenceHoldSeconds);
    }

    public bool IsIdle => _isIdle;

    public double IdleDurationSeconds => _idleDurationSeconds;

    public void Configure(double silenceHoldSeconds = 0.280)
    {
        _silenceHoldSeconds = Math.Max(0.05, silenceHoldSeconds);
        Reset();
    }

    public void Reset()
    {
        _silentAccumSeconds = 0.0;
        _idleDurationSeconds = 0.0;
        _isIdle = false;
    }

    /// <summary>
    /// Evaluates one audio frame. Returns <c>true</c> if AI inference should run,
    /// or <c>false</c> if the frame is inside sustained near-digital silence and may skip ONNX.
    /// Sets <paramref name="wokeFromLongIdle"/> if idle lasted &gt; 1.0 s (safe to reset RNN state).
    /// </summary>
    public bool ShouldRunInference(ReadOnlySpan<float> frame, double frameDurationSeconds, out bool wokeFromLongIdle)
    {
        wokeFromLongIdle = false;
        if (frame.IsEmpty)
        {
            return false;
        }

        double sumSq = 0.0;
        float maxAbs = 0.0f;
        for (var i = 0; i < frame.Length; i++)
        {
            var x = frame[i];
            if (!float.IsFinite(x))
            {
                continue;
            }

            var ax = MathF.Abs(x);
            if (ax > maxAbs)
            {
                maxAbs = ax;
            }

            sumSq += (double)x * x;
        }

        var rms = Math.Sqrt(sumSq / frame.Length);
        var isActive = rms >= SilenceRmsThreshold || maxAbs >= WakePeakThreshold;

        if (isActive)
        {
            if (_isIdle && _idleDurationSeconds > 1.0)
            {
                wokeFromLongIdle = true;
            }

            _isIdle = false;
            _silentAccumSeconds = 0.0;
            _idleDurationSeconds = 0.0;
            return true;
        }

        var dt = Math.Max(0.0, frameDurationSeconds);
        if (_isIdle)
        {
            _idleDurationSeconds += dt;
            return false;
        }

        _silentAccumSeconds += dt;
        if (_silentAccumSeconds >= _silenceHoldSeconds)
        {
            _isIdle = true;
            _idleDurationSeconds = 0.0;
            return false;
        }

        return true;
    }
}

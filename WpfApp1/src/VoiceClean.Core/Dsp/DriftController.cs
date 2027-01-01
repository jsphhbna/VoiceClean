namespace VoiceClean.Core.Dsp;

/// <summary>
/// PI-smoothed clock-drift controller maintaining target ring-buffer fill ratio
/// without audible pitch shifts. Output skew feeds <see cref="StreamingResampler"/>.
/// </summary>
public sealed class DriftController
{
    private readonly double _kp;
    private readonly double _ki;
    private readonly double _maxSkew;
    private readonly double _targetFill;
    private double _smoothedError;
    private double _integral;

    public DriftController(
        double targetFill = 0.5,
        double kp = 0.0012,
        double ki = 0.00002,
        double maxSkew = StreamingResampler.DefaultMaxSkew)
    {
        _targetFill = Math.Clamp(targetFill, 0.05, 0.90);
        _kp = kp;
        _ki = ki;
        _maxSkew = maxSkew;
    }

    public double CurrentSkew { get; private set; }

    public const double DefaultSmoothingTauSeconds = 0.25;

    public double Update(double fillRatio, double deltaSeconds)
    {
        var error = Math.Clamp(fillRatio, 0.0, 1.0) - _targetFill;
        // Time-scaled exponential smoothing keeps jitter rejection identical across
        // 10 ms (DPDFNet2), 16 ms (GTCRN), and 20 ms (sleep/bypass) chunk intervals.
        var dt = Math.Clamp(deltaSeconds, 0.0, 0.5);
        var alpha = dt > 0.0 ? 1.0 - Math.Exp(-dt / DefaultSmoothingTauSeconds) : 0.0;
        _smoothedError += alpha * (error - _smoothedError);

        _integral = Math.Clamp(_integral + (_smoothedError * dt), -5.0, 5.0);
        var skew = (_kp * _smoothedError) + (_ki * _integral);
        CurrentSkew = Math.Clamp(skew, -_maxSkew, _maxSkew);
        return CurrentSkew;
    }

    public void Reset()
    {
        _smoothedError = 0.0;
        _integral = 0.0;
        CurrentSkew = 0.0;
    }
}

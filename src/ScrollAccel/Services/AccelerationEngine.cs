using ScrollAccel.Models;

namespace ScrollAccel.Services;

internal readonly record struct ScrollComputeResult(
    double TargetDelta,
    double SpeedClicksPerSec,
    double Multiplier,
    double LinesScrolled = 0.0);

internal sealed class AccelerationEngine
{
    public const double ReferenceMaxSpeedClicksPerSec = 15.0;
    public const int StandardWheelDelta = 120;
    private const double ResetIdleSeconds = 0.40;
    private const double MinTickIntervalSeconds = 0.004;
    private const double MaxInstantRate = 60.0;
    private const double RateEmaAlpha = 0.45;

    private long _lastTimestampTicks;
    private bool _hasLastTick;
    private int _lastDirection;
    private double _smoothedSpeed;

    public static double ComputeMultiplier(
        double speedClicksPerSec,
        double speedThreshold,
        double accelerationCurve,
        double maxAcceleration)
    {
        if (!double.IsFinite(speedClicksPerSec) ||
            !double.IsFinite(speedThreshold) ||
            !double.IsFinite(accelerationCurve) ||
            !double.IsFinite(maxAcceleration))
        {
            return 1.0;
        }

        if (maxAcceleration <= 1.0 || speedClicksPerSec <= speedThreshold || speedThreshold >= ReferenceMaxSpeedClicksPerSec)
            return 1.0;

        if (speedClicksPerSec >= ReferenceMaxSpeedClicksPerSec)
            return maxAcceleration;

        double span = ReferenceMaxSpeedClicksPerSec - speedThreshold;
        double num = speedClicksPerSec - speedThreshold;
        if (!double.IsFinite(span) || !double.IsFinite(num) || span <= 0.0)
            return 1.0;

        double t = Math.Clamp(num / span, 0.0, 1.0);
        double curve = Math.Clamp(accelerationCurve, 1.0, 5.0);
        return curve == 1.0
            ? 1.0 + (maxAcceleration - 1.0) * t
            : 1.0 + (maxAcceleration - 1.0) * Math.Pow(t, curve);
    }

    public ScrollComputeResult ProcessWheelTick(
        int rawDelta,
        long timestampTicks,
        long stopwatchFrequency,
        AppSettings settings,
        int systemWheelScrollLines)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (rawDelta == 0)
            return new ScrollComputeResult(0, 0, 1.0, 0.0);

        int direction = rawDelta > 0 ? 1 : -1;
        double notches = Math.Abs((long)rawDelta) / (double)StandardWheelDelta;

        if (!_hasLastTick || direction != _lastDirection || stopwatchFrequency <= 0)
        {
            _smoothedSpeed = 0.0;
        }
        else
        {
            double dt = (timestampTicks - _lastTimestampTicks) / (double)stopwatchFrequency;
            if (dt > ResetIdleSeconds || dt < 0)
            {
                _smoothedSpeed = 0.0;
            }
            else
            {
                double effectiveDt = Math.Max(dt, MinTickIntervalSeconds);
                double instantRate = Math.Min(notches / effectiveDt, MaxInstantRate);
                _smoothedSpeed = _smoothedSpeed <= 0.001
                    ? instantRate
                    : (_smoothedSpeed * (1.0 - RateEmaAlpha)) + (instantRate * RateEmaAlpha);
            }
        }

        _lastTimestampTicks = timestampTicks;
        _hasLastTick = true;
        _lastDirection = direction;

        double multiplier = ComputeMultiplier(
            _smoothedSpeed,
            settings.SpeedThreshold,
            settings.AccelerationCurve,
            settings.MaxAcceleration);

        int effectiveSystemLines = systemWheelScrollLines > 0 ? systemWheelScrollLines : 3;
        double deltaPerLine = StandardWheelDelta / (double)effectiveSystemLines;
        double safeLinesPerWheelTick = double.IsFinite(settings.LinesPerWheelTick)
            ? Math.Clamp(settings.LinesPerWheelTick, 1.0, 10.0)
            : 1.0;
        double linesScrolled = notches * safeLinesPerWheelTick * multiplier;
        int outputDirection = settings.InvertScroll ? -direction : direction;
        double targetDelta = outputDirection * linesScrolled * deltaPerLine;

        return new ScrollComputeResult(targetDelta, _smoothedSpeed, multiplier, linesScrolled);
    }

    public void Reset()
    {
        _lastTimestampTicks = 0;
        _hasLastTick = false;
        _lastDirection = 0;
        _smoothedSpeed = 0.0;
    }
}

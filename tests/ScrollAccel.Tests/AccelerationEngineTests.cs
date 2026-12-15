using System.Diagnostics;
using ScrollAccel.Models;
using ScrollAccel.Services;
using Xunit;

namespace ScrollAccel.Tests;

public sealed class AccelerationEngineTests
{
    [Fact]
    public void ComputeMultiplier_AtOrBelowThreshold_ReturnsOne()
    {
        Assert.Equal(1.0, AccelerationEngine.ComputeMultiplier(0.0, 3, 2.10, 6.0));
        Assert.Equal(1.0, AccelerationEngine.ComputeMultiplier(3.0, 3, 2.10, 6.0));
    }

    [Fact]
    public void ComputeMultiplier_AtReferenceMaxSpeed_ReachesMaxAccelerationUpTo12x()
    {
        double maxSpeed = AccelerationEngine.ReferenceMaxSpeedClicksPerSec;
        double m6 = AccelerationEngine.ComputeMultiplier(maxSpeed, 3, 2.10, 6.0);
        double m12 = AccelerationEngine.ComputeMultiplier(maxSpeed, 3, 5.00, 12.0);
        double mAbove = AccelerationEngine.ComputeMultiplier(40.0, 3, 5.00, 12.0);

        Assert.Equal(6.0, m6, 5);
        Assert.Equal(12.0, m12, 5);
        Assert.Equal(12.0, mAbove, 5);
    }

    [Fact]
    public void ComputeMultiplier_HigherCurveExponentProducesLowerMidpointMultiplier()
    {
        double midpoint = (3.0 + AccelerationEngine.ReferenceMaxSpeedClicksPerSec) / 2.0;
        double linear = AccelerationEngine.ComputeMultiplier(midpoint, 3, 1.00, 12.0);
        double steep = AccelerationEngine.ComputeMultiplier(midpoint, 3, 5.00, 12.0);

        Assert.True(linear > steep);
        Assert.Equal(6.5, linear, 2);
    }

    [Fact]
    public void ProcessWheelTick_SingleTickAndDirectionReversalResetToBaseline()
    {
        var engine = new AccelerationEngine();
        var settings = AppSettings.CreateDefaults();
        long freq = Stopwatch.Frequency;
        long t0 = 100 * freq;

        // First isolated tick -> 1.0x multiplier, 1 line = 40 delta when system lines = 3
        var r1 = engine.ProcessWheelTick(-120, t0, freq, settings, 3);
        Assert.Equal(1.0, r1.Multiplier, 3);
        Assert.Equal(-40.0, r1.TargetDelta, 3);
        Assert.Equal(1.0, r1.LinesScrolled, 3);

        // Rapid same-direction ticks -> speed ramps up and multiplier > 1
        var r2 = engine.ProcessWheelTick(-120, t0 + (long)(0.05 * freq), freq, settings, 3);
        Assert.True(r2.Multiplier > 1.0);
        Assert.True(r2.LinesScrolled > 1.0);

        // Direction reversal -> immediately resets back to 1.0x
        var r3 = engine.ProcessWheelTick(120, t0 + (long)(0.08 * freq), freq, settings, 3);
        Assert.Equal(1.0, r3.Multiplier, 3);
        Assert.Equal(40.0, r3.TargetDelta, 3);
        Assert.Equal(1.0, r3.LinesScrolled, 3);
    }

    [Fact]
    public void ProcessWheelTick_IdleGapResetsSpeed()
    {
        var engine = new AccelerationEngine();
        var settings = AppSettings.CreateDefaults();
        long freq = Stopwatch.Frequency;
        long t0 = 100 * freq;

        engine.ProcessWheelTick(120, t0, freq, settings, 3);
        var fast = engine.ProcessWheelTick(120, t0 + (long)(0.05 * freq), freq, settings, 3);
        Assert.True(fast.Multiplier > 1.0);

        // After 500ms idle, speed resets
        var afterIdle = engine.ProcessWheelTick(120, t0 + (long)(0.60 * freq), freq, settings, 3);
        Assert.Equal(1.0, afterIdle.Multiplier, 3);
    }

    [Fact]
    public void ComputeMultiplier_NonFiniteInputs_ReturnsOne()
    {
        Assert.Equal(1.0, AccelerationEngine.ComputeMultiplier(double.NaN, 3, 2.1, 6.0));
        Assert.Equal(1.0, AccelerationEngine.ComputeMultiplier(10.0, double.NaN, 2.1, 6.0));
        Assert.Equal(1.0, AccelerationEngine.ComputeMultiplier(10.0, 3, double.NaN, 6.0));
        Assert.Equal(1.0, AccelerationEngine.ComputeMultiplier(10.0, 3, 2.1, double.PositiveInfinity));
    }

    [Fact]
    public void ProcessWheelTick_NonPositiveFrequency_DoesNotProduceNaN()
    {
        var engine = new AccelerationEngine();
        var settings = AppSettings.CreateDefaults();

        var r1 = engine.ProcessWheelTick(120, 1000, 0, settings, 3);
        var r2 = engine.ProcessWheelTick(120, 2000, 0, settings, 3);

        Assert.Equal(1.0, r1.Multiplier, 5);
        Assert.Equal(1.0, r2.Multiplier, 5);
        Assert.True(double.IsFinite(r2.TargetDelta));
    }

    [Fact]
    public void ProcessWheelTick_IntMinValueDelta_DoesNotOverflow()
    {
        var engine = new AccelerationEngine();
        var settings = AppSettings.CreateDefaults();

        var result = engine.ProcessWheelTick(int.MinValue, 1000, Stopwatch.Frequency, settings, 3);

        Assert.True(double.IsFinite(result.TargetDelta));
        Assert.True(double.IsFinite(result.LinesScrolled));
        Assert.True(result.TargetDelta < 0);
    }

    [Fact]
    public void ComputeMultiplier_LinearCurveAndMaxSpeed_MatchesExactValues()
    {
        double midpoint = (3.0 + AccelerationEngine.ReferenceMaxSpeedClicksPerSec) / 2.0;
        Assert.Equal(6.5, AccelerationEngine.ComputeMultiplier(midpoint, 3, 1.0, 12.0), 6);
        Assert.Equal(12.0, AccelerationEngine.ComputeMultiplier(AccelerationEngine.ReferenceMaxSpeedClicksPerSec, 3, 2.5, 12.0), 6);
    }

    [Fact]
    public void ProcessWheelTick_ZeroDelta_ReturnsBaselineZeroResult()
    {
        var engine = new AccelerationEngine();
        var result = engine.ProcessWheelTick(0, 1000, Stopwatch.Frequency, AppSettings.CreateDefaults(), 3);

        Assert.Equal(0.0, result.TargetDelta);
        Assert.Equal(0.0, result.SpeedClicksPerSec);
        Assert.Equal(1.0, result.Multiplier);
        Assert.Equal(0.0, result.LinesScrolled);
    }

    [Fact]
    public void ProcessWheelTick_FirstTickAtZeroTimestamp_StillAcceleratesSubsequentTick()
    {
        var engine = new AccelerationEngine();
        var settings = AppSettings.CreateDefaults();
        long freq = Stopwatch.Frequency;

        var first = engine.ProcessWheelTick(120, 0, freq, settings, 3);
        Assert.Equal(1.0, first.Multiplier, 5);

        var second = engine.ProcessWheelTick(120, (long)(0.04 * freq), freq, settings, 3);
        Assert.True(second.Multiplier > 1.0);
        Assert.True(second.SpeedClicksPerSec > 0.0);
    }

    [Fact]
    public void ProcessWheelTick_NonMonotonicTimestampAndReset_ClearSmoothedSpeed()
    {
        var engine = new AccelerationEngine();
        var settings = AppSettings.CreateDefaults();
        long freq = Stopwatch.Frequency;
        long t0 = 100 * freq;

        engine.ProcessWheelTick(120, t0, freq, settings, 3);
        var fast = engine.ProcessWheelTick(120, t0 + (long)(0.04 * freq), freq, settings, 3);
        Assert.True(fast.Multiplier > 1.0);

        // Non-monotonic dt < 0 resets speed
        var backward = engine.ProcessWheelTick(120, t0 + (long)(0.01 * freq), freq, settings, 3);
        Assert.Equal(1.0, backward.Multiplier, 5);

        // Build speed again, then Reset() clears speed even if next tick is close in time
        engine.ProcessWheelTick(120, t0 + (long)(0.05 * freq), freq, settings, 3);
        engine.Reset();
        var afterReset = engine.ProcessWheelTick(120, t0 + (long)(0.08 * freq), freq, settings, 3);
        Assert.Equal(1.0, afterReset.Multiplier, 5);
    }

    [Fact]
    public void ProcessWheelTick_InvalidSystemLinesAndUnnormalizedLinesPerWheelTick_AreGuarded()
    {
        var engine = new AccelerationEngine();
        var extremeSettings = new AppSettings
        {
            LinesPerWheelTick = double.NaN
        };

        // Invalid systemWheelScrollLines (<= 0) falls back to 3 (40 delta per line), NaN LinesPerWheelTick falls back to 1.0
        var rNan = engine.ProcessWheelTick(120, 1000, Stopwatch.Frequency, extremeSettings, 0);
        Assert.Equal(40.0, rNan.TargetDelta, 5);
        Assert.Equal(1.0, rNan.LinesScrolled, 5);

        extremeSettings.LinesPerWheelTick = 1e9;
        var rClamped = engine.ProcessWheelTick(-120, 2000, Stopwatch.Frequency, extremeSettings, -2);
        Assert.Equal(-400.0, rClamped.TargetDelta, 5);
        Assert.Equal(10.0, rClamped.LinesScrolled, 5);
    }

    [Fact]
    public void ComputeMultiplier_ExtremeNegativeThresholdAndBoundaryParams_ReturnsFiniteValue()
    {
        double mExtremeNeg = AccelerationEngine.ComputeMultiplier(10.0, -double.MaxValue, 2.0, 6.0);
        Assert.True(double.IsFinite(mExtremeNeg));
        Assert.InRange(mExtremeNeg, 1.0, 6.0);

        Assert.Equal(1.0, AccelerationEngine.ComputeMultiplier(10.0, 3.0, 2.0, 1.0));
        Assert.Equal(1.0, AccelerationEngine.ComputeMultiplier(10.0, 3.0, 2.0, 0.5));
        Assert.Equal(1.0, AccelerationEngine.ComputeMultiplier(20.0, 15.0, 2.0, 6.0));
    }

    [Fact]
    public void ProcessWheelTick_MultiTickEmaAndSubDetentDelta_ConvergeWithoutNaN()
    {
        var engine = new AccelerationEngine();
        var settings = AppSettings.CreateDefaults();
        long freq = Stopwatch.Frequency;
        long t = 100 * freq;

        // Sub-detent ticks 20ms apart should build smoothed speed via EMA cleanly
        var r1 = engine.ProcessWheelTick(30, t, freq, settings, 3);
        var r2 = engine.ProcessWheelTick(30, t + (long)(0.02 * freq), freq, settings, 3);
        var r3 = engine.ProcessWheelTick(30, t + (long)(0.02 * freq), freq, settings, 3); // dt == 0 clamps to MinTickIntervalSeconds

        Assert.Equal(1.0, r1.Multiplier, 5);
        Assert.True(r2.SpeedClicksPerSec > 0.0);
        Assert.True(double.IsFinite(r3.TargetDelta));
        Assert.True(r3.SpeedClicksPerSec >= r2.SpeedClicksPerSec);
    }

    [Fact]
    public void ProcessWheelTick_InvertScroll_NegatesTargetDeltaAndPreservesRampAndLinesScrolled()
    {
        var engine = new AccelerationEngine();
        var settings = AppSettings.CreateDefaults();
        settings.InvertScroll = true;
        long freq = Stopwatch.Frequency;
        long t0 = 100 * freq;

        // Raw +120 (scroll up) -> inverted -40.0 delta, LinesScrolled stays positive
        var r1 = engine.ProcessWheelTick(120, t0, freq, settings, 3);
        Assert.Equal(1.0, r1.Multiplier, 5);
        Assert.Equal(-40.0, r1.TargetDelta, 5);
        Assert.Equal(1.0, r1.LinesScrolled, 5);

        // Rapid second tick in same physical direction -> accelerates while staying inverted
        var r2 = engine.ProcessWheelTick(120, t0 + (long)(0.05 * freq), freq, settings, 3);
        Assert.True(r2.Multiplier > 1.0);
        Assert.True(r2.TargetDelta < -40.0);
        Assert.True(r2.LinesScrolled > 1.0);

        // Physical direction reversal (-120) -> resets to 1.0x and emits +40.0
        var r3 = engine.ProcessWheelTick(-120, t0 + (long)(0.08 * freq), freq, settings, 3);
        Assert.Equal(1.0, r3.Multiplier, 5);
        Assert.Equal(40.0, r3.TargetDelta, 5);
        Assert.Equal(1.0, r3.LinesScrolled, 5);
    }
}

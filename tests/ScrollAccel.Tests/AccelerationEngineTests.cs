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
}

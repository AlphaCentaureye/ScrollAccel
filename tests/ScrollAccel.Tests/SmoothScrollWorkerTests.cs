using ScrollAccel.Services;
using Xunit;

namespace ScrollAccel.Tests;

[Collection("SequentialTiming")]
public sealed class SmoothScrollWorkerTests
{
    [Fact]
    public void Submit_DirectMode_EmitsExactAccumulatedIntegers()
    {
        int totalEmitted = 0;
        using var worker = new SmoothScrollWorker(delta => Interlocked.Add(ref totalEmitted, delta));

        worker.Submit(40.5, enableSmoothMomentum: false, glideDurationMs: 200);
        worker.Submit(40.5, enableSmoothMomentum: false, glideDurationMs: 200);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref totalEmitted) < 81 && DateTime.UtcNow < deadline)
            Thread.Sleep(10);

        Assert.Equal(81, Volatile.Read(ref totalEmitted));
    }

    [Fact]
    public void Submit_SmoothMode_CompletesWithinGlideDuration()
    {
        int totalEmitted = 0;
        using var worker = new SmoothScrollWorker(delta => Interlocked.Add(ref totalEmitted, delta));

        worker.Submit(120.0, enableSmoothMomentum: true, glideDurationMs: 60);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref totalEmitted) < 120 && DateTime.UtcNow < deadline)
            Thread.Sleep(15);

        Assert.Equal(120, Volatile.Read(ref totalEmitted));
    }

    [Fact]
    public void Submit_SmoothMode_FastSpeedHasLongerMomentumThanSlowSpeed()
    {
        int slowTotal = 0;
        using var slowReady = new ManualResetEventSlim(false);
        using var slowDone = new ManualResetEventSlim(false);
        using var slowWorker = new SmoothScrollWorker(delta =>
        {
            int total = Interlocked.Add(ref slowTotal, delta);
            if (total >= 1)
                slowReady.Set();
            if (total >= 121)
                slowDone.Set();
        });

        int fastTotal = 0;
        using var fastReady = new ManualResetEventSlim(false);
        using var fastWorker = new SmoothScrollWorker(delta =>
        {
            if (Interlocked.Add(ref fastTotal, delta) >= 1)
                fastReady.Set();
        });

        // Warm up worker OS threads before timing slow vs fast glide duration
        slowWorker.Submit(1.0, enableSmoothMomentum: false, glideDurationMs: 0);
        fastWorker.Submit(1.0, enableSmoothMomentum: false, glideDurationMs: 0);
        Assert.True(slowReady.Wait(2000));
        Assert.True(fastReady.Wait(2000));

        fastWorker.Submit(120.0, enableSmoothMomentum: true, glideDurationMs: 300, speedClicksPerSec: 15.0);
        slowWorker.Submit(120.0, enableSmoothMomentum: true, glideDurationMs: 300, speedClicksPerSec: 0.0);

        Assert.True(slowDone.Wait(2000));
        int fastAtSlowDone = Volatile.Read(ref fastTotal);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref fastTotal) < 121 && DateTime.UtcNow < deadline)
            Thread.Sleep(15);

        Assert.Equal(121, Volatile.Read(ref slowTotal));
        Assert.InRange(fastAtSlowDone, 1, 120);
        Assert.Equal(121, Volatile.Read(ref fastTotal));
    }

    [Fact]
    public async Task Submit_ConcurrentWithDispose_DoesNotThrow()
    {
        var worker = new SmoothScrollWorker(_ => { });

        var submitTask = Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                worker.Submit(40.0, enableSmoothMomentum: i % 2 == 0, glideDurationMs: 60);
            }
        });

        await Task.Delay(5).ConfigureAwait(true);
        worker.Dispose();
        await submitTask.ConfigureAwait(true);
    }

    [Fact]
    public void Submit_DirectMode_DirectionReversalClearsPriorRemainder()
    {
        int totalEmitted = 0;
        using var worker = new SmoothScrollWorker(delta => Interlocked.Add(ref totalEmitted, delta));

        // 0.9 stays buffered as remainder; reversing direction should discard it rather than offsetting -120 to -119
        worker.Submit(0.9, enableSmoothMomentum: false, glideDurationMs: 0);
        worker.Submit(-120.0, enableSmoothMomentum: false, glideDurationMs: 0);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref totalEmitted) > -120 && DateTime.UtcNow < deadline)
            Thread.Sleep(10);

        Assert.Equal(-120, Volatile.Read(ref totalEmitted));
    }

    [Fact]
    public void Submit_SmoothMode_MoreThanMaxSlots_FoldsRemainderAndCompletes()
    {
        int totalEmitted = 0;
        using var worker = new SmoothScrollWorker(delta => Interlocked.Add(ref totalEmitted, delta));

        for (int i = 0; i < 40; i++)
        {
            worker.Submit(10.0, enableSmoothMomentum: true, glideDurationMs: 40, speedClicksPerSec: 10.0);
        }

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref totalEmitted) < 400 && DateTime.UtcNow < deadline)
            Thread.Sleep(15);

        Assert.Equal(400, Volatile.Read(ref totalEmitted));
    }

    [Fact]
    public void CancelPending_StopsActiveSmoothGlide()
    {
        int totalEmitted = 0;
        using var firstFrameSeen = new ManualResetEventSlim(false);
        using var releaseFrame = new ManualResetEventSlim(false);
        using var worker = new SmoothScrollWorker(delta =>
        {
            Interlocked.Add(ref totalEmitted, delta);
            firstFrameSeen.Set();
            releaseFrame.Wait(2000);
        });

        worker.Submit(1000.0, enableSmoothMomentum: true, glideDurationMs: 300, speedClicksPerSec: 15.0);
        Assert.True(firstFrameSeen.Wait(2000));

        worker.CancelPending();
        int afterCancel = Volatile.Read(ref totalEmitted);
        releaseFrame.Set();

        Thread.Sleep(60);
        int afterWait = Volatile.Read(ref totalEmitted);

        Assert.Equal(afterCancel, afterWait);
        Assert.InRange(afterWait, 1, 999);
    }

    [Fact]
    public void Submit_DirectMode_ExtremePositiveDeltaClampsWithoutWraparound()
    {
        long totalEmitted = 0;
        using var worker = new SmoothScrollWorker(delta => Interlocked.Add(ref totalEmitted, delta));

        worker.Submit((double)int.MaxValue + 5000.0, enableSmoothMomentum: false, glideDurationMs: 0);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref totalEmitted) == 0 && DateTime.UtcNow < deadline)
            Thread.Sleep(10);

        Assert.Equal(int.MaxValue, Volatile.Read(ref totalEmitted));
    }

    [Fact]
    public void Submit_DirectMode_DirectionReversalWhilePendingDeltaQueued_DiscardsOldDirection()
    {
        using var firstInjectionStarted = new ManualResetEventSlim(false);
        using var releaseFirstInjection = new ManualResetEventSlim(false);
        var emitted = new List<int>();
        object listLock = new();
        int callCount = 0;

        using var worker = new SmoothScrollWorker(delta =>
        {
            if (Interlocked.Increment(ref callCount) == 1)
            {
                firstInjectionStarted.Set();
                releaseFirstInjection.Wait(2000);
            }

            lock (listLock)
                emitted.Add(delta);
        });

        // First submit wakes worker and blocks inside callback
        worker.Submit(10.0, enableSmoothMomentum: false, glideDurationMs: 0);
        Assert.True(firstInjectionStarted.Wait(2000));

        // Queue positive delta while worker is blocked, then immediately reverse direction
        worker.Submit(240.0, enableSmoothMomentum: false, glideDurationMs: 0);
        worker.Submit(-120.0, enableSmoothMomentum: false, glideDurationMs: 0);

        releaseFirstInjection.Set();

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            lock (listLock)
            {
                if (emitted.Contains(-120))
                    break;
            }
            Thread.Sleep(10);
        }

        lock (listLock)
        {
            Assert.Equal([10, -120], emitted);
        }
    }

    [Fact]
    public void Submit_SmoothMode_MidGlideDirectionReversal_CancelsOpposingMomentum()
    {
        int positiveEmitted = 0;
        int negativeEmitted = 0;
        using var positiveSeen = new ManualResetEventSlim(false);
        using var worker = new SmoothScrollWorker(delta =>
        {
            if (delta > 0)
            {
                Interlocked.Add(ref positiveEmitted, delta);
                positiveSeen.Set();
            }
            else
            {
                Interlocked.Add(ref negativeEmitted, delta);
            }
        });

        worker.Submit(1000.0, enableSmoothMomentum: true, glideDurationMs: 300, speedClicksPerSec: 15.0);
        Assert.True(positiveSeen.Wait(2000));
        worker.Submit(-120.0, enableSmoothMomentum: true, glideDurationMs: 60, speedClicksPerSec: 0.0);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref negativeEmitted) > -120 && DateTime.UtcNow < deadline)
            Thread.Sleep(15);

        Assert.Equal(-120, Volatile.Read(ref negativeEmitted));
        Assert.InRange(Volatile.Read(ref positiveEmitted), 1, 999);
    }

    [Fact]
    public void Submit_ModeTransitions_SmoothToDirectAndBack_ResetPriorRemainder()
    {
        int totalEmitted = 0;
        int callCount = 0;
        using var firstSmoothStarted = new ManualResetEventSlim(false);
        using var releaseFirstSmooth = new ManualResetEventSlim(false);
        using var worker = new SmoothScrollWorker(delta =>
        {
            Interlocked.Add(ref totalEmitted, delta);
            if (Interlocked.Increment(ref callCount) == 1)
            {
                firstSmoothStarted.Set();
                releaseFirstSmooth.Wait(2000);
            }
        });

        worker.Submit(500.0, enableSmoothMomentum: true, glideDurationMs: 300, speedClicksPerSec: 15.0);
        Assert.True(firstSmoothStarted.Wait(2000));
        int beforeSwitch = Volatile.Read(ref totalEmitted);

        // Switching to Direct Mode clears active smooth impulses while first frame callback is paused
        worker.Submit(60.0, enableSmoothMomentum: false, glideDurationMs: 0);
        releaseFirstSmooth.Set();

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref totalEmitted) < beforeSwitch + 60 && DateTime.UtcNow < deadline)
            Thread.Sleep(10);

        Thread.Sleep(50);
        int afterDirect = Volatile.Read(ref totalEmitted);
        Assert.Equal(beforeSwitch + 60, afterDirect);

        // Switching back to Smooth Mode works cleanly
        worker.Submit(120.0, enableSmoothMomentum: true, glideDurationMs: 40, speedClicksPerSec: 0.0);
        deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref totalEmitted) < afterDirect + 120 && DateTime.UtcNow < deadline)
            Thread.Sleep(10);

        Assert.Equal(afterDirect + 120, Volatile.Read(ref totalEmitted));
    }

    [Fact]
    public void Submit_NonFiniteAndTinyDeltas_AreIgnored_AndThrowingCallbackDoesNotKillWorker()
    {
        int goodEmitted = 0;
        int callIndex = 0;
        using var firstAttempted = new ManualResetEventSlim(false);
        using var worker = new SmoothScrollWorker(delta =>
        {
            if (Interlocked.Increment(ref callIndex) == 1)
            {
                firstAttempted.Set();
                throw new InvalidOperationException("Simulated injection failure");
            }
            Interlocked.Add(ref goodEmitted, delta);
        });

        worker.Submit(double.NaN, enableSmoothMomentum: false, glideDurationMs: 0);
        worker.Submit(double.PositiveInfinity, enableSmoothMomentum: true, glideDurationMs: 60);
        worker.Submit(0.0005, enableSmoothMomentum: false, glideDurationMs: 0);

        // First valid call throws; worker must stay alive for the second valid call
        worker.Submit(40.0, enableSmoothMomentum: false, glideDurationMs: 0);
        Assert.True(firstAttempted.Wait(2000));
        Thread.Sleep(15);

        worker.Submit(80.0, enableSmoothMomentum: false, glideDurationMs: 0);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref goodEmitted) < 80 && DateTime.UtcNow < deadline)
            Thread.Sleep(10);

        Assert.Equal(80, Volatile.Read(ref goodEmitted));
    }

    [Fact]
    public void Submit_SmoothMode_HugeFiniteDelta_ClampsWithoutLeavingHugeRemainder()
    {
        long totalEmitted = 0;
        using var worker = new SmoothScrollWorker(delta => Interlocked.Add(ref totalEmitted, delta));

        worker.Submit(1e20, enableSmoothMomentum: true, glideDurationMs: 20, speedClicksPerSec: 0.0);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref totalEmitted) < int.MaxValue && DateTime.UtcNow < deadline)
            Thread.Sleep(15);

        Assert.Equal(int.MaxValue, Volatile.Read(ref totalEmitted));

        // Subsequent small scroll should emit cleanly without huge leftover remainder
        worker.Submit(-120.0, enableSmoothMomentum: false, glideDurationMs: 0);
        deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref totalEmitted) > (long)int.MaxValue - 120 && DateTime.UtcNow < deadline)
            Thread.Sleep(10);

        Assert.Equal((long)int.MaxValue - 120, Volatile.Read(ref totalEmitted));
    }

    [Fact]
    public void Dispose_IsIdempotentAcrossThreads_AndPostDisposeCallsAreNoOps()
    {
        int totalEmitted = 0;
        using var worker = new SmoothScrollWorker(delta => Interlocked.Add(ref totalEmitted, delta));

        Parallel.For(0, 8, _ => worker.Dispose());
        worker.Submit(120.0, enableSmoothMomentum: false, glideDurationMs: 0);
        worker.CancelPending();

        Thread.Sleep(30);
        Assert.Equal(0, Volatile.Read(ref totalEmitted));
    }

    [Fact]
    public void CancelPending_DirectMode_DiscardsBufferedRemainder()
    {
        int totalEmitted = 0;
        using var worker = new SmoothScrollWorker(delta => Interlocked.Add(ref totalEmitted, delta));

        worker.Submit(0.9, enableSmoothMomentum: false, glideDurationMs: 0);
        worker.CancelPending();
        worker.Submit(-120.0, enableSmoothMomentum: false, glideDurationMs: 0);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref totalEmitted) <= -120, 2000));
        Assert.Equal(-120, Volatile.Read(ref totalEmitted));
    }

    [Theory]
    [InlineData(0.6, 1)]
    [InlineData(0.4, 0)]
    [InlineData(-0.6, -1)]
    [InlineData(-0.4, 0)]
    public void Submit_SmoothMode_EndOfGlideTailRounding_FlushesAtLeastHalf(double delta, int expectedTotal)
    {
        int totalEmitted = 0;
        using var worker = new SmoothScrollWorker(d => Interlocked.Add(ref totalEmitted, d));

        worker.Submit(delta, enableSmoothMomentum: true, glideDurationMs: 15, speedClicksPerSec: 0.0);

        Assert.True(SpinWait.SpinUntil(
            () => worker.IsIdleForTest && (expectedTotal == 0 || Volatile.Read(ref totalEmitted) == expectedTotal),
            2000));
        if (expectedTotal == 0)
            Thread.Sleep(25);

        Assert.Equal(expectedTotal, Volatile.Read(ref totalEmitted));
    }

    [Fact]
    public void Submit_SmoothMode_ExtremeGlideDurationAndInvalidSpeed_ClampSafely()
    {
        int totalEmitted = 0;
        using var worker = new SmoothScrollWorker(d => Interlocked.Add(ref totalEmitted, d));

        worker.Submit(60.0, enableSmoothMomentum: true, glideDurationMs: 1, speedClicksPerSec: double.NaN);
        worker.Submit(60.0, enableSmoothMomentum: true, glideDurationMs: 999, speedClicksPerSec: double.PositiveInfinity);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref totalEmitted) >= 120, 2000));
        Assert.Equal(120, Volatile.Read(ref totalEmitted));
    }

    [Fact]
    public void CancelPending_BetweenStepAndInject_SuppressesStaleEmission()
    {
        int emittedCount = 0;
        using var enteredBeforeInject = new ManualResetEventSlim(false);
        using var allowProceed = new ManualResetEventSlim(false);
        using var worker = new SmoothScrollWorker(_ => Interlocked.Increment(ref emittedCount));

        worker.BeforeInjectForTest = () =>
        {
            enteredBeforeInject.Set();
            allowProceed.Wait(2000);
        };

        worker.Submit(240.0, enableSmoothMomentum: false, glideDurationMs: 0);
        Assert.True(enteredBeforeInject.Wait(2000));

        worker.CancelPending();
        worker.BeforeInjectForTest = null;
        allowProceed.Set();

        Assert.True(SpinWait.SpinUntil(() => worker.IsIdleForTest, 2000));
        Thread.Sleep(25);
        Assert.Equal(0, Volatile.Read(ref emittedCount));
    }

    [Fact]
    public void Submit_DirectionReversalBetweenStepAndInject_SuppressesOldDirectionFrame()
    {
        var emitted = new List<int>();
        using var enteredBeforeInject = new ManualResetEventSlim(false);
        using var allowProceed = new ManualResetEventSlim(false);
        using var worker = new SmoothScrollWorker(d =>
        {
            lock (emitted)
                emitted.Add(d);
        });

        worker.BeforeInjectForTest = () =>
        {
            worker.BeforeInjectForTest = null;
            enteredBeforeInject.Set();
            allowProceed.Wait(2000);
        };

        worker.Submit(120.0, enableSmoothMomentum: false, glideDurationMs: 0);
        Assert.True(enteredBeforeInject.Wait(2000));

        worker.Submit(-120.0, enableSmoothMomentum: false, glideDurationMs: 0);
        allowProceed.Set();

        Assert.True(SpinWait.SpinUntil(() =>
        {
            lock (emitted)
                return worker.IsIdleForTest && emitted.Count == 1;
        }, 2000));

        lock (emitted)
        {
            Assert.Single(emitted);
            Assert.Equal(-120, emitted[0]);
        }
    }
}

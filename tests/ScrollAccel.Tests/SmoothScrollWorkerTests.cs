using ScrollAccel.Services;
using Xunit;

namespace ScrollAccel.Tests;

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
        using var slowWorker = new SmoothScrollWorker(delta => Interlocked.Add(ref slowTotal, delta));
        slowWorker.Submit(120.0, enableSmoothMomentum: true, glideDurationMs: 240, speedClicksPerSec: 0.0);

        int fastTotal = 0;
        using var fastWorker = new SmoothScrollWorker(delta => Interlocked.Add(ref fastTotal, delta));
        fastWorker.Submit(120.0, enableSmoothMomentum: true, glideDurationMs: 240, speedClicksPerSec: 15.0);

        // At ~130ms, slow (duration ~84ms) should be finished while fast (duration ~312ms) is still gliding
        Thread.Sleep(130);
        int slowAtMid = Volatile.Read(ref slowTotal);
        int fastAtMid = Volatile.Read(ref fastTotal);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while ((Volatile.Read(ref slowTotal) < 120 || Volatile.Read(ref fastTotal) < 120) && DateTime.UtcNow < deadline)
            Thread.Sleep(15);

        Assert.Equal(120, slowAtMid);
        Assert.InRange(fastAtMid, 1, 119);
        Assert.Equal(120, Volatile.Read(ref slowTotal));
        Assert.Equal(120, Volatile.Read(ref fastTotal));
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

        await Task.Delay(5);
        worker.Dispose();
        await submitTask;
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
}

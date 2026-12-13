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

        Assert.Equal(81, totalEmitted);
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
}

using ScrollAccel.Models;
using ScrollAccel.Services;
using Xunit;

namespace ScrollAccel.Tests;

public sealed class MouseHookServiceTests
{
    private const uint MediumRid = 0x2000;
    private const uint HighRid = 0x3000;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;

    [Fact]
    public void EvaluateProcessAccess_EnforcesUiAccessAndFailClosedRules()
    {
        // Same or lower IL without UIAccess -> accessible
        Assert.True(MouseHookService.EvaluateProcessAccess(MediumRid, false, true, 0, true, MediumRid, false));
        Assert.True(MouseHookService.EvaluateProcessAccess(MediumRid, false, true, 0, true, 0x1000, false));

        // Higher IL -> inaccessible
        Assert.False(MouseHookService.EvaluateProcessAccess(MediumRid, false, true, 0, true, HighRid, false));

        // Same IL with UIAccess=true against non-UIAccess current process -> inaccessible
        Assert.False(MouseHookService.EvaluateProcessAccess(MediumRid, false, true, 0, true, MediumRid, true));

        // Token query failure after OpenProcess succeeded -> fail closed
        Assert.False(MouseHookService.EvaluateProcessAccess(MediumRid, false, true, 0, false, MediumRid, false));

        // OpenProcess failed with ERROR_ACCESS_DENIED or unknown error -> fail closed
        Assert.False(MouseHookService.EvaluateProcessAccess(MediumRid, false, false, ErrorAccessDenied, false, 0, false));
        Assert.False(MouseHookService.EvaluateProcessAccess(MediumRid, false, false, 0, false, 0, false));

        // OpenProcess failed because PID exited (ERROR_INVALID_PARAMETER) -> allow passthrough check
        Assert.True(MouseHookService.EvaluateProcessAccess(MediumRid, false, false, ErrorInvalidParameter, false, 0, false));
    }

    [Fact]
    public void ConstructorAndDispose_RapidLifecycle_DoesNotThrow()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);

        for (int i = 0; i < 3; i++)
        {
            var settings = AppSettings.CreateDefaults();
            settings.Enabled = i % 2 == 0;
            using var hook = new MouseHookService(settings, classifier);
        }
    }

    [Fact]
    public void UpdateSettings_TogglesAndNormalizesUnboundedSettingsSafely()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);
        var initial = new AppSettings
        {
            Enabled = false,
            LinesPerWheelTick = double.NaN
        };

        using var hook = new MouseHookService(initial, classifier);
        Assert.False(hook.IsHookActive);

        var updated = new AppSettings
        {
            Enabled = true,
            EnableSmoothMomentum = false,
            GlideDurationMs = 0,
            LinesPerWheelTick = 500.0
        };
        hook.UpdateSettings(updated);
        hook.RefreshSystemWheelScrollLines();

        var disabled = updated.Clone();
        disabled.Enabled = false;
        hook.UpdateSettings(disabled);
    }

    [Fact]
    public void Dispose_IsIdempotent_AndPostDisposeUpdateIsNoOp()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);
        var settings = AppSettings.CreateDefaults();
        settings.Enabled = false;

        var hook = new MouseHookService(settings, classifier);
        Parallel.For(0, 4, _ => hook.Dispose());

        // Must not throw after disposal
        hook.UpdateSettings(settings);
    }

    [Fact]
    public void NullArguments_ThrowArgumentNullException()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);
        var settings = AppSettings.CreateDefaults();
        settings.Enabled = false;

        Assert.Throws<ArgumentNullException>(() => new MouseHookService(null!, classifier));
        Assert.Throws<ArgumentNullException>(() => new MouseHookService(settings, null!));

        using var hook = new MouseHookService(settings, classifier);
        Assert.Throws<ArgumentNullException>(() => hook.UpdateSettings(null!));
    }
}

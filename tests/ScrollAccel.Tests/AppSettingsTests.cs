using System.IO;
using ScrollAccel.Models;
using Xunit;

namespace ScrollAccel.Tests;

public sealed class AppSettingsTests
{
    [Fact]
    public void Normalize_ClampsAllBoundsCorrectly()
    {
        var settings = new AppSettings
        {
            LinesPerWheelTick = 25.0,
            AccelerationCurve = 9.0,
            MaxAcceleration = 20.0,
            SpeedThreshold = -3,
            GlideDurationMs = 999
        };

        settings.Normalize();

        Assert.Equal(10.0, settings.LinesPerWheelTick);
        Assert.Equal(5.0, settings.AccelerationCurve);
        Assert.Equal(12.0, settings.MaxAcceleration);
        Assert.Equal(0, settings.SpeedThreshold);
        Assert.Equal(300, settings.GlideDurationMs);
    }

    [Fact]
    public void SettingsStore_RoundTripSaveAndLoadPreservesValues()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ScrollAccelTests_" + Guid.NewGuid().ToString("N"));
        string filePath = Path.Combine(tempDir, "settings.json");

        try
        {
            var original = new AppSettings
            {
                LinesPerWheelTick = 2.5,
                AccelerationCurve = 4.25,
                MaxAcceleration = 11.5,
                SpeedThreshold = 5,
                EnableSmoothMomentum = false,
                GlideDurationMs = 150,
                IgnoreTrackpads = true,
                TestInputMode = TestInputMode.ForceExternalMouse,
                Enabled = false,
                LaunchAtStartup = true,
                HideIconInTrayOverflow = true,
                Theme = AppThemeMode.Light
            };

            SettingsStore.Save(original, filePath);
            string json = File.ReadAllText(filePath);
            Assert.Contains("\"Theme\": \"Light\"", json, StringComparison.Ordinal);
            Assert.Contains("\"TestInputMode\": \"ForceExternalMouse\"", json, StringComparison.Ordinal);

            var loaded = SettingsStore.Load(filePath);

            Assert.Equal(original, loaded);
            Assert.Equal(original.GetHashCode(), loaded.GetHashCode());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SettingsStore_EmptyFile_ReturnsDefaults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ScrollAccelTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string emptyPath = Path.Combine(tempDir, "empty.json");

        try
        {
            File.WriteAllText(emptyPath, string.Empty);
            var loaded = SettingsStore.Load(emptyPath);
            Assert.Equal(AppSettings.CreateDefaults(), loaded);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}

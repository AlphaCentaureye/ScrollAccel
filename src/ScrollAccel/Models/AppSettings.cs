using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScrollAccel.Models;

public enum AppThemeMode
{
    System = 0,
    Dark = 1,
    Light = 2
}

public enum TestInputMode
{
    AutoDetect = 0,
    ForceExternalMouse = 1,
    ForceTrackpad = 2
}

public sealed class AppSettings : IEquatable<AppSettings>
{
    public double LinesPerWheelTick { get; set; } = 1.0;
    public double AccelerationCurve { get; set; } = 2.10;
    public double MaxAcceleration { get; set; } = 6.0;
    public int SpeedThreshold { get; set; } = 3;

    public bool EnableSmoothMomentum { get; set; } = true;
    public int GlideDurationMs { get; set; } = 200;

    public bool IgnoreTrackpads { get; set; } = true;
    public TestInputMode TestInputMode { get; set; } = TestInputMode.AutoDetect;

    public bool Enabled { get; set; } = true;
    public bool LaunchAtStartup { get; set; } = false;
    public bool HideIconInTrayOverflow { get; set; } = false;
    public AppThemeMode Theme { get; set; } = AppThemeMode.System;

    public static AppSettings CreateDefaults() => new();

    public AppSettings Clone()
    {
        var copy = new AppSettings();
        CopyTo(copy);
        return copy;
    }

    public void CopyTo(AppSettings target)
    {
        target.LinesPerWheelTick = LinesPerWheelTick;
        target.AccelerationCurve = AccelerationCurve;
        target.MaxAcceleration = MaxAcceleration;
        target.SpeedThreshold = SpeedThreshold;
        target.EnableSmoothMomentum = EnableSmoothMomentum;
        target.GlideDurationMs = GlideDurationMs;
        target.IgnoreTrackpads = IgnoreTrackpads;
        target.TestInputMode = TestInputMode;
        target.Enabled = Enabled;
        target.LaunchAtStartup = LaunchAtStartup;
        target.HideIconInTrayOverflow = HideIconInTrayOverflow;
        target.Theme = Theme;
    }

    public void Normalize()
    {
        LinesPerWheelTick = double.IsFinite(LinesPerWheelTick)
            ? Math.Round(Math.Clamp(LinesPerWheelTick, 1.0, 10.0), 1)
            : 1.0;
        AccelerationCurve = double.IsFinite(AccelerationCurve)
            ? Math.Round(Math.Clamp(AccelerationCurve, 1.00, 5.00), 2)
            : 2.10;
        MaxAcceleration = double.IsFinite(MaxAcceleration)
            ? Math.Round(Math.Clamp(MaxAcceleration, 1.0, 12.0), 1)
            : 6.0;
        SpeedThreshold = Math.Clamp(SpeedThreshold, 0, 12);
        GlideDurationMs = Math.Clamp(GlideDurationMs, 0, 300);

        if (!Enum.IsDefined(TestInputMode))
            TestInputMode = TestInputMode.AutoDetect;
        if (!Enum.IsDefined(Theme))
            Theme = AppThemeMode.System;
    }

    public bool Equals(AppSettings? other)
    {
        if (other is null) return false;
        return Math.Abs(LinesPerWheelTick - other.LinesPerWheelTick) < 0.001
            && Math.Abs(AccelerationCurve - other.AccelerationCurve) < 0.001
            && Math.Abs(MaxAcceleration - other.MaxAcceleration) < 0.001
            && SpeedThreshold == other.SpeedThreshold
            && EnableSmoothMomentum == other.EnableSmoothMomentum
            && GlideDurationMs == other.GlideDurationMs
            && IgnoreTrackpads == other.IgnoreTrackpads
            && TestInputMode == other.TestInputMode
            && Enabled == other.Enabled
            && LaunchAtStartup == other.LaunchAtStartup
            && HideIconInTrayOverflow == other.HideIconInTrayOverflow
            && Theme == other.Theme;
    }

    public override bool Equals(object? obj) => Equals(obj as AppSettings);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(LinesPerWheelTick);
        hash.Add(AccelerationCurve);
        hash.Add(MaxAcceleration);
        hash.Add(SpeedThreshold);
        hash.Add(EnableSmoothMomentum);
        hash.Add(GlideDurationMs);
        hash.Add(IgnoreTrackpads);
        hash.Add(TestInputMode);
        hash.Add(Enabled);
        hash.Add(LaunchAtStartup);
        hash.Add(HideIconInTrayOverflow);
        hash.Add(Theme);
        return hash.ToHashCode();
    }
}

public static class SettingsStore
{
    private const long MaxSettingsFileBytes = 64 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        MaxDepth = 8,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ScrollAccel",
        "settings.json");

    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultFilePath;
        try
        {
            var fileInfo = new FileInfo(path);
            if (!fileInfo.Exists || fileInfo.Length > MaxSettingsFileBytes)
                return AppSettings.CreateDefaults();

            string json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded is null)
                return AppSettings.CreateDefaults();

            loaded.Normalize();
            return loaded;
        }
        catch
        {
            return AppSettings.CreateDefaults();
        }
    }

    public static void Save(AppSettings settings, string? path = null)
    {
        path ??= DefaultFilePath;
        settings.Normalize();

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string tempPath = path + ".tmp";
        try
        {
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Ignore cleanup failure
            }
            throw;
        }
    }
}

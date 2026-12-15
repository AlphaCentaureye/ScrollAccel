using System.Buffers;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScrollAccel.Models;

internal enum AppThemeMode
{
    System = 0,
    Dark = 1,
    Light = 2
}

internal enum TestInputMode
{
    AutoDetect = 0,
    ForceExternalMouse = 1,
    ForceTrackpad = 2
}

internal sealed class AppSettings : IEquatable<AppSettings>
{
    public double LinesPerWheelTick { get; set; } = 1.0;
    public double AccelerationCurve { get; set; } = 2.10;
    public double MaxAcceleration { get; set; } = 6.0;
    public int SpeedThreshold { get; set; } = 3;
    public bool InvertScroll { get; set; }

    public bool EnableSmoothMomentum { get; set; } = true;
    public int GlideDurationMs { get; set; } = 200;

    public bool IgnoreTrackpads { get; set; } = true;
    public TestInputMode TestInputMode { get; set; } = TestInputMode.AutoDetect;

    public bool Enabled { get; set; } = true;
    public bool LaunchAtStartup { get; set; }
    public bool HideIconInTrayOverflow { get; set; }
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
        ArgumentNullException.ThrowIfNull(target);

        target.LinesPerWheelTick = LinesPerWheelTick;
        target.AccelerationCurve = AccelerationCurve;
        target.MaxAcceleration = MaxAcceleration;
        target.SpeedThreshold = SpeedThreshold;
        target.InvertScroll = InvertScroll;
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
        if (ReferenceEquals(this, other)) return true;

        return RoundedEquals(LinesPerWheelTick, other.LinesPerWheelTick, 1)
            && RoundedEquals(AccelerationCurve, other.AccelerationCurve, 2)
            && RoundedEquals(MaxAcceleration, other.MaxAcceleration, 1)
            && SpeedThreshold == other.SpeedThreshold
            && InvertScroll == other.InvertScroll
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
        AddRoundedHash(ref hash, LinesPerWheelTick, 1);
        AddRoundedHash(ref hash, AccelerationCurve, 2);
        AddRoundedHash(ref hash, MaxAcceleration, 1);
        hash.Add(SpeedThreshold);
        hash.Add(InvertScroll);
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

    private static bool RoundedEquals(double a, double b, int digits)
    {
        if (!double.IsFinite(a) || !double.IsFinite(b))
            return double.IsNaN(a) ? double.IsNaN(b) : a == b;

        return NormalizeZero(Math.Round(a, digits)) == NormalizeZero(Math.Round(b, digits));
    }

    private static void AddRoundedHash(ref HashCode hash, double value, int digits)
    {
        if (double.IsFinite(value))
            hash.Add(NormalizeZero(Math.Round(value, digits)));
        else if (double.IsNaN(value))
            hash.Add(double.NaN);
        else
            hash.Add(value);
    }

    private static double NormalizeZero(double value) => value == 0.0 ? 0.0 : value;
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext
{
}

internal static class SettingsStore
{
    private const long MaxSettingsFileBytes = 64 * 1024;
    private static readonly object SaveLock = new();

    private static readonly AppSettingsJsonContext JsonContext = new(
        new JsonSerializerOptions(AppSettingsJsonContext.Default.Options)
        {
            MaxDepth = 8
        });

    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ScrollAccel",
        "settings.json");

    public static AppSettings Load(string? path = null) => Load(path, out _);

    internal static AppSettings Load(string? path, out bool fileExisted)
    {
        path ??= DefaultFilePath;
        fileExisted = false;
        try
        {
            using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);

            fileExisted = true;
            long initialLength = fs.Length;
            if (initialLength <= 0 || initialLength > MaxSettingsFileBytes)
                return AppSettings.CreateDefaults();

            int maxBufferSize = (int)MaxSettingsFileBytes + 1;
            int rentSize = Math.Clamp((int)initialLength + 1, 1024, maxBufferSize);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(rentSize);
            try
            {
                int totalRead = 0;
                while (totalRead < maxBufferSize)
                {
                    if (totalRead == buffer.Length)
                    {
                        byte[] expanded = ArrayPool<byte>.Shared.Rent(maxBufferSize);
                        Buffer.BlockCopy(buffer, 0, expanded, 0, totalRead);
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = expanded;
                    }

                    int toRead = Math.Min(buffer.Length, maxBufferSize) - totalRead;
                    int read = fs.Read(buffer, totalRead, toRead);
                    if (read == 0)
                        break;
                    totalRead += read;
                }

                if (totalRead == 0 || totalRead > MaxSettingsFileBytes)
                    return AppSettings.CreateDefaults();

                ReadOnlySpan<byte> jsonSpan = buffer.AsSpan(0, totalRead);
                if (jsonSpan.Length >= 3 && jsonSpan[0] == 0xEF && jsonSpan[1] == 0xBB && jsonSpan[2] == 0xBF)
                    jsonSpan = jsonSpan[3..];

                var loaded = JsonSerializer.Deserialize(jsonSpan, JsonContext.AppSettings);
                if (loaded is null)
                    return AppSettings.CreateDefaults();

                loaded.Normalize();
                return loaded;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
        {
            return AppSettings.CreateDefaults();
        }
    }

    public static void Save(AppSettings settings, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        path ??= DefaultFilePath;
        settings.Normalize();

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        lock (SaveLock)
        {
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(fs, settings, JsonContext.AppSettings);
                    fs.Flush(flushToDisk: true);
                }
                MoveTempIntoPlace(tempPath, path);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                {
                    // Ignore cleanup failure
                }
                throw;
            }
        }
    }

    private static void MoveTempIntoPlace(string tempPath, string path)
    {
        try
        {
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && File.Exists(path))
        {
            // On Windows, replacing an open file (even with FileShare.Delete) fails with ERROR_ACCESS_DENIED.
            // Renaming the open file aside first succeeds when FileShare.Delete is held, allowing atomic swap.
            string backupPath = $"{path}.{Guid.NewGuid():N}.bak";
            File.Move(path, backupPath, overwrite: false);
            try
            {
                File.Move(tempPath, path, overwrite: false);
            }
            catch
            {
                try
                {
                    if (!File.Exists(path) && File.Exists(backupPath))
                        File.Move(backupPath, path, overwrite: false);
                    else if (File.Exists(backupPath))
                        File.Delete(backupPath);
                }
                catch (Exception restoreEx) when (restoreEx is IOException or UnauthorizedAccessException)
                {
                    // Best-effort restore or cleanup
                }
                throw;
            }

            try
            {
                File.Delete(backupPath);
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
            {
                // Ignore cleanup failure if reader still blocks deletion
            }
        }
    }
}

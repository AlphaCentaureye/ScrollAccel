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
                InvertScroll = true,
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
            Assert.Contains("\"InvertScroll\": true", json, StringComparison.Ordinal);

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

    [Fact]
    public void Equals_AndGetHashCode_AreConsistentAcrossRoundingBoundaries()
    {
        var a = new AppSettings { LinesPerWheelTick = 1.0499, AccelerationCurve = 2.104, MaxAcceleration = 6.049 };
        var b = new AppSettings { LinesPerWheelTick = 1.0501, AccelerationCurve = 2.106, MaxAcceleration = 6.051 };

        if (a.Equals(b))
        {
            Assert.Equal(a.GetHashCode(), b.GetHashCode());
        }
        else
        {
            Assert.False(b.Equals(a));
        }

        var c = new AppSettings { LinesPerWheelTick = 1.01, AccelerationCurve = 2.101, MaxAcceleration = 6.01 };
        var d = new AppSettings { LinesPerWheelTick = 1.02, AccelerationCurve = 2.102, MaxAcceleration = 6.02 };
        Assert.True(c.Equals(d));
        Assert.Equal(c.GetHashCode(), d.GetHashCode());
    }

    [Fact]
    public void Equals_AndGetHashCode_AreReflexiveAndConsistentForNonFiniteValues()
    {
        var nan1 = new AppSettings { LinesPerWheelTick = double.NaN, AccelerationCurve = double.PositiveInfinity };
        var nan2 = new AppSettings { LinesPerWheelTick = double.NaN, AccelerationCurve = double.PositiveInfinity };
        var finite = AppSettings.CreateDefaults();

        Assert.True(nan1.Equals(nan1));
        Assert.True(nan1.Equals(nan2));
        Assert.True(nan2.Equals(nan1));
        Assert.Equal(nan1.GetHashCode(), nan2.GetHashCode());
        Assert.False(nan1.Equals(finite));
        Assert.False(finite.Equals(nan1));
    }

    [Fact]
    public void SettingsStore_Load_RejectsAdversarialAndMalformedJsonToDefaults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ScrollAccelTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string[] badPayloads =
            [
                "{\"Theme\": 999, \"TestInputMode\": -1}", // undefined numeric enums handled/normalized
                "{\"Theme\": \"Dark, Light\"}",
                "{ invalid json",
                "{\"Enabled\": true} trailing",
                "{\"LinesPerWheelTick\": \"NaN\"}"
            ];

            for (int i = 0; i < badPayloads.Length; i++)
            {
                string path = Path.Combine(tempDir, $"bad_{i}.json");
                File.WriteAllText(path, badPayloads[i]);
                var loaded = SettingsStore.Load(path, out bool existed);
                Assert.True(existed);

                if (i == 0)
                {
                    Assert.Equal(AppThemeMode.System, loaded.Theme);
                    Assert.Equal(TestInputMode.AutoDetect, loaded.TestInputMode);
                }
                else
                {
                    Assert.Equal(AppSettings.CreateDefaults(), loaded);
                }
            }

            // Invalid UTF-8 bytes
            string badUtf8Path = Path.Combine(tempDir, "bad_utf8.json");
            File.WriteAllBytes(badUtf8Path, [0xFF, 0xFE, 0x00, 0x7B]);
            Assert.Equal(AppSettings.CreateDefaults(), SettingsStore.Load(badUtf8Path));

            // Exact max size boundary: 65536 accepted vs 65537 rejected
            string jsonBody = "{\"Enabled\":false}";
            string atLimitPath = Path.Combine(tempDir, "at_limit.json");
            File.WriteAllText(atLimitPath, jsonBody + new string(' ', 65536 - jsonBody.Length));
            Assert.False(SettingsStore.Load(atLimitPath).Enabled);

            string overLimitPath = Path.Combine(tempDir, "over_limit.json");
            File.WriteAllText(overLimitPath, jsonBody + new string(' ', 65537 - jsonBody.Length));
            Assert.True(SettingsStore.Load(overLimitPath).Enabled);

            // Missing file reports fileExisted == false
            SettingsStore.Load(Path.Combine(tempDir, "missing.json"), out bool missingExisted);
            Assert.False(missingExisted);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SettingsStore_SaveFailure_CleansUpTempFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ScrollAccelTests_" + Guid.NewGuid().ToString("N"));
        string directoryTarget = Path.Combine(tempDir, "target_as_dir");
        Directory.CreateDirectory(directoryTarget);

        try
        {
            // Moving temp file onto an existing directory path throws IOException/UnauthorizedAccessException
            Assert.ThrowsAny<Exception>(() => SettingsStore.Save(AppSettings.CreateDefaults(), directoryTarget));
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SettingsStore_Load_HandlesNullLiteralOverflowExtremeDoublesAndTypeMismatches()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ScrollAccelTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string[] edgePayloads =
            [
                "null",
                "{\"SpeedThreshold\": 999999999999}",
                "{\"Enabled\": \"true\"}",
                "{\"LinesPerWheelTick\": 1e308, \"AccelerationCurve\": -1e308, \"MaxAcceleration\": 1e308}"
            ];

            for (int i = 0; i < edgePayloads.Length; i++)
            {
                string path = Path.Combine(tempDir, $"edge_{i}.json");
                File.WriteAllText(path, edgePayloads[i]);
                var loaded = SettingsStore.Load(path);

                if (i == 3)
                {
                    Assert.Equal(10.0, loaded.LinesPerWheelTick);
                    Assert.Equal(1.0, loaded.AccelerationCurve);
                    Assert.Equal(12.0, loaded.MaxAcceleration);
                }
                else
                {
                    Assert.Equal(AppSettings.CreateDefaults(), loaded);
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SettingsStore_SaveWhileConcurrentReaderHoldsFileShareDelete_Succeeds()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ScrollAccelTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string filePath = Path.Combine(tempDir, "settings.json");

        try
        {
            var initial = AppSettings.CreateDefaults();
            SettingsStore.Save(initial, filePath);

            var updated = AppSettings.CreateDefaults();
            updated.MaxAcceleration = 8.5;
            updated.Enabled = false;

            using (var reader = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                SettingsStore.Save(updated, filePath);
                Assert.True(reader.Length > 0);
            }

            var reloaded = SettingsStore.Load(filePath);
            Assert.Equal(updated, reloaded);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Equals_AndGetHashCode_ConsistentForExtremeDoublesAndSignedZero()
    {
        double bigA = 4_398_046_511_104.0; // 2^42, ULP < 0.001
        double bigB = BitIncrement(bigA);
        var extremeA = new AppSettings { AccelerationCurve = bigA };
        var extremeB = new AppSettings { AccelerationCurve = bigB };

        if (extremeA.Equals(extremeB))
            Assert.Equal(extremeA.GetHashCode(), extremeB.GetHashCode());
        else
            Assert.False(extremeB.Equals(extremeA));

        double negZero = -0.0;
        var sNegZero = new AppSettings { LinesPerWheelTick = negZero };
        var sPosZero = new AppSettings { LinesPerWheelTick = 0.0 };
        Assert.True(sNegZero.Equals(sPosZero));
        Assert.Equal(sNegZero.GetHashCode(), sPosZero.GetHashCode());

        static double BitIncrement(double x) => Math.BitIncrement(x);
    }

    [Fact]
    public void InvertScroll_DefaultsToFalse_AndParticipatesInEqualityAndClone()
    {
        var defaults = AppSettings.CreateDefaults();
        Assert.False(defaults.InvertScroll);

        var inverted = defaults.Clone();
        inverted.InvertScroll = true;

        Assert.False(defaults.Equals(inverted));
        Assert.False(inverted.Equals(defaults));

        var copy = AppSettings.CreateDefaults();
        inverted.CopyTo(copy);
        Assert.True(copy.InvertScroll);
        Assert.Equal(inverted, copy);
        Assert.Equal(inverted.GetHashCode(), copy.GetHashCode());
    }

    [Fact]
    public void SettingsStore_ConcurrentSaveAndLoad_LeavesValidSettingsAndNoTempOrBakFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ScrollAccelTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string filePath = Path.Combine(tempDir, "settings.json");

        try
        {
            SettingsStore.Save(AppSettings.CreateDefaults(), filePath);

            Parallel.For(0, 6, workerId =>
            {
                for (int i = 0; i < 15; i++)
                {
                    if ((workerId + i) % 3 == 0)
                    {
                        var loaded = SettingsStore.Load(filePath);
                        Assert.InRange(loaded.MaxAcceleration, 1.0, 12.0);
                    }
                    else
                    {
                        var toSave = AppSettings.CreateDefaults();
                        toSave.MaxAcceleration = 2.0 + ((workerId + i) % 9);
                        toSave.Enabled = ((workerId + i) & 1) == 0;
                        SettingsStore.Save(toSave, filePath);
                    }
                }
            });

            string[] leftoverFiles = Directory.GetFiles(tempDir);
            Assert.Single(leftoverFiles);
            Assert.Equal(filePath, leftoverFiles[0]);
            var finalLoaded = SettingsStore.Load(filePath, out bool existed);
            Assert.True(existed);
            Assert.InRange(finalLoaded.MaxAcceleration, 1.0, 12.0);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Normalize_ClampsLowerBoundsAndInvalidEnumsCorrectly()
    {
        var settings = new AppSettings
        {
            LinesPerWheelTick = -2.0,
            AccelerationCurve = 0.0,
            MaxAcceleration = -5.0,
            SpeedThreshold = -10,
            GlideDurationMs = -50,
            TestInputMode = (TestInputMode)999,
            Theme = (AppThemeMode)999
        };

        settings.Normalize();

        Assert.Equal(1.0, settings.LinesPerWheelTick);
        Assert.Equal(1.00, settings.AccelerationCurve);
        Assert.Equal(1.0, settings.MaxAcceleration);
        Assert.Equal(0, settings.SpeedThreshold);
        Assert.Equal(0, settings.GlideDurationMs);
        Assert.Equal(TestInputMode.AutoDetect, settings.TestInputMode);
        Assert.Equal(AppThemeMode.System, settings.Theme);
    }

    [Fact]
    public void SettingsStore_Load_HandlesEmptyObjectAndUtf8Bom_AndNullSaveThrows()
    {
        Assert.Throws<ArgumentNullException>(() => SettingsStore.Save(null!));

        string tempDir = Path.Combine(Path.GetTempPath(), "ScrollAccelTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string emptyObjPath = Path.Combine(tempDir, "empty.json");
        string bomPath = Path.Combine(tempDir, "bom.json");

        try
        {
            File.WriteAllText(emptyObjPath, "{}");
            var fromEmptyObj = SettingsStore.Load(emptyObjPath, out bool emptyExisted);
            Assert.True(emptyExisted);
            Assert.Equal(AppSettings.CreateDefaults(), fromEmptyObj);

            byte[] bomAndJson = System.Text.Encoding.UTF8.GetPreamble()
                .Concat(System.Text.Encoding.UTF8.GetBytes("{\"LinesPerWheelTick\":3.5,\"InvertScroll\":true}"))
                .ToArray();
            File.WriteAllBytes(bomPath, bomAndJson);
            var fromBom = SettingsStore.Load(bomPath, out bool bomExisted);
            Assert.True(bomExisted);
            Assert.Equal(3.5, fromBom.LinesPerWheelTick);
            Assert.True(fromBom.InvertScroll);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}

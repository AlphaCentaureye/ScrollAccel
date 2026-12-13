using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using ScrollAccel.Models;
using Xunit;

namespace ScrollAccel.Tests;

public sealed class OfflineAndSecurityTests
{
    [Fact]
    public void Assembly_HasNoNetworkOrWinFormsReferences()
    {
        var appAssembly = typeof(AppSettings).Assembly;
        var referencedNames = appAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(referencedNames, name =>
            name.StartsWith("System.Net", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("System.Windows.Forms", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("System.Drawing", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("System.Drawing.", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Microsoft.VisualBasic", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Assembly_PInvokesOnlyLocalSystemDllsWithSystem32SearchPath()
    {
        var appAssembly = typeof(AppSettings).Assembly;

        var searchAttr = appAssembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
        Assert.NotNull(searchAttr);
        Assert.Equal(DllImportSearchPath.System32, searchAttr.Paths);

        string[] forbiddenNetworkDlls = ["wininet.dll", "winhttp.dll", "ws2_32.dll", "urlmon.dll", "dnsapi.dll"];
        var dllImports = appAssembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Select(m => m.GetCustomAttribute<DllImportAttribute>())
            .Where(attr => attr is not null)
            .Select(attr => attr!.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.NotEmpty(dllImports);
        foreach (string dll in dllImports)
        {
            Assert.DoesNotContain(dll, forbiddenNetworkDlls, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Normalize_ReplacesNaNAndInfinityWithSafeDefaults()
    {
        var settings = new AppSettings
        {
            LinesPerWheelTick = double.NaN,
            AccelerationCurve = double.PositiveInfinity,
            MaxAcceleration = double.NegativeInfinity
        };

        settings.Normalize();

        Assert.Equal(1.0, settings.LinesPerWheelTick);
        Assert.Equal(2.10, settings.AccelerationCurve);
        Assert.Equal(6.0, settings.MaxAcceleration);
    }

    [Fact]
    public void SettingsStore_Load_RejectsOversizedOrDeeplyNestedJson()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ScrollAccelSecTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string oversizedPath = Path.Combine(tempDir, "oversized.json");
            File.WriteAllText(oversizedPath, new string(' ', 70_000));
            var fromOversized = SettingsStore.Load(oversizedPath);
            Assert.Equal(AppSettings.CreateDefaults(), fromOversized);

            string deepPath = Path.Combine(tempDir, "deep.json");
            File.WriteAllText(deepPath, "{\"a\":{\"b\":{\"c\":{\"d\":{\"e\":{\"f\":{\"g\":{\"h\":{\"i\":{\"j\":1}}}}}}}}}}");
            var fromDeep = SettingsStore.Load(deepPath);
            Assert.Equal(AppSettings.CreateDefaults(), fromDeep);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}

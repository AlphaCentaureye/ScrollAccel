using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using ScrollAccel.Models;
using ScrollAccel.Services;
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
    public void Assembly_AllPInvokeEntryPointsExistInSystem32Dlls()
    {
        var appAssembly = typeof(AppSettings).Assembly;
        var pinvokeMethods = appAssembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Select(m => (Method: m, Attr: m.GetCustomAttribute<DllImportAttribute>()))
            .Where(x => x.Attr is not null)
            .ToArray();

        Assert.NotEmpty(pinvokeMethods);

        var loadedLibraries = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (method, attr) in pinvokeMethods)
            {
                string dll = attr!.Value;
                if (!loadedLibraries.TryGetValue(dll, out IntPtr handle))
                {
                    handle = NativeLibrary.Load(dll, appAssembly, DllImportSearchPath.System32);
                    loadedLibraries[dll] = handle;
                }

                string entryPoint = string.IsNullOrEmpty(attr.EntryPoint) ? method.Name : attr.EntryPoint;
                bool found = NativeLibrary.TryGetExport(handle, entryPoint, out _);
                Assert.True(found, $"Missing export '{entryPoint}' in '{dll}' for {method.DeclaringType?.Name}.{method.Name}");
            }
        }
        finally
        {
            foreach (IntPtr handle in loadedLibraries.Values)
            {
                NativeLibrary.Free(handle);
            }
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

    [Fact]
    public void Assembly_NoTypeOrPInvokeOverridesSystem32DllImportSearchPath()
    {
        var appAssembly = typeof(AppSettings).Assembly;

        foreach (Type type in appAssembly.GetTypes())
        {
            var typeAttr = type.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
            if (typeAttr is not null)
                Assert.Equal(DllImportSearchPath.System32, typeAttr.Paths);

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var methodAttr = method.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
                if (methodAttr is not null)
                    Assert.Equal(DllImportSearchPath.System32, methodAttr.Paths);
            }
        }
    }

    [Fact]
    public void StartupService_ValidatesExecutablePathsAndNotifyIconMatching()
    {
        Assert.True(StartupService.IsValidExecutablePath(@"C:\Program Files\ScrollAccel\ScrollAccel.exe"));
        Assert.False(StartupService.IsValidExecutablePath(null));
        Assert.False(StartupService.IsValidExecutablePath(@"relative\ScrollAccel.exe"));
        Assert.False(StartupService.IsValidExecutablePath(@"C:\Tools\ScrollAccel.bat"));
        Assert.False(StartupService.IsValidExecutablePath("C:\\Tools\\\"ScrollAccel.exe"));
        Assert.False(StartupService.IsValidExecutablePath("C:\\Tools\\ScrollAccel.exe\n"));
        Assert.False(StartupService.IsValidExecutablePath("C:\\Tools\\ScrollAccel.exe\0"));

        // Exact tooltip match
        Assert.True(StartupService.IsMatchingNotifyIconEntry("ScrollAccel", null, @"C:\Apps\ScrollAccel.exe", "ScrollAccel.exe"));
        Assert.True(StartupService.IsMatchingNotifyIconEntry("ScrollAccel (Disabled)", null, @"C:\Apps\ScrollAccel.exe", "ScrollAccel.exe"));

        // KnownFolder GUID prefix from Windows 11 NotifyIconSettings
        Assert.True(StartupService.IsMatchingNotifyIconEntry(null, "{6D809377-6AF0-444B-8957-A3773F02200E}\\ScrollAccel\\ScrollAccel.exe", @"C:\Apps\ScrollAccel.exe", "ScrollAccel.exe"));

        // Unrelated rooted path with same filename or null processPath should NOT match
        Assert.False(StartupService.IsMatchingNotifyIconEntry("OtherApp", @"D:\Other\ScrollAccel.exe", @"C:\Apps\ScrollAccel.exe", "ScrollAccel.exe"));
        Assert.False(StartupService.IsMatchingNotifyIconEntry("OtherApp", @"D:\Other\ScrollAccel.exe", null, "ScrollAccel.exe"));

        // Matching rooted path should match
        Assert.True(StartupService.IsMatchingNotifyIconEntry("OtherApp", "\"C:\\Apps\\ScrollAccel.exe\"", @"C:\Apps\ScrollAccel.exe", "ScrollAccel.exe"));
    }
}

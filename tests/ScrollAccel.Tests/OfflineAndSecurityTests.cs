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

        // Non-GUID relative paths must NOT match
        Assert.False(StartupService.IsMatchingNotifyIconEntry("OtherApp", @"other\ScrollAccel.exe", @"C:\Apps\ScrollAccel.exe", "ScrollAccel.exe"));
        Assert.False(StartupService.IsMatchingNotifyIconEntry("OtherApp", "ScrollAccel.exe", @"C:\Apps\ScrollAccel.exe", "ScrollAccel.exe"));
        Assert.False(StartupService.IsMatchingNotifyIconEntry("OtherApp", @"{not-a-guid}\ScrollAccel.exe", @"C:\Apps\ScrollAccel.exe", "ScrollAccel.exe"));
    }

    [Fact]
    public void StartupService_TryExtractRunExecutablePath_ValidatesQuotedAndUnquotedCommands()
    {
        Assert.True(StartupService.TryExtractRunExecutablePath("\"C:\\Program Files\\ScrollAccel\\ScrollAccel.exe\" --tray", out string quotedPath));
        Assert.Equal(@"C:\Program Files\ScrollAccel\ScrollAccel.exe", quotedPath);

        Assert.True(StartupService.TryExtractRunExecutablePath(@"C:\Apps\ScrollAccel.exe", out string plainPath));
        Assert.Equal(@"C:\Apps\ScrollAccel.exe", plainPath);

        Assert.False(StartupService.TryExtractRunExecutablePath(null, out _));
        Assert.False(StartupService.TryExtractRunExecutablePath("   ", out _));
        Assert.False(StartupService.TryExtractRunExecutablePath("\"C:\\Apps\\ScrollAccel.exe\"extra", out _));
        Assert.False(StartupService.TryExtractRunExecutablePath(@"relative\ScrollAccel.exe", out _));
        Assert.False(StartupService.TryExtractRunExecutablePath(@"C:\Apps\bad.bat --tray", out _));
    }

    [Fact]
    public void App_SingleInstanceSync_AcquiresSignalsAndRejectsSecondOwner()
    {
        Assert.True(App.IsTrayStartupArgument(["--tray"]));
        Assert.True(App.IsTrayStartupArgument(["-tray"]));
        Assert.True(App.IsTrayStartupArgument(["--minimized"]));
        Assert.False(App.IsTrayStartupArgument(["--settings"]));

        string suffix = Guid.NewGuid().ToString("N");
        string mutexName = $@"Local\ScrollAccel.Test.Mutex.{suffix}";
        string eventName = $@"Local\ScrollAccel.Test.Event.{suffix}";

        Mutex? m1 = null;
        EventWaitHandle? e1 = null;
        bool created1 = false;
        try
        {
            Assert.True(App.TryAcquireSingleInstanceSyncObjects(mutexName, eventName, out m1, out e1, out created1));
            Assert.True(created1);
            Assert.NotNull(m1);
            Assert.NotNull(e1);

            Mutex? m2 = null;
            EventWaitHandle? e2 = null;
            try
            {
                Assert.True(App.TryAcquireSingleInstanceSyncObjects(mutexName, eventName, out m2, out e2, out bool created2));
                Assert.False(created2);
                Assert.NotNull(m2);
                Assert.NotNull(e2);

                Assert.True(e2!.Set());
                Assert.True(e1!.WaitOne(1000));
            }
            finally
            {
                e2?.Dispose();
                m2?.Dispose();
            }
        }
        finally
        {
            App.ReleaseSyncObjects(ref m1, ref created1, ref e1);
            Assert.Null(m1);
            Assert.Null(e1);
            Assert.False(created1);
        }
    }

    [Fact]
    public void App_SingleInstanceSync_HandlesNullArgsAndReacquireAfterReleaseCleanly()
    {
        Assert.False(App.IsTrayStartupArgument(null));

        string suffix = Guid.NewGuid().ToString("N");
        string mutexName = $@"Local\ScrollAccel.Test.Reacquire.Mutex.{suffix}";
        string eventName = $@"Local\ScrollAccel.Test.Reacquire.Event.{suffix}";

        Mutex? m1 = null;
        EventWaitHandle? e1 = null;
        bool created1 = false;
        Assert.True(App.TryAcquireSingleInstanceSyncObjects(mutexName, eventName, out m1, out e1, out created1));
        Assert.True(created1);

        App.ReleaseSyncObjects(ref m1, ref created1, ref e1);

        Mutex? m2 = null;
        EventWaitHandle? e2 = null;
        bool created2 = false;
        try
        {
            Assert.True(App.TryAcquireSingleInstanceSyncObjects(mutexName, eventName, out m2, out e2, out created2));
            Assert.True(created2);
        }
        finally
        {
            App.ReleaseSyncObjects(ref m2, ref created2, ref e2);
        }
    }

    [Fact]
    public void AppManifest_EnforcesAsInvokerWithoutUiAccess()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ScrollAccel.slnx")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);

        string manifestPath = Path.Combine(dir!.FullName, "src", "ScrollAccel", "app.manifest");
        Assert.True(File.Exists(manifestPath));
        string manifest = File.ReadAllText(manifestPath);
        Assert.Contains("level=\"asInvoker\"", manifest, StringComparison.Ordinal);
        Assert.Contains("uiAccess=\"false\"", manifest, StringComparison.Ordinal);
    }
}

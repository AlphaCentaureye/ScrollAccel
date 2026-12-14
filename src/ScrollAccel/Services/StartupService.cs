using System.IO;
using Microsoft.Win32;

namespace ScrollAccel.Services;

public static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string NotifyIconSettingsPath = @"Control Panel\NotifyIconSettings";
    private const string AppValueName = "ScrollAccel";

    public static bool IsLaunchAtStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(AppValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    public static void SetLaunchAtStartup(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return;

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath)) return;
                key.SetValue(AppValueName, $"\"{exePath}\" --tray", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Standard user write failure shouldn't crash settings apply
        }
    }

    public static void ApplyTrayOverflowPreference(bool hideInOverflow)
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(NotifyIconSettingsPath, writable: false);
            if (root is null) return;

            string exeName = Path.GetFileName(Environment.ProcessPath ?? "ScrollAccel.exe");
            int targetPromoted = hideInOverflow ? 0 : 1;

            foreach (string subKeyName in root.GetSubKeyNames())
            {
                if (subKeyName.IndexOfAny(['\\', '/']) >= 0)
                    continue;

                using var subKey = root.OpenSubKey(subKeyName, writable: true);
                if (subKey is null) continue;

                string? tooltip = subKey.GetValue("InitialTooltip") as string;
                string? execPath = subKey.GetValue("ExecutablePath") as string;

                bool matchesTooltip = string.Equals(tooltip, AppValueName, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(tooltip, "ScrollAccel (Disabled)", StringComparison.OrdinalIgnoreCase);
                bool matchesExec = !string.IsNullOrEmpty(execPath) &&
                                   execPath.EndsWith("\\" + exeName, StringComparison.OrdinalIgnoreCase);

                if (matchesTooltip || matchesExec)
                {
                    subKey.SetValue("IsPromoted", targetPromoted, RegistryValueKind.DWord);
                }
            }
        }
        catch
        {
            // Best-effort Windows 11 NotifyIconSettings update
        }
    }
}

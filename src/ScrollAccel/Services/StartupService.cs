using System.IO;
using System.Security;
using Microsoft.Win32;

namespace ScrollAccel.Services;

internal static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string NotifyIconSettingsPath = @"Control Panel\NotifyIconSettings";
    private const string AppValueName = "ScrollAccel";

    public static bool IsLaunchAtStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(AppValueName) is string value && TryExtractRunExecutablePath(value, out _);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    internal static bool TryExtractRunExecutablePath(string? commandLine, out string exePath)
    {
        exePath = string.Empty;
        if (string.IsNullOrWhiteSpace(commandLine))
            return false;

        ReadOnlySpan<char> trimmed = commandLine.AsSpan().Trim();
        ReadOnlySpan<char> candidate;
        if (trimmed[0] == '"')
        {
            int closingQuote = trimmed[1..].IndexOf('"');
            if (closingQuote <= 0)
                return false;

            ReadOnlySpan<char> trailing = trimmed[(closingQuote + 2)..];
            if (!trailing.IsEmpty && !char.IsWhiteSpace(trailing[0]))
                return false;

            candidate = trimmed.Slice(1, closingQuote);
        }
        else
        {
            int firstSpace = trimmed.IndexOfAny([' ', '\t']);
            candidate = firstSpace >= 0 ? trimmed[..firstSpace] : trimmed;
        }

        string pathStr = candidate.ToString();
        if (!IsValidExecutablePath(pathStr))
            return false;

        exePath = pathStr;
        return true;
    }

    public static void SetLaunchAtStartup(bool enable)
    {
        try
        {
            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (!IsValidExecutablePath(exePath) ||
                    string.Equals(Path.GetFileName(exePath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                string expected = $"\"{exePath}\" --tray";
                using (var readKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false))
                {
                    if (readKey?.GetValue(AppValueName) is string current &&
                        string.Equals(current, expected, StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
                key?.SetValue(AppValueName, expected, RegistryValueKind.String);
            }
            else
            {
                using (var readKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false))
                {
                    if (readKey?.GetValue(AppValueName) is null)
                        return;
                }

                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                key?.DeleteValue(AppValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
        {
            // Standard user write failure shouldn't crash settings apply
        }
    }

    internal static bool IsValidExecutablePath(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) ||
            !Path.IsPathFullyQualified(exePath) ||
            exePath.Contains('"', StringComparison.Ordinal) ||
            !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (char c in exePath)
        {
            if (char.IsControl(c))
                return false;
        }

        return true;
    }

    internal static bool IsMatchingNotifyIconEntry(string? tooltip, string? execPath, string? processPath, string exeName)
    {
        bool matchesTooltip = string.Equals(tooltip, AppValueName, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(tooltip, "ScrollAccel (Disabled)", StringComparison.OrdinalIgnoreCase);
        if (matchesTooltip)
            return true;

        if (string.IsNullOrWhiteSpace(execPath))
            return false;

        string cleaned = execPath.Trim().Trim('"');
        if (Path.IsPathFullyQualified(cleaned))
        {
            if (!IsValidExecutablePath(processPath))
                return false;

            try
            {
                return string.Equals(
                    Path.GetFullPath(cleaned),
                    Path.GetFullPath(processPath!),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        // Windows 11 NotifyIconSettings often stores KnownFolder GUID prefixes like "{...}\ScrollAccel.exe"
        return IsKnownFolderPrefixedPath(cleaned) &&
               string.Equals(Path.GetFileName(cleaned), exeName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsKnownFolderPrefixedPath(string path)
    {
        if (path.Length < 40 || path[0] != '{')
            return false;

        int closeBrace = path.IndexOf('}', StringComparison.Ordinal);
        if (closeBrace <= 1 || closeBrace + 1 >= path.Length || path[closeBrace + 1] != '\\')
            return false;

        return Guid.TryParse(path.AsSpan(0, closeBrace + 1), out _);
    }

    public static void ApplyTrayOverflowPreference(bool hideInOverflow)
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(NotifyIconSettingsPath, writable: false);
            if (root is null) return;

            string? processPath = Environment.ProcessPath;
            string exeName = Path.GetFileName(processPath ?? string.Empty);
            if (string.IsNullOrEmpty(exeName) || string.Equals(exeName, "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                exeName = "ScrollAccel.exe";
                processPath = null;
            }
            int targetPromoted = hideInOverflow ? 0 : 1;

            foreach (string subKeyName in root.GetSubKeyNames())
            {
                if (subKeyName.IndexOfAny(['\\', '/']) >= 0)
                    continue;

                try
                {
                    bool needsUpdate;
                    using (var readSubKey = root.OpenSubKey(subKeyName, writable: false))
                    {
                        if (readSubKey is null) continue;

                        string? tooltip = readSubKey.GetValue("InitialTooltip") as string;
                        string? execPath = readSubKey.GetValue("ExecutablePath") as string;

                        if (!IsMatchingNotifyIconEntry(tooltip, execPath, processPath, exeName))
                            continue;

                        if (readSubKey.GetValue("IsPromoted") is int currentPromoted && currentPromoted == targetPromoted)
                            continue;

                        needsUpdate = true;
                    }

                    if (needsUpdate)
                    {
                        using var writeSubKey = root.OpenSubKey(subKeyName, writable: true);
                        writeSubKey?.SetValue("IsPromoted", targetPromoted, RegistryValueKind.DWord);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
                {
                    // Continue scanning remaining NotifyIconSettings entries if one subkey is inaccessible
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
        {
            // Best-effort Windows 11 NotifyIconSettings update
        }
    }
}

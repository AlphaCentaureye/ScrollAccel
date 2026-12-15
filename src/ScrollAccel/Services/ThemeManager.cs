using System.IO;
using System.Security;
using System.Windows;
using Microsoft.Win32;
using ScrollAccel.Models;

namespace ScrollAccel.Services;

internal static class ThemeManager
{
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string DarkThemePackUri = "pack://application:,,,/ScrollAccel;component/Themes/DarkTheme.xaml";
    private const string LightThemePackUri = "pack://application:,,,/ScrollAccel;component/Themes/LightTheme.xaml";

    public static bool IsSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath, writable: false);
            if (key?.GetValue("AppsUseLightTheme") is int lightValue)
                return lightValue == 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
        {
            // Fallback to dark
        }

        return true;
    }

    public static bool ResolveIsDark(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Dark => true,
        AppThemeMode.Light => false,
        _ => IsSystemDarkMode()
    };

    public static void ApplyWpfTheme(AppThemeMode mode)
    {
        var app = Application.Current;
        if (app is null) return;

        bool isDark = ResolveIsDark(mode);
        var merged = app.Resources.MergedDictionaries;

        bool hasDesired = false;
        bool hasOpposite = false;
        for (int i = 0; i < merged.Count; i++)
        {
            string? src = merged[i].Source?.OriginalString;
            if (src is null) continue;

            if (src.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase))
            {
                if (isDark) hasDesired = true;
                else hasOpposite = true;
            }
            else if (src.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase))
            {
                if (!isDark) hasDesired = true;
                else hasOpposite = true;
            }
        }

        if (hasDesired && !hasOpposite)
            return;

        string targetUri = isDark ? DarkThemePackUri : LightThemePackUri;
        var newDict = new ResourceDictionary { Source = new Uri(targetUri, UriKind.Absolute) };

        for (int i = merged.Count - 1; i >= 0; i--)
        {
            string? src = merged[i].Source?.OriginalString;
            if (src is not null && (src.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                                    src.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                merged.RemoveAt(i);
            }
        }

        merged.Insert(0, newDict);
    }
}

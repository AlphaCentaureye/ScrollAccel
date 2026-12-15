using Microsoft.Win32;
using ScrollAccel.Models;
using System.Windows;

namespace ScrollAccel.Services;

public static class ThemeManager
{
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private static bool? _currentAppliedIsDark;

    public static bool IsSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath, writable: false);
            if (key?.GetValue("AppsUseLightTheme") is int lightValue)
                return lightValue == 0;
        }
        catch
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

        var merged = app.Resources.MergedDictionaries;
        if (_currentAppliedIsDark is null)
        {
            for (int i = 0; i < merged.Count; i++)
            {
                string? src = merged[i].Source?.OriginalString;
                if (src is null) continue;
                if (src.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase))
                {
                    _currentAppliedIsDark = true;
                    break;
                }
                if (src.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase))
                {
                    _currentAppliedIsDark = false;
                    break;
                }
            }
        }

        bool isDark = ResolveIsDark(mode);
        if (_currentAppliedIsDark == isDark)
            return;

        string themeUri = isDark
            ? "Themes/DarkTheme.xaml"
            : "Themes/LightTheme.xaml";

        var newDict = new ResourceDictionary
        {
            Source = new Uri(themeUri, UriKind.Relative)
        };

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
        _currentAppliedIsDark = isDark;
    }
}

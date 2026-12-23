using System.Windows;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace JoyConEsp.Companion.App.Services;

/// <summary>System / Light / Dark theme with the system accent colour (WPF-UI).</summary>
public sealed class ThemeService
{
    private readonly ILogger<ThemeService> _log;
    private Window? _window;
    private bool _watching;

    public ThemeService(ILogger<ThemeService> log) => _log = log;

    public AppTheme Current { get; private set; } = AppTheme.System;

    public void Attach(Window window)
    {
        _window = window;
        Apply(Current);
    }

    public void Apply(AppTheme theme)
    {
        Current = theme;
        try
        {
            var target = theme switch
            {
                AppTheme.Light => ApplicationTheme.Light,
                AppTheme.Dark => ApplicationTheme.Dark,
                _ => SystemThemeToApp(),
            };
            if (SystemParameters.HighContrast) target = ApplicationTheme.HighContrast;

            ApplicationThemeManager.Apply(target, WindowBackdropType.Mica, updateAccent: true);

            if (_window is not null)
            {
                if (theme == AppTheme.System && !_watching)
                {
                    SystemThemeWatcher.Watch(_window, WindowBackdropType.Mica, updateAccents: true);
                    _watching = true;
                }
                else if (theme != AppTheme.System && _watching)
                {
                    SystemThemeWatcher.UnWatch(_window);
                    _watching = false;
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not apply theme {Theme}", theme);
        }
    }

    private static ApplicationTheme SystemThemeToApp() => ApplicationThemeManager.GetSystemTheme() switch
    {
        SystemTheme.Dark or SystemTheme.CapturedMotion or SystemTheme.Glow => ApplicationTheme.Dark,
        SystemTheme.HC1 or SystemTheme.HC2 or SystemTheme.HCBlack or SystemTheme.HCWhite => ApplicationTheme.HighContrast,
        _ => ApplicationTheme.Light,
    };
}

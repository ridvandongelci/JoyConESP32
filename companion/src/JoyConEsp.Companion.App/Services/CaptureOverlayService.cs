using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Views.Windows;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Hosting;

namespace JoyConEsp.Companion.App.Services;

/// <summary>Shows the "● Capturing" overlay while capture is active (if enabled in settings).</summary>
public sealed class CaptureOverlayService : IHostedService
{
    private readonly IInputEngine _engine;
    private readonly ISettingsStore _settings;
    private readonly IUiDispatcher _ui;
    private CaptureOverlayWindow? _window;

    public CaptureOverlayService(IInputEngine engine, ISettingsStore settings, IUiDispatcher ui)
    {
        _engine = engine;
        _settings = settings;
        _ui = ui;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _engine.CaptureStateChanged += OnChanged;
        _settings.Saved += OnChanged;
        _ui.Post(Update);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _engine.CaptureStateChanged -= OnChanged;
        _settings.Saved -= OnChanged;
        _ui.Post(() => _window?.Close());
        return Task.CompletedTask;
    }

    private void OnChanged(object? sender, EventArgs e) => _ui.Post(Update);

    private void Update()
    {
        bool show = _engine.CaptureState == CaptureState.Active && _settings.Current.ShowCaptureOverlay;
        if (show)
        {
            _window ??= new CaptureOverlayWindow();
            _window.SetText($"Capturing — {_settings.Current.Capture.ToggleHotkey} to release");
            _window.FadeIn();
        }
        else
        {
            _window?.FadeOut();
        }
    }
}

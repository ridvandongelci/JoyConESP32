using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Device;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.ViewModels;

/// <summary>About page: versions, links, third-party notices and a diagnostics bundle for bug reports.</summary>
public sealed partial class AboutViewModel : ObservableObject, IPageViewModel
{
    private readonly IDongleManager _dongle;
    private readonly DiagnosticsService _diagnostics;
    private readonly IDialogService _dialogs;
    private readonly INotificationService _notify;
    private readonly ILogger<AboutViewModel> _log;

    public AboutViewModel(IDongleManager dongle, DiagnosticsService diagnostics, IDialogService dialogs, INotificationService notify, ILogger<AboutViewModel> log)
    {
        _dongle = dongle;
        _diagnostics = diagnostics;
        _dialogs = dialogs;
        _notify = notify;
        _log = log;
    }

    public string ProductName => AppInfo.ProductName;

    public string AppVersion => AppInfo.Version;

    public string Runtime => $"{AppInfo.RuntimeDescription} on {AppInfo.OsDescription}";

    [ObservableProperty] private string _boardText = "";
    [ObservableProperty] private bool _isCreatingDiagnostics;

    /// <summary>Open-source components the app ships with, and their licences.</summary>
    public IReadOnlyList<ThirdPartyNotice> Notices { get; } =
    [
        new(".NET", "MIT", "https://github.com/dotnet/runtime"),
        new("WPF UI (lepoco)", "MIT", "https://github.com/lepoco/wpfui"),
        new("CommunityToolkit.Mvvm", "MIT", "https://github.com/CommunityToolkit/dotnet"),
        new("Velopack", "MIT", "https://github.com/velopack/velopack"),
        new("Serilog", "Apache-2.0", "https://github.com/serilog/serilog"),
        new("ESP-IDF (firmware)", "Apache-2.0", "https://github.com/espressif/esp-idf"),
        new("JoyConDroid (Switch controller protocol research)", "see project", "https://github.com/TeamJCD/JoyConDroid"),
    ];

    public void OnNavigatedTo()
    {
        var info = _dongle.Info;
        BoardText = info is null
            ? "No board connected."
            : $"Firmware {info.FirmwareVersion} (build {info.BuildId}), protocol {info.ProtocolVersion}, Bluetooth {info.BluetoothAddress}";
    }

    public void OnNavigatedFrom()
    {
    }

    [RelayCommand]
    private static void OpenProject() => AppInfo.OpenExternal(AppInfo.ProjectUrl);

    [RelayCommand]
    private static void ReportProblem() => AppInfo.OpenExternal(AppInfo.IssuesUrl);

    [RelayCommand]
    private static void OpenLink(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url)) AppInfo.OpenExternal(url);
    }

    [RelayCommand]
    private async Task CreateDiagnosticsAsync()
    {
        var path = _dialogs.PickSaveFile("Save diagnostics", "Zip archive (*.zip)|*.zip", DiagnosticsService.DefaultFileName);
        if (path is null) return;
        IsCreatingDiagnostics = true;
        try
        {
            var saved = await _diagnostics.CreateAsync(path).ConfigureAwait(true);
            _notify.Notify("Diagnostics saved", "Attach the file to your bug report. It contains logs and settings, not your amiibo.", NotifyKind.Success,
                onClick: () => AppInfo.RevealInExplorer(saved));
            AppInfo.RevealInExplorer(saved);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Creating diagnostics failed");
            await _dialogs.ShowErrorAsync("Couldn't save diagnostics", HelpText.ForException(ex), ex.ToString()).ConfigureAwait(true);
        }
        finally
        {
            IsCreatingDiagnostics = false;
        }
    }
}

/// <summary>A third-party component and its licence.</summary>
public sealed record ThirdPartyNotice(string Name, string License, string Url);

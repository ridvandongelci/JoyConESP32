using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// Notification-area icon. The icon shows the state (grey: no board, blue+green:
/// connected, red dot: capturing). The menu offers Open, Capture on/off, Profile ▸,
/// Switch ▸ (connect, disconnect, controller type), Amiibo ▸ and Exit, so a stuck capture can
/// always be released from here.
/// </summary>
public sealed class TrayService : IDisposable
{
    private readonly IDongleManager _dongle;
    private readonly IInputEngine _engine;
    private readonly ProfileManager _profiles;
    private readonly AmiiboController _amiibo;
    private readonly ISettingsStore _settings;
    private readonly IAppShell _shell;
    private readonly IUiDispatcher _ui;
    private readonly ILogger<TrayService> _log;
    private readonly IServiceProvider _services; // ControllerLinkService needs notifications, which need the tray: resolve it late
    private Forms.NotifyIcon? _icon;
    private Drawing.Icon? _iconConnected, _iconDisconnected, _iconCapturing;
    private Action? _balloonAction;

    public TrayService(IDongleManager dongle, IInputEngine engine, ProfileManager profiles, AmiiboController amiibo,
        ISettingsStore settings, IAppShell shell, IUiDispatcher ui, IServiceProvider services, ILogger<TrayService> log)
    {
        _services = services;
        _dongle = dongle;
        _engine = engine;
        _profiles = profiles;
        _amiibo = amiibo;
        _settings = settings;
        _shell = shell;
        _ui = ui;
        _log = log;
    }

    /// <summary>Creates the icon. Call on the UI thread.</summary>
    public void Initialize()
    {
        if (_icon is not null) return;
        _iconConnected = LoadIcon("tray-connected.ico");
        _iconDisconnected = LoadIcon("tray-disconnected.ico");
        _iconCapturing = LoadIcon("tray-capturing.ico");

        _icon = new Forms.NotifyIcon
        {
            Icon = _iconDisconnected,
            Text = AppInfo.ProductName,
            Visible = true,
            ContextMenuStrip = new Forms.ContextMenuStrip(),
        };
        _icon.ContextMenuStrip.Opening += (_, _) => BuildMenu(_icon.ContextMenuStrip);
        BuildMenu(_icon.ContextMenuStrip);
        _icon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) _shell.ShowMainWindow();
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            var action = _balloonAction ?? _shell.ShowMainWindow;
            _balloonAction = null;
            action();
        };

        _dongle.StateChanged += (_, _) => _ui.Post(UpdateIcon);
        _dongle.StatusChanged += (_, _) => _ui.Post(UpdateIcon);
        _engine.CaptureStateChanged += (_, _) => _ui.Post(UpdateIcon);
        UpdateIcon();
    }

    public void ShowBalloon(string title, string message, NotifyKind kind, Action? onClick)
    {
        _ui.Post(() =>
        {
            if (_icon is null) return;
            _balloonAction = onClick;
            var icon = kind switch
            {
                NotifyKind.Error => Forms.ToolTipIcon.Error,
                NotifyKind.Warning => Forms.ToolTipIcon.Warning,
                _ => Forms.ToolTipIcon.Info,
            };
            _icon.ShowBalloonTip(5000, title, string.IsNullOrEmpty(message) ? " " : message, icon);
        });
    }

    private void UpdateIcon()
    {
        if (_icon is null) return;
        bool capturing = _engine.CaptureState == CaptureState.Active;
        bool connected = _dongle.State == DongleState.Connected;
        _icon.Icon = capturing ? _iconCapturing : connected ? _iconConnected : _iconDisconnected;

        string status = StatusLine();
        string text = $"{AppInfo.ProductName}\n{status}";
        if (capturing) text += "\nCapturing input";
        _icon.Text = text.Length > 127 ? text[..127] : text;
    }

    private string StatusLine()
    {
        var s = _dongle.Status;
        return _dongle.State switch
        {
            DongleState.Connected when s is not null => HelpText.BluetoothText(s.BluetoothState, s.Flags, s.PlayerNumber, s.IsSetUp),
            DongleState.Connected => "Board connected",
            DongleState.Connecting => "Connecting to the board…",
            DongleState.NeedsFirmware => "The board needs firmware",
            DongleState.Busy => "Installing firmware…",
            DongleState.Error => "Board problem — open the app",
            _ => "No board connected",
        };
    }

    private void BuildMenu(Forms.ContextMenuStrip menu)
    {
        menu.Items.Clear();
        var open = new Forms.ToolStripMenuItem("Open JoyConESP Companion", null, (_, _) => _shell.ShowMainWindow());
        open.Font = new Drawing.Font(open.Font, Drawing.FontStyle.Bold);
        menu.Items.Add(open);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem(StatusLine()) { Enabled = false });

        string hotkey = _settings.Current.Capture.ToggleHotkey.ToString();
        var capture = new Forms.ToolStripMenuItem($"Capture input\t{hotkey}", null, (_, _) => _engine.CaptureEnabled = !_engine.CaptureEnabled)
        {
            Checked = _engine.CaptureEnabled,
        };
        menu.Items.Add(capture);

        var profileMenu = new Forms.ToolStripMenuItem("Profile");
        foreach (var p in _profiles.Profiles)
        {
            var id = p.Id;
            profileMenu.DropDownItems.Add(new Forms.ToolStripMenuItem(p.IsBuiltIn ? $"{p.Name} (template)" : p.Name, null,
                (_, _) => Run(() => _profiles.ActivateAsync(id)))
            {
                Checked = p.Id == _profiles.Active.Id,
            });
        }
        menu.Items.Add(profileMenu);

        var link = _services.GetRequiredService<ControllerLinkService>();
        var switchMenu = new Forms.ToolStripMenuItem("Switch");
        var status = _dongle.Status;
        bool boardUp = _dongle.State == DongleState.Connected && status is not null;
        if (status?.BluetoothState == BluetoothState.Off)
        {
            switchMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("Connect", null, (_, _) => _ = link.ConnectAsync()) { Enabled = boardUp });
        }
        else
        {
            switchMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("Disconnect", null, (_, _) => _ = link.DisconnectAsync())
            {
                Enabled = boardUp && status!.BluetoothState != BluetoothState.Starting,
            });
        }
        switchMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
        foreach (var type in new[] { Switch.ControllerType.Pro, Switch.ControllerType.LeftJoyCon, Switch.ControllerType.RightJoyCon })
        {
            switchMenu.DropDownItems.Add(new Forms.ToolStripMenuItem($"Play as {HelpText.ControllerName(type)}", null, (_, _) =>
            {
                _shell.ShowMainWindow(); // the confirmation is a dialog in the main window
                _ = link.ChangeTypeAsync(type);
            })
            {
                Enabled = boardUp,
                Checked = status?.ControllerType == type,
            });
        }
        menu.Items.Add(switchMenu);

        var amiiboMenu = new Forms.ToolStripMenuItem("Amiibo");
        var selected = _amiibo.Selected;
        bool connected = _dongle.State == DongleState.Connected;
        amiiboMenu.DropDownItems.Add(new Forms.ToolStripMenuItem(selected is null ? "Tap amiibo (none selected)" : $"Tap {selected.Name}", null,
            (_, _) => Run(async () => { await _amiibo.TapAsync().ConfigureAwait(false); }))
        {
            Enabled = connected && selected is not null,
        });
        amiiboMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("Take off the reader", null, (_, _) => Run(_amiibo.RemoveFromReaderAsync))
        {
            Enabled = connected && _amiibo.IsOnReader,
        });
        amiiboMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
        amiiboMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("Open amiibo library", null, (_, _) =>
        {
            _shell.ShowMainWindow();
            _shell.Navigate(AppPage.Amiibo);
        }));
        menu.Items.Add(amiiboMenu);

        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Exit", null, (_, _) => _shell.Exit()));
    }

    private void Run(Func<Task> action)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Tray action failed");
                ShowBalloon("That didn't work", HelpText.ForException(ex), NotifyKind.Warning, null);
            }
        });
    }

    private Drawing.Icon? LoadIcon(string name)
    {
        try
        {
            var info = System.Windows.Application.GetResourceStream(new Uri($"pack://application:,,,/JoyConEsp.Companion.App;component/Assets/{name}"));
            if (info is null) return null;
            using var stream = info.Stream;
            return new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not load tray icon {Name}", name);
            return Drawing.SystemIcons.Application;
        }
    }

    public void Dispose()
    {
        if (_icon is not null)
        {
            _icon.Visible = false;
            _icon.ContextMenuStrip?.Dispose();
            _icon.Dispose();
            _icon = null;
        }
        _iconConnected?.Dispose();
        _iconDisconnected?.Dispose();
        _iconCapturing?.Dispose();
    }
}

using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Serilog;

namespace JoyConEsp.Companion.App.Infrastructure;

/// <summary>
/// Global exception handling: logs every unhandled exception, writes a crash
/// report next to the logs and shows a friendly dialog with "Copy details" and
/// "Open logs folder". The dialog is plain WPF so it works even if the theme failed.
/// </summary>
public static class CrashHandler
{
    private static int s_dialogOpen;
    private static int s_dispatcherErrors;

    public static void Install()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString());
            Report(ex, fatal: e.IsTerminating, source: "AppDomain");
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // Background task faults are logged but don't interrupt the user.
            Log.Error(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };
    }

    /// <summary>Hooks the WPF dispatcher. Call once the Application exists.</summary>
    public static void InstallDispatcherHandler(Application app)
    {
        app.DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        int count = Interlocked.Increment(ref s_dispatcherErrors);
        // Keep running after a UI error unless it keeps happening (a render loop failure).
        bool fatal = count > 5;
        Report(e.Exception, fatal, "Dispatcher");
        e.Handled = !fatal;
        if (fatal)
        {
            Log.CloseAndFlush();
            Environment.Exit(1);
        }
    }

    public static void Report(Exception ex, bool fatal, string source = "App")
    {
        Log.Fatal(ex, "Unhandled exception ({Source}, fatal={Fatal})", source, fatal);
        string details = BuildDetails(ex, source);
        string? crashFile = WriteCrashFile(details);

        if (Interlocked.Exchange(ref s_dialogOpen, 1) == 1) return;
        try
        {
            ShowDialog(details, crashFile, fatal);
        }
        catch (Exception dialogError)
        {
            Log.Error(dialogError, "Could not show the crash dialog");
        }
        finally
        {
            Interlocked.Exchange(ref s_dialogOpen, 0);
            // The runtime terminates the process after a fatal AppDomain error: flush now.
            if (fatal) Log.CloseAndFlush();
        }
    }

    private static string BuildDetails(Exception ex, string source)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{AppInfo.ProductName} {AppInfo.Version}");
        sb.AppendLine($"Time: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"OS: {AppInfo.OsDescription}");
        sb.AppendLine($"Runtime: {AppInfo.RuntimeDescription}");
        sb.AppendLine($"Source: {source}");
        sb.AppendLine();
        sb.AppendLine(ex.ToString());
        return sb.ToString();
    }

    private static string? WriteCrashFile(string details)
    {
        try
        {
            Directory.CreateDirectory(AppInfo.LogDirectory);
            string path = Path.Combine(AppInfo.LogDirectory, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(path, details);
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void ShowDialog(string details, string? crashFile, bool fatal)
    {
        var app = Application.Current;
        if (app is not null && app.Dispatcher.CheckAccess())
        {
            BuildWindow(details, crashFile, fatal).ShowDialog();
            return;
        }

        if (app is not null && !app.Dispatcher.HasShutdownStarted && !fatal)
        {
            app.Dispatcher.Invoke(() => BuildWindow(details, crashFile, fatal).ShowDialog());
            return;
        }

        // No usable UI thread (startup failure or fatal background error): use a fresh STA thread.
        var thread = new Thread(() => BuildWindow(details, crashFile, fatal).ShowDialog());
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    private static Window BuildWindow(string details, string? crashFile, bool fatal)
    {
        var window = new Window
        {
            Title = $"{AppInfo.ProductName} — something went wrong",
            Width = 620,
            Height = 460,
            MinWidth = 480,
            MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Topmost = true,
            ShowInTaskbar = true,
            Background = SystemColors.WindowBrush,
        };
        try
        {
            window.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(
                new Uri("pack://application:,,,/JoyConEsp.Companion.App;component/Assets/app.ico"));
        }
        catch (Exception)
        {
            // Icon is cosmetic.
        }

        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = new TextBlock
        {
            Text = fatal ? "The app has to close" : "Sorry, something went wrong",
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        };
        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
            Text = (fatal
                ? "An unexpected error stopped the app. Your settings, profiles and amiibo are safe. "
                : "An unexpected error happened. You can keep using the app; if things look wrong, restart it. ")
                + "If this keeps happening, please report it with the details below (they contain no personal data).",
        };
        var box = new TextBox
        {
            Text = details,
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        Button MakeButton(string text, Action onClick, bool isDefault = false)
        {
            var b = new Button { Content = text, MinWidth = 120, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0), IsDefault = isDefault };
            b.Click += (_, _) => onClick();
            return b;
        }

        buttons.Children.Add(MakeButton("Copy details", () =>
        {
            try { Clipboard.SetText(details); } catch (Exception) { /* clipboard busy */ }
        }));
        buttons.Children.Add(MakeButton("Open logs folder", () =>
        {
            if (crashFile is not null) AppInfo.RevealInExplorer(crashFile);
            else AppInfo.OpenExternal(AppInfo.LogDirectory);
        }));
        buttons.Children.Add(MakeButton("Report a problem", () => AppInfo.OpenExternal(AppInfo.IssuesUrl)));
        buttons.Children.Add(MakeButton(fatal ? "Close" : "Continue", window.Close, isDefault: true));

        Grid.SetRow(title, 0);
        Grid.SetRow(message, 1);
        Grid.SetRow(box, 2);
        Grid.SetRow(buttons, 3);
        root.Children.Add(title);
        root.Children.Add(message);
        root.Children.Add(box);
        root.Children.Add(buttons);
        window.Content = root;
        return window;
    }
}

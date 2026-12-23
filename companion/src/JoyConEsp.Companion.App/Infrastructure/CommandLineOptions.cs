namespace JoyConEsp.Companion.App.Infrastructure;

/// <summary>Command-line switches the app understands.</summary>
public sealed record CommandLineOptions
{
    /// <summary>Start hidden in the tray (used by the "Start with Windows" entry).</summary>
    public bool Minimized { get; init; }

    /// <summary>Bring the window to the front (forwarded to a running instance).</summary>
    public bool Show { get; init; }

    /// <summary>Debug: show the setup wizard even if it was completed.</summary>
    public bool ForceOnboarding { get; init; }

    /// <summary>Debug: don't show the setup wizard at start, even if setup isn't completed.</summary>
    public bool SkipOnboarding { get; init; }

    /// <summary>Use the simulated dongle (demo mode, no hardware needed).</summary>
    public bool Demo { get; init; }

    /// <summary>Verbose logging regardless of the setting.</summary>
    public bool Verbose { get; init; }

    /// <summary>Open this page after start (--page=controls): for screenshots, docs and testing.</summary>
    public string? StartPage { get; init; }

    public IReadOnlyList<string> Raw { get; init; } = [];

    public static CommandLineOptions Parse(IEnumerable<string> args)
    {
        var list = args.ToList();
        bool Has(string name) => list.Any(a =>
            string.Equals(a, "--" + name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "/" + name, StringComparison.OrdinalIgnoreCase));

        return new CommandLineOptions
        {
            Minimized = Has("minimized"),
            Show = Has("show"),
            ForceOnboarding = Has("onboarding"),
            SkipOnboarding = Has("skip-onboarding"),
            Demo = Has("demo"),
            Verbose = Has("verbose"),
            StartPage = list.Select(a => a.StartsWith("--page=", StringComparison.OrdinalIgnoreCase) ? a[7..] : null).LastOrDefault(p => p is not null),
            Raw = list,
        };
    }
}

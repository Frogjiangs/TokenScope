namespace TokenScope.Core.Configuration;

public enum SingleInstanceCommand
{
    StartupNoop,
    ShowCompact,
    ShowOverlay,
    OpenDashboard
}

public sealed record AppLaunchOptions
{
    public bool SmokeTest { get; init; }
    public bool Startup { get; init; }
    public string? DataDirectory { get; init; }
    public string? SessionsRoot { get; init; }
    public string? StartView { get; init; }
    public bool IsolatedInstance { get; init; }
    public string? FixtureRoot { get; init; }

    public bool StartDashboardHost => Startup || (SmokeTest && StartView is null);

    public SingleInstanceCommand ActivationCommand => Startup
        ? SingleInstanceCommand.StartupNoop
        : StartView switch
        {
            "compact" => SingleInstanceCommand.ShowCompact,
            "overlay" => SingleInstanceCommand.ShowOverlay,
            _ => SingleInstanceCommand.OpenDashboard
        };

    /// <summary>
    /// What a launch asks of the instance it starts: the same surface it would
    /// ask a running instance for, so the first launch opens the dashboard just
    /// like the second. A startup launch stays in the tray, as does a plain
    /// launch while "start minimized" is on; smoke tests drive their own views.
    /// </summary>
    public SingleInstanceCommand? InitialCommand(bool startMinimized) =>
        SmokeTest || Startup || (StartView is null && startMinimized)
            ? null
            : ActivationCommand;

    public static AppLaunchOptions Parse(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var smokeTest = false;
        var startup = false;
        string? dataDirectory = null;
        string? sessionsRoot = null;
        string? startView = null;
        var isolatedInstance = false;
        string? fixtureRoot = null;

        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (string.IsNullOrWhiteSpace(argument)
                || !argument.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Unknown argument '{argument}'.",
                    nameof(arguments));
            }

            if (!seen.Add(argument))
            {
                throw new ArgumentException(
                    $"Argument '{argument}' was specified more than once.",
                    nameof(arguments));
            }

            switch (argument.ToLowerInvariant())
            {
                case "--smoke-test":
                    smokeTest = true;
                    break;
                case "--startup":
                    startup = true;
                    break;
                case "--data-dir":
                    dataDirectory = ReadPathValue(arguments, ref index, argument);
                    break;
                case "--sessions-root":
                    sessionsRoot = ReadPathValue(arguments, ref index, argument);
                    break;
                case "--start-view":
                {
                    var value = ReadValue(arguments, ref index, argument)
                        .Trim()
                        .ToLowerInvariant();
                    startView = value is "compact" or "overlay"
                        ? value
                        : throw new ArgumentException(
                            "--start-view must be compact or overlay.",
                            nameof(arguments));
                    break;
                }
                case "--isolated-instance":
                    isolatedInstance = true;
                    break;
                case "--fixture-root":
                    fixtureRoot = ReadPathValue(arguments, ref index, argument);
                    break;
                default:
                    throw new ArgumentException(
                        $"Unknown argument '{argument}'.",
                        nameof(arguments));
            }
        }

        if (startup && startView is not null)
        {
            throw new ArgumentException(
                "--startup cannot be combined with --start-view.",
                nameof(arguments));
        }

        if (startup && smokeTest)
        {
            throw new ArgumentException(
                "--startup cannot be combined with --smoke-test.",
                nameof(arguments));
        }

        if (fixtureRoot is not null && (!isolatedInstance || sessionsRoot is not null))
        {
            throw new ArgumentException(
                "--fixture-root requires --isolated-instance and cannot be combined with --sessions-root.",
                nameof(arguments));
        }

        if (isolatedInstance && dataDirectory is null)
        {
            throw new ArgumentException(
                "--isolated-instance requires an explicit --data-dir.",
                nameof(arguments));
        }

        if (isolatedInstance && smokeTest)
        {
            throw new ArgumentException(
                "--isolated-instance cannot be combined with --smoke-test.",
                nameof(arguments));
        }

        return new AppLaunchOptions
        {
            SmokeTest = smokeTest,
            Startup = startup,
            DataDirectory = dataDirectory,
            SessionsRoot = sessionsRoot,
            StartView = startView,
            IsolatedInstance = isolatedInstance,
            FixtureRoot = fixtureRoot
        };
    }

    public static string ToWireCommand(SingleInstanceCommand command) =>
        command switch
        {
            SingleInstanceCommand.StartupNoop => "startup-noop",
            SingleInstanceCommand.ShowCompact => "show-compact",
            SingleInstanceCommand.ShowOverlay => "show-overlay",
            SingleInstanceCommand.OpenDashboard => "open-dashboard",
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };

    public static bool TryParseWireCommand(
        string? value,
        out SingleInstanceCommand command)
    {
        command = value?.Trim().ToLowerInvariant() switch
        {
            "startup-noop" => SingleInstanceCommand.StartupNoop,
            "show-compact" => SingleInstanceCommand.ShowCompact,
            "show-overlay" => SingleInstanceCommand.ShowOverlay,
            "open-dashboard" => SingleInstanceCommand.OpenDashboard,
            _ => (SingleInstanceCommand)(-1)
        };
        return Enum.IsDefined(command);
    }

    private static string ReadPathValue(
        IReadOnlyList<string> arguments,
        ref int index,
        string name) =>
        Path.GetFullPath(ReadValue(arguments, ref index, name));

    private static string ReadValue(
        IReadOnlyList<string> arguments,
        ref int index,
        string name)
    {
        if (index + 1 >= arguments.Count
            || string.IsNullOrWhiteSpace(arguments[index + 1])
            || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"{name} requires a value.",
                nameof(arguments));
        }

        index++;
        return arguments[index];
    }
}

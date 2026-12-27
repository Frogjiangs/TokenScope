using System.Text;
using System.Text.RegularExpressions;

namespace TokenScope.Core.OpenTelemetry;

public sealed record CodexOtelConfigurationDiagnostic(
    string State,
    string ConfigPath,
    bool ConfigExists,
    DateTimeOffset? ConfigLastWriteAtUtc,
    int OtelTableCount,
    string EndpointState,
    string ProtocolState,
    string AuthorizationState,
    string LogUserPromptState,
    string RestartState,
    IReadOnlyList<string> IssueCodes,
    CodexCliResolution Cli);

/// <summary>
/// Read-only diagnostics for the user's Codex OTel configuration. Header
/// values are intentionally reduced to categorical state and never enter a DTO.
/// TOML checks reject high-confidence structural errors but are not a complete
/// TOML parser; a ready state additionally requires telemetry from a restarted
/// Codex process.
/// </summary>
public sealed partial class CodexOtelConfigurationInspector
{
    private const long MaximumConfigBytes = 1024 * 1024;
    private const char TomlPathSeparator = '\u001f';

    private readonly string _configPath;
    private readonly CodexCliExecutableResolver _cliResolver;

    public CodexOtelConfigurationInspector(
        string codexHome,
        CodexCliExecutableResolver? cliResolver = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codexHome);
        _configPath = Path.Combine(Path.GetFullPath(codexHome), "config.toml");
        _cliResolver = cliResolver ?? new CodexCliExecutableResolver();
    }

    public string ConfigPath => _configPath;

    public async Task<CodexOtelConfigurationDiagnostic> InspectAsync(
        int expectedPort,
        DateTimeOffset? lastReceivedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var cli = await _cliResolver.ResolveAsync(cancellationToken);
        return InspectFile(
            _configPath,
            expectedPort,
            lastReceivedAtUtc,
            cli);
    }

    public static CodexOtelConfigurationDiagnostic InspectFile(
        string configPath,
        int expectedPort,
        DateTimeOffset? lastReceivedAtUtc,
        CodexCliResolution cli)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(cli);
        if (expectedPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedPort));
        }

        var fullPath = Path.GetFullPath(configPath);
        if (!File.Exists(fullPath))
        {
            return BuildMissing(fullPath, cli, "config_missing");
        }

        string config;
        DateTimeOffset lastWriteAtUtc;
        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length > MaximumConfigBytes)
            {
                return BuildMissing(
                    fullPath,
                    cli,
                    "config_too_large",
                    configExists: true,
                    configLastWriteAtUtc: info.LastWriteTimeUtc);
            }

            config = File.ReadAllText(fullPath, Encoding.UTF8);
            lastWriteAtUtc = info.LastWriteTimeUtc;
        }
        catch
        {
            return BuildMissing(
                fullPath,
                cli,
                "config_read_failed",
                configExists: true);
        }

        var parsed = Parse(config, expectedPort);
        var configurationComplete =
            parsed.IsValid
            && parsed.OtelTableCount == 1
            && string.Equals(parsed.EndpointState, "matches", StringComparison.Ordinal)
            && string.Equals(parsed.ProtocolState, "json", StringComparison.Ordinal)
            && string.Equals(parsed.AuthorizationState, "bearer", StringComparison.Ordinal)
            && string.Equals(parsed.LogUserPromptState, "false", StringComparison.Ordinal);
        var restartState = EvaluateRestartState(
            configurationComplete,
            lastWriteAtUtc,
            lastReceivedAtUtc,
            cli);
        var issues = parsed.IssueCodes.ToList();
        if (!string.Equals(cli.State, "ready", StringComparison.Ordinal))
        {
            issues.Add("cli_unavailable");
        }

        if (string.Equals(restartState, "restart_required", StringComparison.Ordinal))
        {
            issues.Add("codex_restart_required");
        }
        else if (string.Equals(restartState, "awaiting_telemetry", StringComparison.Ordinal))
        {
            issues.Add("telemetry_not_observed");
        }
        else if (string.Equals(restartState, "process_state_unknown", StringComparison.Ordinal))
        {
            issues.Add("codex_process_state_unknown");
        }

        var state = !configurationComplete
            || !string.Equals(cli.State, "ready", StringComparison.Ordinal)
                ? "action_required"
                : restartState switch
                {
                    "restart_required" => "restart_required",
                    "awaiting_telemetry" => "awaiting_telemetry",
                    "process_state_unknown" => "action_required",
                    "confirmed" => "ready",
                    _ => "configured"
                };
        return new CodexOtelConfigurationDiagnostic(
            state,
            fullPath,
            true,
            lastWriteAtUtc,
            parsed.OtelTableCount,
            parsed.EndpointState,
            parsed.ProtocolState,
            parsed.AuthorizationState,
            parsed.LogUserPromptState,
            restartState,
            issues.Distinct(StringComparer.Ordinal).ToArray(),
            cli);
    }

    private static ParsedConfiguration Parse(string config, int expectedPort)
    {
        var otelTableCount = 0;
        var exporterTableCount = 0;
        var headersTableCount = 0;
        var inlineExporterSeen = false;
        var endpointSeen = false;
        var protocolSeen = false;
        var authorizationSeen = false;
        var logUserPromptSeen = false;
        var invalid = !IsConservativelyValidToml(config);
        var section = ConfigurationSection.Other;
        string? endpoint = null;
        string? protocol = null;
        var authorizationState = "missing";
        var logUserPromptState = "missing";
        var multiline = '\0';
        using var reader = new StringReader(config);
        while (reader.ReadLine() is { } rawLine)
        {
            var line = StripCommentAndMultilineContent(rawLine, ref multiline).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (TableHeaderPattern().IsMatch(line))
            {
                section = line switch
                {
                    "[otel]" => ConfigurationSection.Otel,
                    "[otel.exporter.\"otlp-http\"]" =>
                        ConfigurationSection.OtlpHttpExporter,
                    "[otel.exporter.\"otlp-http\".headers]" =>
                        ConfigurationSection.OtlpHttpHeaders,
                    _ => ConfigurationSection.Other
                };

                switch (section)
                {
                    case ConfigurationSection.Otel:
                        otelTableCount++;
                        invalid |= otelTableCount > 1;
                        break;
                    case ConfigurationSection.OtlpHttpExporter:
                        exporterTableCount++;
                        invalid |= exporterTableCount > 1 || inlineExporterSeen;
                        break;
                    case ConfigurationSection.OtlpHttpHeaders:
                        headersTableCount++;
                        invalid |= headersTableCount > 1;
                        break;
                }

                continue;
            }

            if (line.StartsWith("[", StringComparison.Ordinal))
            {
                invalid |= section is ConfigurationSection.Otel
                    or ConfigurationSection.OtlpHttpExporter
                    or ConfigurationSection.OtlpHttpHeaders
                    || line.StartsWith("[otel", StringComparison.Ordinal);
                section = ConfigurationSection.Other;
                continue;
            }

            switch (section)
            {
                case ConfigurationSection.Otel
                    when HasKeyPrefix(line, "log_user_prompt"):
                    {
                        var match = LogUserPromptPattern().Match(line);
                        var duplicate = logUserPromptSeen;
                        invalid |= duplicate || !match.Success;
                        logUserPromptSeen = true;
                        if (!duplicate)
                        {
                            logUserPromptState = !match.Success
                                ? "invalid"
                                : match.Groups["value"].Value switch
                                {
                                    "false" => "false",
                                    "true" => "true",
                                    _ => "invalid"
                                };
                        }

                        break;
                    }
                case ConfigurationSection.Otel
                    when HasKeyPrefix(line, "exporter"):
                    {
                        var match = InlineExporterPattern().Match(line);
                        var duplicate = inlineExporterSeen
                            || exporterTableCount > 0
                            || endpointSeen
                            || protocolSeen
                            || authorizationSeen;
                        invalid |= duplicate || !match.Success;
                        inlineExporterSeen = true;
                        if (duplicate)
                        {
                            break;
                        }

                        if (!match.Success)
                        {
                            endpoint = null;
                            protocol = null;
                            authorizationState = "invalid";
                            break;
                        }

                        endpoint = CaptureBasicString(match, "endpoint");
                        protocol = CaptureBasicString(match, "protocol");
                        authorizationState = EvaluateAuthorization(match.Value);
                        endpointSeen = true;
                        protocolSeen = true;
                        authorizationSeen = true;
                        break;
                    }
                case ConfigurationSection.OtlpHttpExporter
                    when HasKeyPrefix(line, "endpoint"):
                    {
                        var match = EndpointPattern().Match(line);
                        var duplicate = endpointSeen;
                        invalid |= duplicate || !match.Success;
                        endpointSeen = true;
                        if (!duplicate)
                        {
                            endpoint = match.Success
                                ? CaptureBasicString(match)
                                : null;
                        }

                        break;
                    }
                case ConfigurationSection.OtlpHttpExporter
                    when HasKeyPrefix(line, "protocol"):
                    {
                        var match = ProtocolPattern().Match(line);
                        var duplicate = protocolSeen;
                        invalid |= duplicate || !match.Success;
                        protocolSeen = true;
                        if (!duplicate)
                        {
                            protocol = match.Success
                                ? CaptureBasicString(match)
                                : null;
                        }

                        break;
                    }
                case ConfigurationSection.OtlpHttpHeaders
                    when HasKeyPrefix(line, "authorization"):
                    {
                        var match = AuthorizationAssignmentPattern().Match(line);
                        var duplicate = authorizationSeen;
                        invalid |= duplicate || !match.Success;
                        authorizationSeen = true;
                        if (!duplicate)
                        {
                            authorizationState = match.Success
                                ? EvaluateAuthorization(match.Value)
                                : "invalid";
                        }

                        break;
                    }
            }
        }

        invalid |= multiline != '\0';
        invalid |= headersTableCount > 0 && exporterTableCount == 0;
        invalid |= exporterTableCount > 0 && inlineExporterSeen;
        var endpointState = EvaluateEndpoint(endpoint, expectedPort);
        var protocolState = protocol is null
            ? "missing"
            : string.Equals(protocol, "json", StringComparison.OrdinalIgnoreCase)
                ? "json"
                : "other";

        var issues = new List<string>();
        if (otelTableCount == 0)
        {
            issues.Add("otel_table_missing");
        }
        else if (otelTableCount > 1)
        {
            issues.Add("otel_table_duplicate");
        }

        if (invalid)
        {
            issues.Add("otel_configuration_invalid");
        }
        else
        {
            // This non-blocking issue makes the validation boundary explicit.
            // State remains ready only when EvaluateRestartState also observes
            // telemetry from a process started after the config was written.
            issues.Add("toml_validation_partial");
        }

        AddMismatchIssue(issues, endpointState, "matches", "endpoint");
        AddMismatchIssue(issues, protocolState, "json", "protocol");
        AddMismatchIssue(issues, authorizationState, "bearer", "authorization");
        AddMismatchIssue(issues, logUserPromptState, "false", "log_user_prompt");
        return new ParsedConfiguration(
            otelTableCount,
            !invalid,
            endpointState,
            protocolState,
            authorizationState,
            logUserPromptState,
            issues);
    }

    private static string EvaluateEndpoint(string? endpoint, int expectedPort)
    {
        if (endpoint is null)
        {
            return "missing";
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.AbsolutePath, "/v1/logs", StringComparison.Ordinal)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return "invalid";
        }

        if (!string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal))
        {
            return uri.IsLoopback ? "other_loopback" : "non_loopback";
        }

        return uri.Port == expectedPort ? "matches" : "other_loopback";
    }

    private static string EvaluateAuthorization(string section)
    {
        var match = AuthorizationPattern().Match(section);
        if (!match.Success)
        {
            return "missing";
        }

        // Do not extract the header value. Only inspect the fixed scheme prefix
        // in-place so no secret-bearing string enters the diagnostic model.
        return BearerAuthorizationPattern().IsMatch(match.Value)
            ? "bearer"
            : "configured_non_bearer";
    }

    private static string EvaluateRestartState(
        bool configurationComplete,
        DateTimeOffset configLastWriteAtUtc,
        DateTimeOffset? lastReceivedAtUtc,
        CodexCliResolution cli)
    {
        if (!configurationComplete)
        {
            return "not_applicable";
        }

        if (cli.OldestRunningProcessStartedAtUtc is { } processStarted
            && processStarted < configLastWriteAtUtc)
        {
            return "restart_required";
        }

        if (HasIncompleteProcessSnapshot(cli)
            || (cli.RunningProcessCount > 0
                && cli.OldestRunningProcessStartedAtUtc is null))
        {
            return "process_state_unknown";
        }

        if (cli.RunningProcessCount == 0)
        {
            return "codex_not_running";
        }

        if (cli.OldestRunningProcessStartedAtUtc is { } newProcessStarted
            && newProcessStarted >= configLastWriteAtUtc
            && lastReceivedAtUtc >= newProcessStarted)
        {
            return "confirmed";
        }

        return "awaiting_telemetry";
    }

    private static bool HasIncompleteProcessSnapshot(CodexCliResolution cli)
    {
        return cli.FailureCodes.Any(
            static code => code is
                "process_enumeration_failed"
                or "process_start_time_unavailable");
    }

    private static CodexOtelConfigurationDiagnostic BuildMissing(
        string configPath,
        CodexCliResolution cli,
        string issue,
        bool configExists = false,
        DateTimeOffset? configLastWriteAtUtc = null)
    {
        var issues = string.Equals(cli.State, "ready", StringComparison.Ordinal)
            ? new[] { issue }
            : new[] { issue, "cli_unavailable" };
        return new CodexOtelConfigurationDiagnostic(
            "action_required",
            configPath,
            configExists,
            configLastWriteAtUtc,
            0,
            "unknown",
            "unknown",
            "unknown",
            "unknown",
            "not_applicable",
            issues,
            cli);
    }

    private static void AddMismatchIssue(
        ICollection<string> issues,
        string state,
        string expected,
        string name)
    {
        if (!string.Equals(state, expected, StringComparison.Ordinal))
        {
            issues.Add($"{name}_{state}");
        }
    }

    private static bool HasKeyPrefix(string line, string key)
    {
        var candidate = line.AsSpan().TrimStart();
        if (!candidate.StartsWith(key, StringComparison.Ordinal))
        {
            return false;
        }

        return candidate.Length == key.Length
            || candidate[key.Length] == '='
            || char.IsWhiteSpace(candidate[key.Length]);
    }

    private static string CaptureBasicString(
        Match match,
        string groupName = "value")
    {
        var raw = match.Groups[groupName].Value;
        var result = new StringBuilder(raw.Length);
        var escaped = false;
        foreach (var character in raw)
        {
            if (escaped)
            {
                result.Append(
                    character switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => character
                    });
                escaped = false;
            }
            else if (character == '\\')
            {
                escaped = true;
            }
            else
            {
                result.Append(character);
            }
        }

        if (escaped)
        {
            result.Append('\\');
        }

        return result.ToString();
    }

    private static bool IsConservativelyValidToml(string config)
    {
        var multilineQuote = '\0';
        var arrayDepth = 0;
        var inlineTableDepth = 0;
        var previousCollectionTokenWasComma = false;
        var currentTablePath = string.Empty;
        var currentTableSupportsStructuralChecks = true;
        var explicitTables = new HashSet<string>(StringComparer.Ordinal);
        var arrayTables = new HashSet<string>(StringComparer.Ordinal);
        var knownTables = new HashSet<string>(StringComparer.Ordinal);
        var definedValues = new HashSet<string>(StringComparer.Ordinal);
        using var reader = new StringReader(config);
        while (reader.ReadLine() is { } line)
        {
            if (multilineQuote != '\0'
                || arrayDepth > 0
                || inlineTableDepth > 0)
            {
                if (!TryScanTomlValueFragment(
                        line,
                        0,
                        ref multilineQuote,
                        ref arrayDepth,
                        ref inlineTableDepth,
                        ref previousCollectionTokenWasComma,
                        out _))
                {
                    return false;
                }

                continue;
            }

            var firstContent = 0;
            while (firstContent < line.Length
                   && char.IsWhiteSpace(line[firstContent]))
            {
                firstContent++;
            }

            if (firstContent == line.Length || line[firstContent] == '#')
            {
                continue;
            }

            if (line[firstContent] == '[')
            {
                if (!TryParseTomlTableHeader(
                        line[firstContent..],
                        out var tablePath,
                        out var isArrayTable))
                {
                    return false;
                }

                currentTablePath = tablePath;
                if (isArrayTable)
                {
                    arrayTables.Add(tablePath);
                    currentTableSupportsStructuralChecks = false;
                    continue;
                }

                currentTableSupportsStructuralChecks =
                    !IsDescendantOfAnyTomlPath(tablePath, arrayTables);
                if (currentTableSupportsStructuralChecks
                    && (!explicitTables.Add(tablePath)
                        || HasValueAtOrAboveTomlPath(tablePath, definedValues)))
                {
                    return false;
                }

                if (currentTableSupportsStructuralChecks)
                {
                    knownTables.Add(tablePath);
                    AddTomlParentPaths(tablePath, knownTables);
                }

                continue;
            }

            if (!TryFindTomlAssignment(line, out var separator)
                || !TryNormalizeTomlDottedKey(
                    line[..separator],
                    out var assignmentPath))
            {
                return false;
            }

            if (currentTableSupportsStructuralChecks)
            {
                var fullAssignmentPath = CombineTomlPaths(
                    currentTablePath,
                    assignmentPath);
                if (HasValueAtOrAboveTomlPath(
                        fullAssignmentPath,
                        definedValues)
                    || knownTables.Contains(fullAssignmentPath))
                {
                    return false;
                }

                definedValues.Add(fullAssignmentPath);
                AddTomlParentPaths(fullAssignmentPath, knownTables);
            }

            if (!TryScanTomlValueFragment(
                    line,
                    separator + 1,
                    ref multilineQuote,
                    ref arrayDepth,
                    ref inlineTableDepth,
                    ref previousCollectionTokenWasComma,
                    out var sawValue)
                || !sawValue)
            {
                return false;
            }
        }

        return multilineQuote == '\0'
            && arrayDepth == 0
            && inlineTableDepth == 0;
    }

    private static bool TryParseTomlTableHeader(
        string line,
        out string normalizedPath,
        out bool arrayTable)
    {
        normalizedPath = string.Empty;
        arrayTable = false;
        if (!TryStripTomlComment(line, out var withoutComment))
        {
            return false;
        }

        var header = withoutComment.Trim();
        arrayTable = header.StartsWith("[[", StringComparison.Ordinal);
        var openingLength = arrayTable ? 2 : 1;
        var closingLength = arrayTable ? 2 : 1;
        var closing = arrayTable ? "]]" : "]";
        if (!header.EndsWith(closing, StringComparison.Ordinal)
            || header.Length <= openingLength + closingLength)
        {
            return false;
        }

        var key = header.Substring(
            openingLength,
            header.Length - openingLength - closingLength);
        return TryNormalizeTomlDottedKey(key, out normalizedPath);
    }

    private static bool TryStripTomlComment(
        string line,
        out string withoutComment)
    {
        var quote = '\0';
        var escaped = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (quote == '"')
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    quote = '\0';
                }

                continue;
            }

            if (quote == '\'')
            {
                if (character == '\'')
                {
                    quote = '\0';
                }

                continue;
            }

            if (character is '"' or '\'')
            {
                quote = character;
            }
            else if (character == '#')
            {
                withoutComment = line[..index];
                return true;
            }
        }

        withoutComment = line;
        return quote == '\0' && !escaped;
    }

    private static bool TryFindTomlAssignment(
        string line,
        out int separator)
    {
        var quote = '\0';
        var escaped = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (quote == '"')
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    quote = '\0';
                }

                continue;
            }

            if (quote == '\'')
            {
                if (character == '\'')
                {
                    quote = '\0';
                }

                continue;
            }

            if (character is '"' or '\'')
            {
                quote = character;
            }
            else if (character == '=')
            {
                separator = index;
                return true;
            }
            else if (character == '#')
            {
                break;
            }
        }

        separator = -1;
        return false;
    }

    private static bool TryNormalizeTomlDottedKey(
        string key,
        out string normalizedPath)
    {
        normalizedPath = string.Empty;
        var segments = new List<string>();
        var index = 0;
        var segmentExpected = true;
        while (true)
        {
            while (index < key.Length && char.IsWhiteSpace(key[index]))
            {
                index++;
            }

            if (index == key.Length)
            {
                if (segmentExpected)
                {
                    return false;
                }

                normalizedPath = string.Join(
                    TomlPathSeparator,
                    segments.Select(
                        static segment =>
                            segment.Length.ToString(
                                System.Globalization.CultureInfo.InvariantCulture)
                            + ":"
                            + segment));
                return true;
            }

            if (!segmentExpected)
            {
                if (key[index] != '.')
                {
                    return false;
                }

                index++;
                segmentExpected = true;
                continue;
            }

            if (key[index] is '"' or '\'')
            {
                var quote = key[index++];
                var segment = new StringBuilder();
                var closed = false;
                while (index < key.Length)
                {
                    var character = key[index++];
                    if (quote == '"' && character == '\\')
                    {
                        var escapeStart = index - 1;
                        if (!TryConsumeTomlBasicEscape(key, ref index))
                        {
                            return false;
                        }

                        segment.Append(
                            key,
                            escapeStart,
                            index - escapeStart);
                    }
                    else if (character == quote)
                    {
                        closed = true;
                        break;
                    }
                    else if (IsForbiddenSingleLineTomlStringCharacter(character))
                    {
                        return false;
                    }
                    else
                    {
                        segment.Append(character);
                    }
                }

                if (!closed)
                {
                    return false;
                }

                segments.Add(segment.ToString());
            }
            else
            {
                var segmentStart = index;
                while (index < key.Length && IsTomlBareKeyCharacter(key[index]))
                {
                    index++;
                }

                if (index == segmentStart)
                {
                    return false;
                }

                segments.Add(key[segmentStart..index]);
            }

            segmentExpected = false;
        }
    }

    private static string CombineTomlPaths(string tablePath, string keyPath)
    {
        return tablePath.Length == 0
            ? keyPath
            : tablePath + TomlPathSeparator + keyPath;
    }

    private static bool HasValueAtOrAboveTomlPath(
        string path,
        ISet<string> definedValues)
    {
        if (definedValues.Contains(path))
        {
            return true;
        }

        for (var index = path.IndexOf(TomlPathSeparator);
             index >= 0;
             index = path.IndexOf(TomlPathSeparator, index + 1))
        {
            if (definedValues.Contains(path[..index]))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddTomlParentPaths(
        string path,
        ISet<string> knownTables)
    {
        for (var index = path.IndexOf(TomlPathSeparator);
             index >= 0;
             index = path.IndexOf(TomlPathSeparator, index + 1))
        {
            knownTables.Add(path[..index]);
        }
    }

    private static bool IsDescendantOfAnyTomlPath(
        string path,
        IEnumerable<string> possibleAncestors)
    {
        return possibleAncestors.Any(
            ancestor => path.Length > ancestor.Length
                && path.StartsWith(ancestor, StringComparison.Ordinal)
                && path[ancestor.Length] == TomlPathSeparator);
    }

    private static bool IsTomlBareKeyCharacter(char character)
    {
        return character is >= 'a' and <= 'z'
            or >= 'A' and <= 'Z'
            or >= '0' and <= '9'
            or '_' or '-';
    }

    private static bool TryScanTomlValueFragment(
        string line,
        int startIndex,
        ref char multilineQuote,
        ref int arrayDepth,
        ref int inlineTableDepth,
        ref bool previousCollectionTokenWasComma,
        out bool sawValue)
    {
        sawValue = multilineQuote != '\0'
            || arrayDepth > 0
            || inlineTableDepth > 0;
        var valueComplete = false;
        var index = startIndex;
        while (index < line.Length)
        {
            if (multilineQuote != '\0')
            {
                sawValue = true;
                var closing = FindMultilineClosing(
                    line,
                    index,
                    multilineQuote);
                if (closing < 0)
                {
                    return true;
                }

                index = closing + 3;
                multilineQuote = '\0';
                valueComplete = arrayDepth == 0 && inlineTableDepth == 0;
                continue;
            }

            var character = line[index];
            if (char.IsWhiteSpace(character))
            {
                index++;
                continue;
            }

            if (character == '#')
            {
                return true;
            }

            if (valueComplete)
            {
                return false;
            }

            if (character is '"' or '\'')
            {
                sawValue = true;
                if (index + 2 < line.Length
                    && line[index + 1] == character
                    && line[index + 2] == character)
                {
                    multilineQuote = character;
                    previousCollectionTokenWasComma = false;
                    index += 3;
                    continue;
                }

                if (!TryConsumeSingleLineTomlString(
                        line,
                        ref index,
                        character))
                {
                    return false;
                }

                previousCollectionTokenWasComma = false;
                valueComplete = arrayDepth == 0 && inlineTableDepth == 0;
                continue;
            }

            if (character == '?')
            {
                return false;
            }

            sawValue = true;
            switch (character)
            {
                case '[':
                    arrayDepth++;
                    previousCollectionTokenWasComma = false;
                    break;
                case ']':
                    if (arrayDepth == 0)
                    {
                        return false;
                    }

                    arrayDepth--;
                    previousCollectionTokenWasComma = false;
                    valueComplete = arrayDepth == 0 && inlineTableDepth == 0;
                    break;
                case '{':
                    inlineTableDepth++;
                    previousCollectionTokenWasComma = false;
                    break;
                case '}':
                    if (inlineTableDepth == 0)
                    {
                        return false;
                    }

                    inlineTableDepth--;
                    previousCollectionTokenWasComma = false;
                    valueComplete = arrayDepth == 0 && inlineTableDepth == 0;
                    break;
                case ',':
                    if ((arrayDepth == 0 && inlineTableDepth == 0)
                        || previousCollectionTokenWasComma)
                    {
                        return false;
                    }

                    previousCollectionTokenWasComma = true;
                    break;
                default:
                    previousCollectionTokenWasComma = false;
                    break;
            }

            index++;
        }

        return true;
    }

    private static bool TryConsumeSingleLineTomlString(
        string line,
        ref int index,
        char quote)
    {
        index++;
        while (index < line.Length)
        {
            var character = line[index++];
            if (quote == '"' && character == '\\')
            {
                if (!TryConsumeTomlBasicEscape(line, ref index))
                {
                    return false;
                }
            }
            else if (character == quote)
            {
                return true;
            }
            else if (IsForbiddenSingleLineTomlStringCharacter(character))
            {
                return false;
            }
        }

        return false;
    }

    private static bool TryConsumeTomlBasicEscape(
        string text,
        ref int index)
    {
        if (index >= text.Length)
        {
            return false;
        }

        var escape = text[index++];
        if (escape is '"' or '\\' or 'b' or 't' or 'n' or 'f' or 'r')
        {
            return true;
        }

        var digitCount = escape switch
        {
            'u' => 4,
            'U' => 8,
            _ => 0
        };
        if (digitCount == 0 || index + digitCount > text.Length)
        {
            return false;
        }

        long scalar = 0;
        for (var offset = 0; offset < digitCount; offset++)
        {
            var digit = text[index + offset];
            var value = digit switch
            {
                >= '0' and <= '9' => digit - '0',
                >= 'a' and <= 'f' => digit - 'a' + 10,
                >= 'A' and <= 'F' => digit - 'A' + 10,
                _ => -1
            };
            if (value < 0)
            {
                return false;
            }

            scalar = scalar * 16 + value;
        }

        index += digitCount;
        return scalar <= 0x10ffff
            && scalar is not (>= 0xd800 and <= 0xdfff);
    }

    private static bool IsForbiddenSingleLineTomlStringCharacter(
        char character)
    {
        return character < '\u0009'
            || character is > '\u0009' and < '\u0020'
            || character == '\u007f';
    }

    private static int FindMultilineClosing(
        string line,
        int startIndex,
        char quote)
    {
        for (var index = startIndex; index < line.Length; index++)
        {
            if (line[index] != quote)
            {
                continue;
            }

            var runEnd = index + 1;
            while (runEnd < line.Length && line[runEnd] == quote)
            {
                runEnd++;
            }

            if (runEnd - index >= 3)
            {
                var closing = runEnd - 3;
                if (quote != '"' || !IsEscapedTomlQuote(line, closing))
                {
                    return closing;
                }
            }

            index = runEnd - 1;
        }

        return -1;
    }

    private static bool IsEscapedTomlQuote(string line, int quoteIndex)
    {
        var slashCount = 0;
        for (var index = quoteIndex - 1;
             index >= 0 && line[index] == '\\';
             index--)
        {
            slashCount++;
        }

        return slashCount % 2 != 0;
    }

    private static string StripCommentAndMultilineContent(
        string line,
        ref char multilineQuote)
    {
        var result = new StringBuilder(line.Length);
        var singleQuoted = false;
        var doubleQuoted = false;
        var escaped = false;
        for (var index = 0; index < line.Length; index++)
        {
            if (multilineQuote != '\0')
            {
                var delimiter = new string(multilineQuote, 3);
                var closing = line.IndexOf(delimiter, index, StringComparison.Ordinal);
                if (closing < 0)
                {
                    return result.ToString();
                }

                index = closing + 2;
                multilineQuote = '\0';
                continue;
            }

            var character = line[index];
            if (!singleQuoted && !doubleQuoted
                && (character == '\'' || character == '"')
                && index + 2 < line.Length
                && line[index + 1] == character
                && line[index + 2] == character)
            {
                result.Append(character).Append(character);
                multilineQuote = character;
                index += 2;
                continue;
            }

            if (!singleQuoted && !doubleQuoted && character == '#')
            {
                break;
            }

            result.Append(character);
            if (doubleQuoted)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    doubleQuoted = false;
                }
            }
            else if (singleQuoted)
            {
                if (character == '\'')
                {
                    singleQuoted = false;
                }
            }
            else if (character == '"')
            {
                doubleQuoted = true;
            }
            else if (character == '\'')
            {
                singleQuoted = true;
            }
        }

        return result.ToString();
    }

    [GeneratedRegex(
        @"^\[(?:\[[^\[\]]+\]\]|[^\[\]]+)\]$",
        RegexOptions.CultureInvariant)]
    private static partial Regex TableHeaderPattern();

    [GeneratedRegex(
        @"^\s*endpoint\s*=\s*""(?<value>(?:\\(?:[""\\btnfr]|u[0-9A-Fa-f]{4}|U[0-9A-Fa-f]{8})|[^""\\\x00-\x1F\x7F])*)""\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex EndpointPattern();

    [GeneratedRegex(
        @"^\s*protocol\s*=\s*""(?<value>(?:\\(?:[""\\btnfr]|u[0-9A-Fa-f]{4}|U[0-9A-Fa-f]{8})|[^""\\\x00-\x1F\x7F])*)""\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ProtocolPattern();

    [GeneratedRegex(
        @"\bauthorization\s*=\s*""(?:\\(?:[""\\btnfr]|u[0-9A-Fa-f]{4}|U[0-9A-Fa-f]{8})|[^""\\\x00-\x1F\x7F])*""",
        RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationPattern();

    [GeneratedRegex(
        @"^\s*authorization\s*=\s*""(?:\\(?:[""\\btnfr]|u[0-9A-Fa-f]{4}|U[0-9A-Fa-f]{8})|[^""\\\x00-\x1F\x7F])*""\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationAssignmentPattern();

    [GeneratedRegex(
        @"\bauthorization\s*=\s*""Bearer[ \t]+(?:\\.|[^""\\\r\n])+""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BearerAuthorizationPattern();

    [GeneratedRegex(
        @"^\s*log_user_prompt\s*=\s*(?<value>true|false)\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex LogUserPromptPattern();

    [GeneratedRegex(
        @"^\s*exporter\s*=\s*\{\s*(?:otlp-http|""otlp-http"")\s*=\s*\{\s*endpoint\s*=\s*""(?<endpoint>(?:\\(?:[""\\btnfr]|u[0-9A-Fa-f]{4}|U[0-9A-Fa-f]{8})|[^""\\\x00-\x1F\x7F])*)""\s*,\s*protocol\s*=\s*""(?<protocol>(?:\\(?:[""\\btnfr]|u[0-9A-Fa-f]{4}|U[0-9A-Fa-f]{8})|[^""\\\x00-\x1F\x7F])*)""\s*,\s*headers\s*=\s*\{\s*authorization\s*=\s*""(?:\\(?:[""\\btnfr]|u[0-9A-Fa-f]{4}|U[0-9A-Fa-f]{8})|[^""\\\x00-\x1F\x7F])*""\s*\}\s*\}\s*\}\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex InlineExporterPattern();

    private enum ConfigurationSection
    {
        Other,
        Otel,
        OtlpHttpExporter,
        OtlpHttpHeaders
    }

    private sealed record ParsedConfiguration(
        int OtelTableCount,
        bool IsValid,
        string EndpointState,
        string ProtocolState,
        string AuthorizationState,
        string LogUserPromptState,
        IReadOnlyList<string> IssueCodes);
}

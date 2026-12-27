using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TokenScope.Core.OpenTelemetry;

public sealed record CodexOtelConfigPreview(
    string State,
    string ConfigPath,
    bool ConfigExists,
    string OriginalSha256,
    string ProposedSha256,
    bool HasChanges,
    string Diff,
    IReadOnlyList<string> IssueCodes);

public sealed record CodexOtelConfigApplyResult(
    string State,
    string ConfigPath,
    string? BackupPath,
    string CurrentSha256,
    DateTimeOffset CompletedAtUtc,
    bool RestartRequired,
    string Message);

/// <summary>
/// Manages only the root Codex <c>[otel]</c> family enclosed by TokenScope's
/// ownership markers. An existing user-owned OTel family is left untouched and
/// must be merged manually. Every permitted mutation is guarded by a preview
/// hash, explicit confirmation, adjacent backup, atomic replace, and a
/// post-write semantic check.
/// </summary>
public sealed class CodexOtelConfigurationManager
{
    private const long MaximumConfigBytes = 1024 * 1024;
    private const string ManagedBlockBegin =
        "# BEGIN TokenScope managed Codex OpenTelemetry";
    private const string ManagedBlockEnd =
        "# END TokenScope managed Codex OpenTelemetry";

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);
    private static readonly Regex TopLevelOtelAssignmentPattern = new(
        @"^otel\s*=",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));
    private static readonly Regex AuthorizationPattern = new(
        @"(?im)(authorization\s*=\s*""Bearer\s+)[^""]+("")",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private readonly string _configPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CodexOtelConfigurationManager(string codexHome)
        : this(
            Path.Combine(
                Path.GetFullPath(
                    string.IsNullOrWhiteSpace(codexHome)
                        ? throw new ArgumentException(
                            "A Codex home directory is required.",
                            nameof(codexHome))
                        : codexHome),
                "config.toml"),
            configPathIsResolved: true)
    {
    }

    private CodexOtelConfigurationManager(
        string configPath,
        bool configPathIsResolved)
    {
        _ = configPathIsResolved;
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        _configPath = Path.GetFullPath(configPath);
    }

    public string ConfigPath => _configPath;

    public static CodexOtelConfigurationManager FromConfigPath(
        string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        var fullPath = Path.GetFullPath(configPath);
        if (!string.Equals(
                Path.GetFileName(fullPath),
                "config.toml",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "The managed Codex configuration path must end in config.toml.",
                nameof(configPath));
        }

        return new CodexOtelConfigurationManager(
            fullPath,
            configPathIsResolved: true);
    }

    public async Task<CodexOtelConfigPreview> PreviewAsync(
        int expectedPort,
        string snippet,
        CancellationToken cancellationToken = default)
    {
        ValidateExpectedPort(expectedPort);
        ValidateSnippet(snippet);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var prepared = await PrepareAsync(snippet, cancellationToken);
            return CreatePreview(prepared);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CodexOtelConfigApplyResult> ApplyAsync(
        int expectedPort,
        string snippet,
        string expectedOriginalSha256,
        bool confirmed,
        CancellationToken cancellationToken = default)
    {
        ValidateExpectedPort(expectedPort);
        ValidateSnippet(snippet);
        if (!confirmed)
        {
            throw new ArgumentException(
                "Applying the Codex OTel configuration requires explicit confirmation.",
                nameof(confirmed));
        }

        ValidateSha256(expectedOriginalSha256, nameof(expectedOriginalSha256));
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var prepared = await PrepareAsync(snippet, cancellationToken);
            if (prepared.IssueCodes.Count > 0)
            {
                var userOwned = prepared.IssueCodes.Contains(
                    "otel_user_owned_configuration",
                    StringComparer.Ordinal);
                return new CodexOtelConfigApplyResult(
                    "blocked",
                    _configPath,
                    null,
                    prepared.OriginalSha256,
                    DateTimeOffset.UtcNow,
                    false,
                    userOwned
                        ? "Existing user-owned [otel] configuration was left unchanged. Merge the TokenScope snippet manually."
                        : "Codex config.toml could not be transformed conservatively.");
            }

            if (!string.Equals(
                    prepared.OriginalSha256,
                    expectedOriginalSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                return new CodexOtelConfigApplyResult(
                    "conflict",
                    _configPath,
                    null,
                    prepared.OriginalSha256,
                    DateTimeOffset.UtcNow,
                    false,
                    "Codex config.toml changed after preview. Refresh the preview before applying.");
            }

            if (prepared.OriginalBytes.AsSpan().SequenceEqual(prepared.ProposedBytes))
            {
                return new CodexOtelConfigApplyResult(
                    "unchanged",
                    _configPath,
                    null,
                    prepared.OriginalSha256,
                    DateTimeOffset.UtcNow,
                    false,
                    "The Codex OTel configuration already matches TokenScope.");
            }

            var directory = Path.GetDirectoryName(_configPath)
                            ?? throw new InvalidOperationException(
                                "The Codex configuration directory could not be resolved.");
            Directory.CreateDirectory(directory);
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff");
            var backupPath = prepared.ConfigExists
                ? Path.Combine(directory, $"config.toml.tokenscope-{stamp}.bak")
                : null;
            var temporaryPath = Path.Combine(
                directory,
                $"config.toml.tokenscope-{stamp}-{Guid.NewGuid():N}.tmp");
            try
            {
                await WriteThroughAsync(
                    temporaryPath,
                    prepared.ProposedBytes,
                    cancellationToken);
                var temporaryDiagnostic = InspectCandidate(
                    temporaryPath,
                    expectedPort);
                if (!IsSemanticallyReady(temporaryDiagnostic))
                {
                    return new CodexOtelConfigApplyResult(
                        "failed",
                        _configPath,
                        null,
                        prepared.OriginalSha256,
                        DateTimeOffset.UtcNow,
                        false,
                        "The generated Codex OTel configuration failed semantic validation.");
                }

                if (prepared.ConfigExists)
                {
                    File.Replace(
                        temporaryPath,
                        _configPath,
                        backupPath,
                        ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(temporaryPath, _configPath);
                }

                var appliedDiagnostic = InspectCandidate(
                    _configPath,
                    expectedPort);
                if (!IsSemanticallyReady(appliedDiagnostic))
                {
                    await RestoreAfterFailedValidationAsync(
                        backupPath,
                        prepared.ConfigExists,
                        cancellationToken);
                    return new CodexOtelConfigApplyResult(
                        "rolled_back",
                        _configPath,
                        backupPath,
                        prepared.OriginalSha256,
                        DateTimeOffset.UtcNow,
                        false,
                        "Post-write validation failed and the original configuration was restored.");
                }

                return new CodexOtelConfigApplyResult(
                    "applied",
                    _configPath,
                    backupPath,
                    prepared.ProposedSha256,
                    DateTimeOffset.UtcNow,
                    true,
                    "Codex OTel configuration applied. Restart Codex to begin a new telemetry batch.");
            }
            finally
            {
                TryDelete(temporaryPath);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CodexOtelConfigApplyResult> RollbackAsync(
        string backupPath,
        string expectedCurrentSha256,
        bool confirmed,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        ValidateSha256(expectedCurrentSha256, nameof(expectedCurrentSha256));
        if (!confirmed)
        {
            throw new ArgumentException(
                "Rolling back the Codex OTel configuration requires explicit confirmation.",
                nameof(confirmed));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var fullBackupPath = Path.GetFullPath(backupPath);
            var configDirectory = Path.GetDirectoryName(_configPath)
                                  ?? throw new InvalidOperationException(
                                      "The Codex configuration directory could not be resolved.");
            if (!string.Equals(
                    Path.GetDirectoryName(fullBackupPath),
                    configDirectory,
                    StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(fullBackupPath).StartsWith(
                    "config.toml.tokenscope-",
                    StringComparison.Ordinal)
                || !fullBackupPath.EndsWith(".bak", StringComparison.Ordinal))
            {
                return BlockedRollback(
                    expectedCurrentSha256,
                    "The requested backup is outside the managed Codex configuration directory.");
            }

            if (!File.Exists(fullBackupPath))
            {
                return BlockedRollback(
                    expectedCurrentSha256,
                    "The requested Codex configuration backup no longer exists.");
            }

            var current = await ReadConfigAsync(cancellationToken);
            if (!string.Equals(
                    current.Sha256,
                    expectedCurrentSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                return new CodexOtelConfigApplyResult(
                    "conflict",
                    _configPath,
                    fullBackupPath,
                    current.Sha256,
                    DateTimeOffset.UtcNow,
                    false,
                    "Codex config.toml changed after the rollback request was prepared.");
            }

            var backup = await ReadBoundedFileAsync(
                fullBackupPath,
                cancellationToken);
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff");
            var rollbackSafetyPath = Path.Combine(
                configDirectory,
                $"config.toml.tokenscope-before-rollback-{stamp}.bak");
            var temporaryPath = Path.Combine(
                configDirectory,
                $"config.toml.tokenscope-rollback-{stamp}-{Guid.NewGuid():N}.tmp");
            try
            {
                await WriteThroughAsync(temporaryPath, backup, cancellationToken);
                File.Replace(
                    temporaryPath,
                    _configPath,
                    rollbackSafetyPath,
                    ignoreMetadataErrors: true);
                var restored = await ReadConfigAsync(cancellationToken);
                return new CodexOtelConfigApplyResult(
                    "rolled_back",
                    _configPath,
                    rollbackSafetyPath,
                    restored.Sha256,
                    DateTimeOffset.UtcNow,
                    true,
                    "The selected backup was restored. Restart Codex to apply it.");
            }
            finally
            {
                TryDelete(temporaryPath);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PreparedConfiguration> PrepareAsync(
        string snippet,
        CancellationToken cancellationToken)
    {
        ReadConfiguration current;
        try
        {
            current = await ReadConfigAsync(cancellationToken);
        }
        catch (InvalidDataException exception)
        {
            return PreparedConfiguration.Blocked(
                _configPath,
                File.Exists(_configPath),
                exception.Message);
        }
        catch (DecoderFallbackException)
        {
            return PreparedConfiguration.Blocked(
                _configPath,
                File.Exists(_configPath),
                "config_invalid_utf8");
        }
        catch (UnauthorizedAccessException)
        {
            return PreparedConfiguration.Blocked(
                _configPath,
                File.Exists(_configPath),
                "config_access_denied");
        }
        catch (IOException)
        {
            return PreparedConfiguration.Blocked(
                _configPath,
                File.Exists(_configPath),
                "config_read_failed");
        }

        var transformed = Transform(current.Text, snippet);
        if (transformed.IssueCodes.Count > 0)
        {
            return new PreparedConfiguration(
                _configPath,
                current.Exists,
                current.Bytes,
                current.Bytes,
                current.Sha256,
                current.Sha256,
                string.Empty,
                transformed.IssueCodes);
        }

        var proposedBytes = Encode(
            transformed.Text,
            current.HasUtf8Bom);
        var proposedSha256 = Hash(proposedBytes);
        return new PreparedConfiguration(
            _configPath,
            current.Exists,
            current.Bytes,
            proposedBytes,
            current.Sha256,
            proposedSha256,
            BuildDiff(transformed.RemovedLines, snippet),
            Array.Empty<string>());
    }

    private async Task<ReadConfiguration> ReadConfigAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_configPath))
        {
            var empty = Array.Empty<byte>();
            return new ReadConfiguration(
                false,
                empty,
                string.Empty,
                false,
                Hash(empty));
        }

        var bytes = await ReadBoundedFileAsync(_configPath, cancellationToken);
        var hasBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var content = StrictUtf8.GetString(
            hasBom ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes);
        return new ReadConfiguration(
            true,
            bytes,
            content,
            hasBom,
            Hash(bytes));
    }

    private static async Task<byte[]> ReadBoundedFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (info.Length > MaximumConfigBytes)
        {
            throw new InvalidDataException("config_too_large");
        }

        return await File.ReadAllBytesAsync(path, cancellationToken);
    }

    private static TransformResult Transform(string current, string snippet)
    {
        var newline = current.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : "\n";
        var normalized = current
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var lines = normalized.Split('\n').ToList();
        var kept = new List<string>(lines.Count + 8);
        var removed = new List<string>();
        var issues = new List<string>();
        var inManagedBlock = false;
        var inOtelTable = false;
        var inAnyTable = false;
        var managedBlockCount = 0;
        var hasUserOwnedOtelTable = false;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (string.Equals(trimmed, ManagedBlockBegin, StringComparison.Ordinal))
            {
                managedBlockCount++;
                inManagedBlock = true;
                removed.Add(line);
                continue;
            }

            if (inManagedBlock)
            {
                removed.Add(line);
                if (string.Equals(trimmed, ManagedBlockEnd, StringComparison.Ordinal))
                {
                    inManagedBlock = false;
                }

                continue;
            }

            if (TryReadTablePath(trimmed, out var tablePath))
            {
                inAnyTable = true;
                inOtelTable = IsRootOtelTable(tablePath);
                if (inOtelTable)
                {
                    hasUserOwnedOtelTable = true;
                    removed.Add(line);
                }
                else
                {
                    kept.Add(line);
                }

                continue;
            }

            if (trimmed.StartsWith("[otel", StringComparison.Ordinal))
            {
                issues.Add("otel_table_unparseable");
                continue;
            }

            if (!inAnyTable
                && TopLevelOtelAssignmentPattern.IsMatch(trimmed))
            {
                issues.Add("otel_top_level_assignment_unsupported");
                continue;
            }

            if (inOtelTable)
            {
                removed.Add(line);
            }
            else
            {
                kept.Add(line);
            }
        }

        if (inManagedBlock)
        {
            issues.Add("tokenscope_managed_block_unterminated");
        }

        if (managedBlockCount > 1)
        {
            issues.Add("tokenscope_managed_block_duplicate");
        }

        if (hasUserOwnedOtelTable)
        {
            issues.Add("otel_user_owned_configuration");
        }

        if (issues.Count > 0)
        {
            return new TransformResult(
                current,
                removed,
                issues.Distinct(StringComparer.Ordinal).ToArray());
        }

        while (kept.Count > 0 && string.IsNullOrWhiteSpace(kept[^1]))
        {
            kept.RemoveAt(kept.Count - 1);
        }

        if (kept.Count > 0)
        {
            kept.Add(string.Empty);
        }

        kept.Add(ManagedBlockBegin);
        kept.AddRange(
            snippet
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Trim()
                .Split('\n'));
        kept.Add(ManagedBlockEnd);
        var transformed = string.Join(newline, kept) + newline;
        return new TransformResult(
            transformed,
            removed,
            Array.Empty<string>());
    }

    private static bool TryReadTablePath(
        string trimmed,
        out string tablePath)
    {
        tablePath = string.Empty;
        if (trimmed.Length < 3 || trimmed[0] != '[')
        {
            return false;
        }

        var isArray = trimmed.StartsWith("[[", StringComparison.Ordinal);
        var closing = isArray ? "]]" : "]";
        var openingLength = isArray ? 2 : 1;
        var closingIndex = trimmed.IndexOf(
            closing,
            openingLength,
            StringComparison.Ordinal);
        if (closingIndex < openingLength)
        {
            return false;
        }

        var suffix = trimmed[(closingIndex + closing.Length)..].Trim();
        if (suffix.Length > 0 && !suffix.StartsWith('#'))
        {
            return false;
        }

        tablePath = trimmed
            .Substring(openingLength, closingIndex - openingLength)
            .Trim();
        return tablePath.Length > 0;
    }

    private static bool IsRootOtelTable(string tablePath)
    {
        return string.Equals(tablePath, "otel", StringComparison.Ordinal)
               || tablePath.StartsWith("otel.", StringComparison.Ordinal);
    }

    private static CodexOtelConfigPreview CreatePreview(
        PreparedConfiguration prepared)
    {
        var blocked = prepared.IssueCodes.Count > 0;
        var changed = !prepared.OriginalBytes.AsSpan()
            .SequenceEqual(prepared.ProposedBytes);
        return new CodexOtelConfigPreview(
            blocked ? "blocked" : changed ? "ready" : "unchanged",
            prepared.ConfigPath,
            prepared.ConfigExists,
            prepared.OriginalSha256,
            prepared.ProposedSha256,
            changed,
            prepared.Diff,
            prepared.IssueCodes);
    }

    private static string BuildDiff(
        IReadOnlyList<string> removedLines,
        string snippet)
    {
        const int maximumLines = 160;
        var builder = new StringBuilder();
        builder.AppendLine("--- config.toml");
        builder.AppendLine("+++ config.toml (TokenScope preview)");
        builder.AppendLine("@@ Codex root [otel] configuration @@");
        foreach (var line in removedLines.Take(maximumLines))
        {
            builder.Append('-');
            builder.AppendLine(RedactAuthorization(TrimDiffLine(line)));
        }

        builder.Append('+');
        builder.AppendLine(ManagedBlockBegin);
        foreach (var line in snippet
                     .Replace("\r\n", "\n", StringComparison.Ordinal)
                     .Replace('\r', '\n')
                     .Trim()
                     .Split('\n')
                     .Take(maximumLines))
        {
            builder.Append('+');
            builder.AppendLine(RedactAuthorization(TrimDiffLine(line)));
        }

        builder.Append('+');
        builder.AppendLine(ManagedBlockEnd);
        if (removedLines.Count > maximumLines)
        {
            builder.AppendLine(
                $"... {removedLines.Count - maximumLines} removed lines omitted ...");
        }

        return builder.ToString();
    }

    private static string TrimDiffLine(string line)
    {
        return line.Length <= 600 ? line : line[..600] + "…";
    }

    private static string RedactAuthorization(string line)
    {
        return AuthorizationPattern.Replace(line, "$1***$2");
    }

    private static byte[] Encode(string content, bool includeBom)
    {
        var body = Encoding.UTF8.GetBytes(content);
        if (!includeBom)
        {
            return body;
        }

        var result = new byte[Encoding.UTF8.Preamble.Length + body.Length];
        Encoding.UTF8.Preamble.CopyTo(result.AsSpan());
        body.AsSpan().CopyTo(result.AsSpan(Encoding.UTF8.Preamble.Length));
        return result;
    }

    private static async Task WriteThroughAsync(
        string path,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 16 * 1024,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private async Task RestoreAfterFailedValidationAsync(
        string? backupPath,
        bool configPreviouslyExisted,
        CancellationToken cancellationToken)
    {
        if (configPreviouslyExisted
            && backupPath is not null
            && File.Exists(backupPath))
        {
            var bytes = await ReadBoundedFileAsync(
                backupPath,
                cancellationToken);
            var temporaryPath = _configPath + $".restore-{Guid.NewGuid():N}.tmp";
            try
            {
                await WriteThroughAsync(
                    temporaryPath,
                    bytes,
                    cancellationToken);
                File.Replace(
                    temporaryPath,
                    _configPath,
                    destinationBackupFileName: null,
                    ignoreMetadataErrors: true);
            }
            finally
            {
                TryDelete(temporaryPath);
            }
        }
        else
        {
            TryDelete(_configPath);
        }
    }

    private CodexOtelConfigApplyResult BlockedRollback(
        string currentSha256,
        string message)
    {
        return new CodexOtelConfigApplyResult(
            "blocked",
            _configPath,
            null,
            currentSha256,
            DateTimeOffset.UtcNow,
            false,
            message);
    }

    private static CodexOtelConfigurationDiagnostic InspectCandidate(
        string path,
        int expectedPort)
    {
        var now = DateTimeOffset.UtcNow;
        return CodexOtelConfigurationInspector.InspectFile(
            path,
            expectedPort,
            lastReceivedAtUtc: null,
            new CodexCliResolution(
                "ready",
                "codex.exe",
                "test",
                "tokenscope-config-manager",
                0,
                null,
                now,
                Array.Empty<string>()));
    }

    private static bool IsSemanticallyReady(
        CodexOtelConfigurationDiagnostic diagnostic)
    {
        return diagnostic.ConfigExists
               && diagnostic.OtelTableCount == 1
               && string.Equals(
                   diagnostic.EndpointState,
                   "matches",
                   StringComparison.Ordinal)
               && string.Equals(
                   diagnostic.ProtocolState,
                   "json",
                   StringComparison.Ordinal)
               && string.Equals(
                   diagnostic.AuthorizationState,
                   "bearer",
                   StringComparison.Ordinal)
               && string.Equals(
                   diagnostic.LogUserPromptState,
                   "false",
                   StringComparison.Ordinal);
    }

    private static void ValidateExpectedPort(int expectedPort)
    {
        if (expectedPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedPort));
        }
    }

    private static void ValidateSnippet(string snippet)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snippet);
        if (Encoding.UTF8.GetByteCount(snippet) > 64 * 1024)
        {
            throw new ArgumentException(
                "The Codex OTel configuration snippet is too large.",
                nameof(snippet));
        }
    }

    private static void ValidateSha256(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new ArgumentException(
                "A 64-character SHA-256 value is required.",
                parameterName);
        }
    }

    private static string Hash(ReadOnlySpan<byte> bytes)
    {
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup must never mask the primary write result.
        }
    }

    private sealed record ReadConfiguration(
        bool Exists,
        byte[] Bytes,
        string Text,
        bool HasUtf8Bom,
        string Sha256);

    private sealed record PreparedConfiguration(
        string ConfigPath,
        bool ConfigExists,
        byte[] OriginalBytes,
        byte[] ProposedBytes,
        string OriginalSha256,
        string ProposedSha256,
        string Diff,
        IReadOnlyList<string> IssueCodes)
    {
        public static PreparedConfiguration Blocked(
            string path,
            bool exists,
            string issueCode)
        {
            var empty = Array.Empty<byte>();
            var emptyHash = Hash(empty);
            return new PreparedConfiguration(
                path,
                exists,
                empty,
                empty,
                emptyHash,
                emptyHash,
                string.Empty,
                new[] { issueCode });
        }
    }

    private sealed record TransformResult(
        string Text,
        IReadOnlyList<string> RemovedLines,
        IReadOnlyList<string> IssueCodes);
}

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TokenScope.Core.IO;

namespace TokenScope.Core.ClaudeCode;

public sealed record ClaudeSideCall(
    string CallKey, string RootKind, string SessionKey, DateTimeOffset ObservedAt,
    string? Plugin, string? Source, string Model);

public sealed partial class ClaudeCodeCollector
{
    private readonly Dictionary<string, SideCallCursor> _sideCallCursors = new(StringComparer.OrdinalIgnoreCase);

    private sealed record SideCallCursor(long Length, DateTime LastWriteAt, long Offset, bool Discarding);

    private static bool IsSideCallDirectory(string directory) =>
        string.Equals(Path.GetFileName(directory), "model-calls", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Path.GetFileName(Path.GetDirectoryName(directory)), "subagents", StringComparison.OrdinalIgnoreCase);

    private async Task<long> ScanSideCallsAsync(RootScan scan, bool fromStart, CancellationToken cancellationToken)
    {
        var rootKind = scan.Root.IsDefaultHome ? "dotclaude" : scan.Root.Key;
        long added = 0;
        foreach (var path in scan.SideCallFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_fixture is not null && !_fixture.AllowsSourcePath(path)) continue;
            var file = new FileInfo(path);
            if (!file.Exists) continue;
            var length = file.Length;
            var modifiedAt = file.LastWriteTimeUtc;
            _sideCallCursors.TryGetValue(path, out var previous);
            if (!fromStart && previous is not null && previous.Length == length && previous.LastWriteAt == modifiedAt)
                continue;

            var appended = !fromStart && previous is not null && length > previous.Length;
            var offset = appended ? previous!.Offset : 0;
            var discarding = appended && previous!.Discarding;
            try
            {
                while (offset < length)
                {
                    var read = await SharedJsonlReader.ReadCompleteLinesAsync(
                        _fixture?.RequireSourcePath(path) ?? path, offset, ReadChunkBytes, MaximumLineBytes, discarding, cancellationToken);
                    var calls = read.Lines.Select(line => ParseSideCall(line, rootKind)).OfType<ClaudeSideCall>().ToArray();
                    added += await _store.SaveSideCallsAsync(calls, cancellationToken);
                    var reachedTail = offset + ReadChunkBytes >= read.FileLength;
                    if (read.NextOffset <= offset) break;
                    offset = read.NextOffset;
                    discarding = read.IsDiscardingOversizedLine;
                    if (reachedTail) break;
                }

                _sideCallCursors[path] = new SideCallCursor(length, modifiedAt, offset, discarding);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The writer may have replaced or removed the file during
                // this pass. Leave its cursor unchanged for the next scan.
            }
        }

        return added;
    }

    private static ClaudeSideCall? ParseSideCall(string line, string rootKind)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (Text(root, "type") != "attachment"
                || !root.TryGetProperty("attachment", out var attachment)
                || Text(attachment, "type") != "model_call"
                || !attachment.TryGetProperty("sent", out var sent)
                || Label(sent, "model") is not { } model
                || Text(root, "sessionId") is not { Length: > 0 } session
                || !DateTimeOffset.TryParse(Text(root, "timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var observedAt))
            {
                return null;
            }

            var plugin = Label(attachment, "plugin");
            var source = Label(attachment, "source");
            var sessionKey = Hash(session.Trim().ToLowerInvariant())[..10];
            var callKey = Hash(FormattableString.Invariant(
                $"tsc.claude.s5.v1|{rootKind}|{sessionKey}|{observedAt:O}|{plugin}"));
            return new ClaudeSideCall(callKey, rootKind, sessionKey, observedAt, plugin, source, model);
        }
        catch (JsonException)
        {
            return null;
        }

        static string? Text(JsonElement item, string key) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        // These fields are enum-like names, not prompts, paths or account data.
        static string? Label(JsonElement item, string key) =>
            Text(item, key) is { Length: > 0 and <= 128 } value
                && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
                ? value : null;

        static string Hash(string text) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}

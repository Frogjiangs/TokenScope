using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TokenScope.Core.IO;

namespace TokenScope.Core.ClaudeCode;

public sealed record ClaudeSideCall(
    string CallKey, string RootKind, string SessionKey, DateTimeOffset ObservedAt,
    string? Plugin, string? Source, string Model)
{
    /// <summary>Calls sent in the same millisecond: 0 for the first of them in the file, then 1, 2 and so on.</summary>
    public int Ordinal { get; init; }
}

/// <summary>What came back from a side call. No usage when Claude Code did not write it down.</summary>
internal sealed record ClaudeSideCallOutcome(string CallKey, DateTimeOffset CompletedAt, bool Answered,
    ClaudeSideTokens? Usage, string? Speed);

public sealed partial class ClaudeCodeCollector
{
    private readonly Dictionary<string, SideCallCursor> _sideCallCursors = new(StringComparer.OrdinalIgnoreCase);

    private sealed record SideCallCursor(long Length, DateTime LastWriteAt, long Offset, bool Discarding, SideCallReader Reader);

    private static bool IsSideCallDirectory(string directory) =>
        string.Equals(Path.GetFileName(directory), "model-calls", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Path.GetFileName(Path.GetDirectoryName(directory)), "subagents", StringComparison.OrdinalIgnoreCase);

    private async Task<long> ScanSideCallsAsync(RootScan scan, bool fromStart, CancellationToken cancellationToken)
    {
        var rootKind = scan.Root.IsDefaultHome ? "dotclaude" : scan.Root.Key;
        var (calls, outcomes) = (new List<ClaudeSideCall>(), new List<ClaudeSideCallOutcome>());
        var read = new List<(string Path, SideCallCursor Cursor)>();
        foreach (var file in scan.SideCallFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = file.FullName;
            if (_fixture is not null && !_fixture.AllowsSourcePath(path)) continue;
            file.RefreshLive();
            if (!file.Exists) continue;
            var length = file.Length;
            var modifiedAt = file.LastWriteTimeUtc;
            _sideCallCursors.TryGetValue(path, out var previous);
            if (!fromStart && previous is not null && previous.Length == length && previous.LastWriteAt == modifiedAt)
                continue;

            var appended = !fromStart && previous is not null && length > previous.Length;
            var offset = appended ? previous!.Offset : 0;
            var discarding = appended && previous!.Discarding;
            // The place among calls of one millisecond, and the call an answer belongs to, follow from the lines above.
            var reader = appended ? previous!.Reader : new SideCallReader(rootKind);
            // Kept again only with all it has read stored. After a failure the file is read from its start.
            _sideCallCursors.Remove(path);
            var (firstCall, firstOutcome) = (calls.Count, outcomes.Count);
            try
            {
                while (offset < length)
                {
                    var chunk = await SharedJsonlReader.ReadCompleteLinesAsync(
                        _fixture?.RequireSourcePath(path) ?? path, offset, ReadChunkBytes, MaximumLineBytes, discarding, cancellationToken);
                    foreach (var line in chunk.Lines) reader.Read(line, calls, outcomes);
                    var reachedTail = offset + ReadChunkBytes >= chunk.FileLength;
                    if (chunk.NextOffset <= offset) break;
                    offset = chunk.NextOffset;
                    discarding = chunk.IsDiscardingOversizedLine;
                    if (reachedTail) break;
                }

                read.Add((path, new SideCallCursor(length, modifiedAt, offset, discarding, reader)));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The writer may have replaced or removed the file during
                // this pass. The next scan reads it from the start.
                calls.RemoveRange(firstCall, calls.Count - firstCall);
                outcomes.RemoveRange(firstOutcome, outcomes.Count - firstOutcome);
            }
        }

        // All files of a scan in one transaction: most of them have a line or two.
        var added = await _store.SaveSideCallsAsync(calls, cancellationToken, outcomes);
        foreach (var (path, cursor) in read) _sideCallCursors[path] = cursor;
        return added;
    }

    private sealed class SideCallReader(string rootKind)
    {
        private readonly Dictionary<(string Session, DateTimeOffset At, string? Plugin), int> _sent = [];
        // A call, its prompt and its answer are lines that each name the line before them.
        private readonly Dictionary<string, (string CallKey, int Line)> _waiting = new(StringComparer.Ordinal);
        private int _line;

        public void Read(string line, List<ClaudeSideCall> calls, List<ClaudeSideCallOutcome> outcomes)
        {
            _line++;
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var call = Text(root, "parentUuid") is { } parent && _waiting.TryGetValue(parent, out var above) ? above : default;
                if (Text(root, "type") != "attachment"
                    || !root.TryGetProperty("attachment", out var attachment)
                    || Text(attachment, "type") != "model_call")
                {
                    if (call.CallKey is not null) Wait(root, call);
                    return;
                }

                if (!DateTimeOffset.TryParse(Text(root, "timestamp"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)) return;
                if (attachment.TryGetProperty("came", out var came) && came.ValueKind == JsonValueKind.Object)
                {
                    if (call.CallKey is null) return;
                    foreach (var answered in _waiting.Where(x => x.Value == call).Select(x => x.Key).ToArray()) _waiting.Remove(answered);
                    var usage = came.TryGetProperty("usage", out var reported) && reported.ValueKind == JsonValueKind.Object
                        ? Usage(reported) : null;
                    outcomes.Add(new(call.CallKey, at, came.TryGetProperty("isAnswered", out var yes) && yes.ValueKind == JsonValueKind.True,
                        usage, usage is null ? null : Label(reported, "speed")));
                    return;
                }

                if (!attachment.TryGetProperty("sent", out var sent)
                    || Label(sent, "model") is not { } model
                    || Text(root, "sessionId") is not { Length: > 0 } session) return;
                var plugin = Label(attachment, "plugin");
                var sessionKey = Hash(session.Trim().ToLowerInvariant())[..10];
                var ordinal = _sent.GetValueOrDefault((sessionKey, at, plugin));
                _sent[(sessionKey, at, plugin)] = ordinal + 1;
                // The first one keeps the key it has always had.
                var callKey = Hash(FormattableString.Invariant(
                    $"tsc.claude.s5.v1|{rootKind}|{sessionKey}|{at:O}|{plugin}") + (ordinal == 0 ? "" : FormattableString.Invariant($"|{ordinal}")));
                calls.Add(new ClaudeSideCall(callKey, rootKind, sessionKey, at, plugin, Label(attachment, "source"), model) { Ordinal = ordinal });
                Wait(root, (callKey, _line));
            }
            catch (JsonException)
            {
            }
        }

        private void Wait(JsonElement line, (string, int) call)
        {
            if (Text(line, "uuid") is { Length: > 0 and <= 64 } uuid) _waiting[uuid] = call;
        }

        private static ClaudeSideTokens? Usage(JsonElement usage)
        {
            static long Count(JsonElement item, string key) =>
                item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
                    && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) ? Math.Max(0, count) : 0;
            var written = Count(usage, "cache_creation_input_tokens");
            var hour = usage.TryGetProperty("cache_creation", out var split) ? Count(split, "ephemeral_1h_input_tokens") : 0;
            var searches = usage.TryGetProperty("server_tool_use", out var tools) ? Count(tools, "web_search_requests") : 0;
            return hour > written ? null
                : new(Count(usage, "input_tokens"), Count(usage, "output_tokens"), written - hour, hour,
                    Count(usage, "cache_read_input_tokens"), searches);
        }
    }

    private static string? Text(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // These fields are enum-like names, not prompts, paths or account data.
    private static string? Label(JsonElement item, string key) =>
        Text(item, key) is { Length: > 0 and <= 128 } value
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? value : null;

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.IO;

namespace TokenScope.Core.T3Code;

/// <summary>
/// One Antigravity LLM call, as its own transcript records it. T3 reports a turn's input as fresh
/// plus cached input, so the three counters add up to the call's whole token count.
/// </summary>
internal readonly record struct AntigravityStepUsage(
    string ConversationId,
    DateTimeOffset At,
    string? Model,
    long FreshInput,
    long CachedInput,
    long OutputTokens)
{
    public long TotalTokens => FreshInput + CachedInput + OutputTokens;
}

/// <summary>
/// One immutable read of every Antigravity transcript, ordered by call time. For the same files the
/// fingerprint is the same in every process; it moves whenever a transcript is appended to or
/// rewritten, a conversation appears or goes away, or coverage changes.
/// </summary>
internal sealed record AntigravityLedgerSnapshot(
    OverviewLedger Ledger,
    AntigravityStepUsage[] Steps,
    long Fingerprint)
{
    public static readonly AntigravityLedgerSnapshot Empty = new(OverviewLedger.Missing, [], 0);
}

/// <summary>
/// Reads the token counters Antigravity appends to
/// <c>brain\&lt;conversation&gt;\.system_generated\logs\transcript.jsonl</c> within seconds of every
/// LLM call. T3 records a turn only once it completes, loses some completed turns as unavailable and
/// never sees subagent conversations; this ledger counts the calls themselves.
/// <para>
/// A line is decoded for five top-level fields only: created_at, model, input_tokens,
/// cache_read_tokens and output_tokens. Message text, thinking, tool calls and every other field are
/// skipped without being decoded, and nothing but the counters outlives a read. A transcript is
/// parsed again only when its length or last write time changes. transcript_full.jsonl and
/// logs\chunks repeat calls that transcript.jsonl already holds, so they are not read.
/// </para>
/// </summary>
internal sealed class AntigravityTranscriptLedger
{
    private const int ReadBufferBytes = 64 * 1024;
    private const int MaximumLineChars = 16 * 1024 * 1024;
    private const int MaximumJsonDepth = 4096;
    private const long FingerprintSeed = 0x5A17_A3C1_0D9E_4B27;
    // A step in a transcript that was cold at the last listing is counted within this interval.
    private static readonly TimeSpan FullRoundInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HotFileWindow = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Dictionary<string, CachedFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _models = new(StringComparer.Ordinal);
    private readonly string[]? _explicitRoots;
    private readonly bool _disabled;
    private readonly SourceFileTiering _tiering = new(FullRoundInterval, HotFileWindow, unlistedNameForcesFull: false);
    private AntigravityStepUsage[] _ordered = [];
    private bool _orderedStale = true;
    private AntigravityLedgerSnapshot? _published;
    private bool _lastComplete;

    public AntigravityTranscriptLedger(IReadOnlyList<string>? explicitBrainRoots = null, bool disabled = false)
    {
        _explicitRoots = explicitBrainRoots?.ToArray();
        _disabled = disabled;
    }

    /// <summary>When enabled, only transcripts in the hot set are checked between full listings of the roots.</summary>
    public bool ColdFileTiering { get; set; }

    /// <summary>Monotonic millisecond clock for the full-round interval; injectable for specs.</summary>
    internal Func<long> MonotonicMilliseconds { get; set; } = static () => Environment.TickCount64;

    /// <summary>
    /// The next read lists every transcript. The T3 turns are this ledger's naming source: when they
    /// change, a conversation that was cold may have gained steps, and the ledger must never be older
    /// than the turns it deduplicates.
    /// </summary>
    public void RequireFullRound() => _tiering.RequireFull();

    private readonly record struct CachedFile(long Length, long LastWriteTicksUtc, string ConversationId,
        AntigravityStepUsage[] Steps, long Tokens, bool Lossy);

    private enum ReadOutcome { Parsed, Missing, Failed }

    private enum LineKind { Other, Step, Unparsable, Unplaceable }

    public AntigravityLedgerSnapshot ReadSnapshot(DateTimeOffset at)
    {
        if (_disabled) return AntigravityLedgerSnapshot.Empty;
        lock (_gate)
        {
            if (!ColdFileTiering) return ReadFullRound(at, startedMilliseconds: null);
            var startedMilliseconds = MonotonicMilliseconds();
            var round = _tiering.Begin(startedMilliseconds);
            return round.Full ? ReadFullRound(at, startedMilliseconds) : ReadHotRound(at);
        }
    }

    private AntigravityLedgerSnapshot ReadFullRound(DateTimeOffset at, long? startedMilliseconds)
    {
        var faulted = false;
        var unlisted = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var foundRoot = false;
        foreach (var root in ResolveRoots(unlisted, ref faulted))
        {
            if (!Directory.Exists(root)) continue;
            foundRoot = true;
            if (!ScanRoot(root, seen, unlisted)) faulted = true;
        }

        // A deleted transcript stops counting. One under a directory that could not be listed keeps
        // its last parse, and the snapshot is not claimed complete.
        foreach (var path in _files.Keys.ToArray())
        {
            if (seen.Contains(path) || unlisted.Exists(directory => IsUnder(path, directory))) continue;
            _files.Remove(path);
            _orderedStale = true;
        }

        var complete = foundRoot && !faulted && !_files.Values.Any(file => file.Lossy);
        if (startedMilliseconds is { } started)
        {
            _lastComplete = complete;
            _tiering.CompleteFull(started, DateTimeOffset.UtcNow.UtcDateTime,
                _files.Select(pair => new SourceFileSeen(pair.Key,
                    new DateTime(pair.Value.LastWriteTicksUtc, DateTimeKind.Utc), Unfinished: false)),
                completedMilliseconds: MonotonicMilliseconds());
            // Only something a retry can mend asks for another full round. A transcript with a line
            // that can never be counted stays incomplete without costing a listing every round.
            if (faulted || !foundRoot) _tiering.RequireFull();
        }
        return Publish(at, complete);
    }

    // Between full rounds only the hot set is stat-ed: a changed transcript is parsed again, while a
    // missing or unreadable one stays cached until a full round decides it is gone or retries it.
    // A hot round can only take the claim of completeness away, never restore it.
    private AntigravityLedgerSnapshot ReadHotRound(DateTimeOffset at)
    {
        var intact = true;
        foreach (var path in _tiering.HotFiles.Keys)
        {
            long length;
            long ticks;
            try
            {
                var info = new FileInfo(path);
                length = info.Length;
                ticks = info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                _tiering.RequireFull();
                continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _tiering.RequireFull();
                intact = false;
                continue;
            }

            if (!_files.TryGetValue(path, out var cached))
            {
                _tiering.RequireFull();
                continue;
            }
            if (cached.Length == length && cached.LastWriteTicksUtc == ticks) continue;
            switch (Parse(path, cached.ConversationId, out var steps, out var lossy))
            {
                case ReadOutcome.Parsed:
                    _files[path] = new CachedFile(length, ticks, cached.ConversationId, steps,
                        TokenSum(steps), lossy);
                    _orderedStale = true;
                    _tiering.MarkRead(path);
                    break;
                case ReadOutcome.Missing:
                    _tiering.RequireFull();
                    break;
                default:
                    _tiering.RequireFull();
                    intact = false;
                    break;
            }
        }
        return Publish(at, _lastComplete && intact && !_files.Values.Any(file => file.Lossy));
    }

    // Explicit roots are used exactly as given. Otherwise every Antigravity provider instance under the
    // T3 homes (T3CODE_HOME alone when set, else the default and per-install homes), plus Antigravity's
    // own brain directory.
    private List<string> ResolveRoots(List<string> unlisted, ref bool faulted)
    {
        var candidates = new List<string>();
        if (_explicitRoots is not null)
        {
            candidates.AddRange(_explicitRoots);
        }
        else
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var configured = Environment.GetEnvironmentVariable("T3CODE_HOME");
            var homes = new List<string>();
            if (!string.IsNullOrWhiteSpace(configured))
            {
                homes.Add(configured.Trim());
            }
            else
            {
                if (profile.Length > 0) homes.Add(Path.Combine(profile, ".t3"));
                if (local.Length > 0) homes.Add(Path.Combine(local, "T3-School", "t3"));
            }

            foreach (var home in homes)
            {
                var fullHome = Normalize(home);
                if (fullHome is null)
                {
                    faulted = true;
                    continue;
                }

                var providers = Path.Combine(fullHome, "userdata", "providers", "antigravity");
                if (!Directory.Exists(providers)) continue;
                try
                {
                    foreach (var instance in Directory.GetDirectories(providers))
                    {
                        var brain = Path.Combine(instance, "antigravity-acp", "brain");
                        if (Directory.Exists(brain)) candidates.Add(brain);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    unlisted.Add(providers);
                    faulted = true;
                }
            }

            if (profile.Length > 0)
            {
                var gemini = Path.Combine(profile, ".gemini", "antigravity", "brain");
                if (Directory.Exists(gemini)) candidates.Add(gemini);
            }
        }

        var roots = new List<string>();
        foreach (var candidate in candidates)
        {
            var root = Normalize(candidate);
            if (root is null) faulted = true;
            else if (!roots.Contains(root, StringComparer.OrdinalIgnoreCase)) roots.Add(root);
        }
        return roots;
    }

    // False when anything under the root could not be read. A transcript that cannot be read keeps its
    // last parse until it reads again.
    private bool ScanRoot(string root, HashSet<string> seen, List<string> unlisted)
    {
        string[] conversations;
        try
        {
            conversations = Directory.GetDirectories(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            unlisted.Add(root);
            return false;
        }

        var intact = true;
        foreach (var conversation in conversations)
        {
            var path = Path.Combine(conversation, ".system_generated", "logs", "transcript.jsonl");
            if (!seen.Add(path)) continue;
            long length;
            long ticks;
            try
            {
                var info = new FileInfo(path);
                length = info.Length;
                ticks = info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // No call logged yet, or the conversation is gone.
                seen.Remove(path);
                continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                intact = false;
                continue;
            }

            if (_files.TryGetValue(path, out var cached)
                && cached.Length == length && cached.LastWriteTicksUtc == ticks) continue;
            switch (Parse(path, Path.GetFileName(conversation), out var steps, out var lossy))
            {
                case ReadOutcome.Parsed:
                    _files[path] = new CachedFile(length, ticks, Path.GetFileName(conversation), steps,
                        TokenSum(steps), lossy);
                    _orderedStale = true;
                    // Stays hot through the next full round even if the writer never moves the write time.
                    if (ColdFileTiering) _tiering.MarkRead(path);
                    break;
                case ReadOutcome.Missing:
                    seen.Remove(path);
                    break;
                default:
                    intact = false;
                    break;
            }
        }
        return intact;
    }

    // Lossy: a call this read could not count. Only the last line can still be mid-write, so an
    // unparsable token line followed by another line is lost, as is a token line without a usable time.
    private ReadOutcome Parse(string path, string conversationId, out AntigravityStepUsage[] steps, out bool lossy)
    {
        steps = [];
        lossy = false;
        var found = new List<AntigravityStepUsage>();
        var lost = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, options: FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
                bufferSize: ReadBufferBytes);
            var unfinished = false;
            for (var line = reader.ReadLine(); line is not null; line = reader.ReadLine())
            {
                lost |= unfinished;
                unfinished = false;
                if (!line.Contains("\"input_tokens\"", StringComparison.Ordinal)
                    && !line.Contains("\"output_tokens\"", StringComparison.Ordinal)) continue;
                switch (ParseLine(line, conversationId, out var step))
                {
                    case LineKind.Step:
                        found.Add(step);
                        break;
                    case LineKind.Unparsable:
                        unfinished = true;
                        break;
                    case LineKind.Unplaceable:
                        lost = true;
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return ReadOutcome.Missing;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ReadOutcome.Failed;
        }

        steps = [.. found];
        lossy = lost;
        return ReadOutcome.Parsed;
    }

    private LineKind ParseLine(string line, string conversationId, out AntigravityStepUsage step)
    {
        step = default;
        if (line.Length > MaximumLineChars) return LineKind.Unparsable;
        var bytes = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(line.Length));
        var length = 0;
        try
        {
            length = Encoding.UTF8.GetBytes(line.AsSpan(), bytes);
            return ReadCounters(bytes.AsSpan(0, length), conversationId, out step);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Includes a last line Antigravity is still writing.
            return LineKind.Unparsable;
        }
        finally
        {
            // The line's message bytes do not outlive its parse.
            bytes.AsSpan(0, length).Clear();
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private LineKind ReadCounters(ReadOnlySpan<byte> json, string conversationId, out AntigravityStepUsage step)
    {
        step = default;
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = MaximumJsonDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return LineKind.Other;
        string? createdAt = null;
        string? model = null;
        long fresh = 0;
        long cached = 0;
        long output = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("created_at"u8)) createdAt = ReadText(ref reader);
            else if (reader.ValueTextEquals("model"u8)) model = ReadText(ref reader);
            else if (reader.ValueTextEquals("input_tokens"u8)) fresh = ReadCount(ref reader);
            else if (reader.ValueTextEquals("cache_read_tokens"u8)) cached = ReadCount(ref reader);
            else if (reader.ValueTextEquals("output_tokens"u8)) output = ReadCount(ref reader);
            else reader.Skip(); // content, thinking, tool_calls and the rest stay undecoded
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) return LineKind.Unparsable;

        var total = (decimal)fresh + cached + output;
        if (total <= 0m) return LineKind.Other;
        if (total > OverviewUsageProjector.MaxSafe || createdAt is null
            || !DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stepAt))
            return LineKind.Unplaceable;
        step = new AntigravityStepUsage(conversationId, stepAt, Shared(model), fresh, cached, output);
        return LineKind.Step;
    }

    private static string? ReadText(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType == JsonTokenType.String) return reader.GetString();
        reader.Skip();
        return null;
    }

    // A whole non-negative count. A counter the line leaves out adds nothing, and so does a negative or
    // non-integral value.
    private static long ReadCount(ref Utf8JsonReader reader)
    {
        reader.Read();
        long count;
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                if (!reader.TryGetInt64(out count)) count = 0L;
                break;
            case JsonTokenType.String:
                if (!long.TryParse(reader.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out count))
                    count = 0L;
                break;
            default:
                reader.Skip();
                count = 0L;
                break;
        }
        return count > 0L ? count : 0L;
    }

    // Every call repeats its model name; keep one string per name.
    private string? Shared(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        if (_models.TryGetValue(model, out var shared)) return shared;
        _models.Add(model, model);
        return model;
    }

    // Unchanged files and coverage republish the same snapshot instance.
    private AntigravityLedgerSnapshot Publish(DateTimeOffset at, bool complete)
    {
        if (_orderedStale)
        {
            _ordered = _files.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .SelectMany(pair => pair.Value.Steps)
                .OrderBy(step => step.At)
                .ThenBy(step => step.ConversationId, StringComparer.Ordinal)
                .ToArray();
            _orderedStale = false;
            _published = null;
        }

        var count = CountBefore(_ordered, at);
        if (_published is { } prior && prior.Steps.Length == count && prior.Ledger.Complete == complete)
            return prior;
        return _published = Snapshot(_ordered[..count], complete, Fingerprint(count, complete));
    }

    internal static AntigravityLedgerSnapshot Snapshot(AntigravityStepUsage[] steps, bool complete, long fingerprint)
    {
        var rows = new OverviewNativeRow[steps.Length];
        for (var i = 0; i < steps.Length; i++)
            rows[i] = new OverviewNativeRow(steps[i].At, steps[i].Model, steps[i].TotalTokens, steps[i].ConversationId);
        return new AntigravityLedgerSnapshot(new OverviewLedger(rows, [], complete), steps, fingerprint);
    }

    // Steps are ordered by time, so those before the cutoff are a prefix.
    private static int CountBefore(AntigravityStepUsage[] steps, DateTimeOffset at)
    {
        var low = 0;
        var high = steps.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (steps[middle].At < at) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    // Uses no randomized string hashing, so it is stable across processes. Every cached file contributes
    // its path, length, last write time, step count and tokens, so any appended line and any conversation
    // that appears or goes away moves the value; the included step count and coverage complete it.
    private long Fingerprint(int included, bool complete)
    {
        unchecked
        {
            long sum = 0;
            long xor = 0;
            long steps = 0;
            long tokens = 0;
            foreach (var (path, file) in _files)
            {
                var entry = Mix(Mix(Mix(Mix(Mix(PathHash(path), file.Length), file.LastWriteTicksUtc),
                    file.Steps.Length), file.Tokens), file.Lossy ? 1 : 0);
                sum += entry;
                xor ^= entry;
                steps += file.Steps.Length;
                tokens += file.Tokens;
            }
            var value = Mix(Mix(Mix(Mix(Mix(Mix(Mix(FingerprintSeed, _files.Count), steps), tokens), sum), xor),
                included), complete ? 1 : 2);
            return value == 0 ? 1 : value;
        }
    }

    private static long Mix(long hash, long value)
    {
        unchecked
        {
            var x = ((ulong)hash * 0x9E37_79B9_7F4A_7C15UL) ^ (ulong)value;
            x = (x ^ (x >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D0_49BB_1331_11EBUL;
            return (long)(x ^ (x >> 31));
        }
    }

    // FNV-1a over the case-folded path, matching the case-insensitive file keys.
    private static long PathHash(string path)
    {
        unchecked
        {
            var hash = 0xCBF2_9CE4_8422_2325UL;
            foreach (var c in path)
            {
                hash ^= char.ToUpperInvariant(c);
                hash *= 0x0000_0100_0000_01B3UL;
            }
            return (long)hash;
        }
    }

    private static long TokenSum(AntigravityStepUsage[] steps)
    {
        long sum = 0;
        foreach (var step in steps) sum = unchecked(sum + step.TotalTokens);
        return sum;
    }

    private static string? Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsUnder(string path, string directory) =>
        path.Length > directory.Length
        && path.StartsWith(directory, StringComparison.OrdinalIgnoreCase)
        && (Path.EndsInDirectorySeparator(directory)
            || path[directory.Length] == Path.DirectorySeparatorChar
            || path[directory.Length] == Path.AltDirectorySeparatorChar);
}

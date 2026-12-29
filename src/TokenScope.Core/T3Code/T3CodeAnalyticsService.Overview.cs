using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Configuration;
using TokenScope.Core.Hosting;
using TokenScope.Core.Storage;

namespace TokenScope.Core.T3Code;

public sealed partial class T3CodeAnalyticsService
{
    private OpenCodeUsageReader? _openCodeReader;
    private readonly object _overviewGate = new();
    private OverviewT3? _overviewTurns;
    // The grouping below is a pure function of these reads. Touched only by the host's serial monitor.
    private SourceRead[] _groupedReads = [];
    private TurnGroups _turnGroups = new();
    private HashSet<string> _groupedOpenCode = [];
    private (string Root, string Provider, string Instance, bool? Enabled)[] _overviewBindings = [];
    private AntigravityTranscriptLedger? _agLedger;
    private AntigravityLedgerSnapshot _agSnapshot = AntigravityLedgerSnapshot.Empty;

    internal OverviewT3 OverviewTurns
    {
        get { lock (_overviewGate) return _overviewTurns ?? OverviewT3.Missing; }
    }

    // Published under the same gate as the T3 turns: a new native step advances the same T3 revision.
    internal AntigravityLedgerSnapshot AntigravityLedger
    {
        get { lock (_overviewGate) return _agSnapshot; }
    }

    // Only the host's monitor advances T3. GETs read the published immutable projection.
    internal async Task RefreshOverviewTurnsAsync(ISnapshotRevisionTracker revisions, CancellationToken token)
    {
        var reads = new List<SourceRead>();
        foreach (var location in ResolveLocations())
            reads.Add(await ReadSourceAsync(location, token, includeRequested: false));

        // T3 writes several times a second while it works, mostly without moving a counter of any turn.
        if (_groupedReads.Length != reads.Count || reads.Count == 0
            || _groupedReads.Zip(reads).Any(pair => !ReferenceEquals(pair.First, pair.Second)))
        {
            try { _turnGroups.Update(reads.SelectMany(r => r.Turns)); }
            catch
            {
                // Never go on from half an update: the next refresh groups everything again.
                (_turnGroups, _groupedReads) = (new(), []);
                throw;
            }
            _groupedOpenCode = _turnGroups.Shown.Where(t => t.OpenCode && t.Session is not null).Select(t => t.Session!).ToHashSet();
            _groupedReads = [.. reads];
        }
        var turns = _turnGroups.Shown;
        var bindings = reads.SelectMany(r => r.Instances.Select(i =>
                (r.Location.Root, i.Provider, i.InstanceId, i.Enabled)))
            .OrderBy(x => x.Root, StringComparer.Ordinal).ThenBy(x => x.InstanceId, StringComparer.Ordinal).ToArray();
        var openCode = DeepSeekSource.Empty;
        if (_fixture is not null && _sourceRoots is null)
        {
            var fixturePath = TryResolveFixtureOpenCodePath(_fixture);
            if (fixturePath is not null)
            {
                _openCodeReader ??= new(fixturePath, immutableWhenNoWal: true);
                openCode = _openCodeReader.Read(_groupedOpenCode, token);
            }
            else
            {
                _openCodeReader = null;
                if (turns.Any(t => t.OpenCode)) openCode = DeepSeekSource.Unavailable;
            }
        }
        else if (_fixture is null && _sourceRoots is null)
        {
            _openCodeReader ??= new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share", "opencode", "opencode.db"));
            openCode = _openCodeReader.Read(_groupedOpenCode, token);
        }
        else if (turns.Any(t => t.OpenCode)) openCode = DeepSeekSource.Unavailable;
        var next = new OverviewT3(turns, reads.Count > 0 && reads.All(r => r.Readable && r.Error is null))
            { OpenCode = openCode };
        // A new or changed Google turn names its conversation's transcript, whichever one it is: the
        // transcripts are listed in full before these turns are published, so a turn is never excluded
        // as overlapping steps that have not been read yet.
        bool googleChanged;
        lock (_overviewGate)
            googleChanged = _overviewTurns is not { } before
                || !ReferenceEquals(before.Turns, turns) && !before.Turns.Where(t => t.Provider == "google")
                    .SequenceEqual(turns.Where(t => t.Provider == "google"));
        if (googleChanged) EnsureAgLedger().RequireFullRound();
        // transcript.jsonl gains a row per LLM step, so a still-running Antigravity turn moves the revision too.
        var nextAg = ReadAntigravityLedger(_clock().ToUniversalTime().AddDays(1));
        lock (_overviewGate)
        {
            // T3 is there and only could not be read just now. What stands in for it is still the better answer.
            if (_standsIn && reads.Any(r => r.State == "unreadable")) return;
            bool switched = _overviewTurns is not null && !_standsIn && !_overviewBindings.SequenceEqual(bindings);
            bool agChanged = _agSnapshot.Fingerprint != nextAg.Fingerprint
                || _agSnapshot.Ledger.Complete != nextAg.Ledger.Complete;
            if (!_standsIn && !switched && !agChanged && _overviewTurns is { } prior && prior.Complete == next.Complete &&
                ReferenceEquals(prior.OpenCode, next.OpenCode)
                && (ReferenceEquals(prior.Turns, next.Turns) || prior.Turns.SequenceEqual(next.Turns))) return;
            revisions.Advance(SnapshotSource.T3, switched);
            _overviewTurns = next;
            _overviewBindings = bindings;
            _agSnapshot = nextAg;
            _standsIn = false;
        }
    }

    // A fixture or an explicit source root never reaches this host's own Antigravity brain directories.
    private static string? TryResolveFixtureOpenCodePath(FixtureSources fixture)
    {
        var path = Path.Combine(fixture.Root, ".local", "share", "opencode", "opencode.db");
        try
        {
            var resolved = fixture.RequireProjectionPath(path);
            return File.Exists(resolved) ? resolved : null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private AntigravityTranscriptLedger EnsureAgLedger()
    {
        if (_agLedger is null)
        {
            var disabled = _fixture is not null || _sourceRoots is not null;
            _agLedger = new AntigravityTranscriptLedger(disabled: disabled) { ColdFileTiering = !disabled };
        }
        return _agLedger;
    }

    // A failed transcript read never stalls the T3 turns: the steps last published stay, but their
    // native coverage is no longer claimed complete, so the Google panel reports it as unknown.
    private AntigravityLedgerSnapshot ReadAntigravityLedger(DateTimeOffset through)
    {
        try
        {
            return EnsureAgLedger().ReadSnapshot(through);
        }
        catch
        {
            lock (_overviewGate)
                return _agSnapshot with { Ledger = _agSnapshot.Ledger with { Complete = false } };
        }
    }

    private static string? OverviewKey(Turn turn, string? value) => string.IsNullOrWhiteSpace(value)
        ? null : turn.Provider == "codex" ? Normalize(value) : value.Trim();

    private static string OverviewIdentity(Turn turn)
    {
        if (OverviewKey(turn, turn.NativeSessionId) is { } session && OverviewKey(turn, turn.NativeTurnId) is { } id)
            return $"native\u001f{turn.Provider}\u001f{session}\u001f{id}";
        var prefix = $"t3\u001f{turn.Provider}\u001f";
        return turn.Identity.StartsWith(prefix, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(turn.Identity[prefix.Length..]) ? turn.Identity : "";
    }

    private static OverviewTurn Project(Turn turn, string identity, bool conflict)
    {
        var u = turn.Usage;
        decimal? cached = u.Cached is >= 0 ? (decimal)u.Cached.Value : null;
        decimal? fresh = u.Input is >= 0
            ? Math.Max(0m, (decimal)u.Input.Value - (u.Cached is >= 0 ? (decimal)u.Cached.Value : 0m))
            : null;
        decimal? output = u.Output is >= 0 ? (decimal)u.Output.Value : null;
        return new OverviewTurn(SupplierOf(turn), turn.InstanceId, OverviewKey(turn, turn.NativeSessionId),
            OverviewKey(turn, turn.NativeTurnId), identity, turn.At,
            turn.ObservedModels.Count == 1 ? turn.ObservedModels[0] : null,
            u.Input is null && u.Output is null ? null : (decimal)(u.Input ?? 0) + (u.Output ?? 0),
            u.Status == "complete" && !turn.NativeUsageRecovered, conflict,
            fresh, cached, output, turn.StartedAt) { OpenCode = turn.Provider == "opencode" };
    }

    internal async Task<OverviewLedger> ReadOverviewClaudeAsync(DateTimeOffset at, CancellationToken token)
    {
        if (_claudeLedger is null) return OverviewLedger.Missing;
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _claudeLedger.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await db.OpenAsync(token);
        await SqliteSession.ConfigureAsync(db, token);
        await using var tx = db.BeginTransaction(deferred: true);
        var ledger = await ReadClaudeFactsAsync(db, tx, ClaudeCutoff(at), token);
        await tx.CommitAsync(token);
        return WithCurrentCoverage(ledger with { Side = await _claudeLedger.Side.ReadAsync(token) });
    }

    // Serialized and closed by the host's Claude ledger gate. Its handle
    // belongs to the local Claude ledger, never the external T3 database.
    private ClaudeOverviewBook? _claudeBook;

    internal void CloseClaudePass()
    {
        _claudeBook?.Dispose();
        _claudeBook = null;
        _claudeLedger?.Side.Close();
    }

    private static string ClaudeCutoff(DateTimeOffset at) =>
        ClaudeCodeStore.Format(at.AddTicks(TimeSpan.TicksPerMillisecond - 1));

    internal async Task<OverviewLedger> ReadClaudePassAsync(DateTimeOffset at,
        Monitoring.RuntimeOperationMetrics metrics, CancellationToken token, OverviewT3? turns = null)
    {
        if (_claudeLedger is null) return OverviewLedger.Missing;
        var path = _claudeLedger.DatabasePath;
        if (path != _claudeBook?.Path) CloseClaudePass();
        _claudeBook ??= new(path);
        // A native message always contributes to usage. The lines it was read from only matter where T3 names one.
        var ledger = await _claudeBook.ReadAsync(ClaudeCodeStore.ParseTime(ClaudeCutoff(at)), turns?.Turns, metrics, token);
        // After the messages, see ClaudeSideLedger. It stays open for as long as the book does.
        _claudeLedger.Side.Keep = true;
        return WithCurrentCoverage(ledger with { Side = await _claudeLedger.Side.ReadAsync(token) });
    }

    // The whole ledger, read from the start. This is what the book above has to agree with, and what is
    // shown when the ledger cannot say what has changed.
    internal static async Task<OverviewLedger> ReadClaudeFactsAsync(SqliteConnection db,
        SqliteTransaction tx, string to, CancellationToken token, HashSet<string>? sessions = null)
    {
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        // A message may have several record UUIDs. Read it once; aliases
        // reference the cumulative main-agent position, not extra messages.
        command.CommandText = """
            SELECT message_key, session_id, observed_at, model, is_sidechain, input_tokens, cache_read_tokens,
                   cache_write_5m_tokens, cache_write_1h_tokens, output_tokens
            FROM cc_messages WHERE observed_at < $to ORDER BY observed_at, message_key;
            """;
        command.Parameters.AddWithValue("$to", to);
        var rows = new List<OverviewNativeRow>();
        var deepSeek = new List<DeepSeekReading>();
        var position = new Dictionary<string, decimal>();
        var main = new Dictionary<string, (string Session, DateTimeOffset At, decimal Cumulative)>(StringComparer.Ordinal);
        // Restrict identity sharing to this read. A process-wide string pool
        // would keep identifiers alive long after the account was removed.
        var text = new SqliteReadText();
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                var session = text.Read(reader, 1);
                var time = SqliteReadText.Timestamp(reader, 2);
                var model = text.Read(reader, 3);
                var side = reader.GetBoolean(4);
                decimal amount = (decimal)reader.GetInt64(5) + reader.GetInt64(6) + reader.GetInt64(7)
                    + reader.GetInt64(8) + reader.GetInt64(9);
                if (DeepSeekUsage.IsModel(model))
                {
                    var cached = reader.GetInt64(6);
                    var output = reader.GetInt64(9);
                    deepSeek.Add(new(time, session, DeepSeekUsage.Label(model), amount - cached - output, cached, output));
                    continue;
                }
                rows.Add(new(time, string.IsNullOrWhiteSpace(model) || model == "unknown" ? null : model,
                    amount, session, side));
                if (side || (sessions is not null && !sessions.Contains(session))) continue;
                var nextCumulative = position.GetValueOrDefault(session) + amount;
                position[session] = nextCumulative;
                main[reader.GetString(0)] = (session, time, nextCumulative);
            }
        }
        var anchors = new Dictionary<(string, string), OverviewAnchor>();
        if (main.Count == 0) return new OverviewLedger([.. rows], anchors) { DeepSeek = deepSeek.ToArray() };
        // For sparse overlap, seek by the existing message index. In the
        // dense case one sequential scan avoids building a huge key list.
        if (sessions is not null && main.Count < rows.Count / 4)
        {
            command.CommandText = """
                SELECT r.uuid, r.message_key
                FROM json_each($wanted) AS wanted
                CROSS JOIN cc_record_uuids AS r ON r.message_key = wanted.value
                ORDER BY r.rowid;
                """;
            command.Parameters.AddWithValue("$wanted", System.Text.Json.JsonSerializer.Serialize(main.Keys));
        }
        else command.CommandText = "SELECT uuid, message_key FROM cc_record_uuids ORDER BY rowid;";
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                if (!main.TryGetValue(reader.GetString(1), out var entry)) continue;
                var uuid = reader.GetString(0).Trim();
                // A line that was stored twice belongs to the response it was stored with first.
                if (uuid.Length != 0) anchors.TryAdd((entry.Session, uuid), new(entry.At, entry.Cumulative));
            }
        }
        return new OverviewLedger([.. rows], anchors) { DeepSeek = deepSeek.ToArray() };
    }

    private OverviewLedger WithCurrentCoverage(OverviewLedger ledger)
    {
        return ledger with { Complete = _claudeStatus?.Invoke().LogsRead == true };
    }
}

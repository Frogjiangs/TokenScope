namespace TokenScope.Core.ClaudeCode;

internal enum ClaudeIdentityKind { Account, Organization, Session, Event }

/// <summary>
/// The index is process-local. A short key alone cannot establish identity.
/// A later collision invalidates BOTH sides, including previously seen rows.
/// </summary>
internal sealed class ClaudeQuotaIdentities
{
    private readonly Dictionary<(ClaudeIdentityKind, string), string?> _full = [];

    public string? Account(string? raw) => Uuid(ClaudeIdentityKind.Account, raw);
    public string? Organization(string? raw) => Uuid(ClaudeIdentityKind.Organization, raw);
    public string? Session(string? raw) => Track(ClaudeIdentityKind.Session, raw);
    public string? Event(string? raw) => Track(ClaudeIdentityKind.Event, raw);

    private string? Uuid(ClaudeIdentityKind kind, string? raw) =>
        Guid.TryParse(raw, out var id) && id != Guid.Empty ? Track(kind, id.ToString("D")) : null;

    private string? Track(ClaudeIdentityKind kind, string? raw) =>
        string.IsNullOrWhiteSpace(raw) || (Guid.TryParse(raw, out var id) && id == Guid.Empty)
            ? null : Register(kind, ClaudeQuotaSignalKeys.Digest(raw.Trim().ToLowerInvariant()));

    internal string? Register(ClaudeIdentityKind kind, string? full)
    {
        if (full is not { Length: 64 } || !full.All(char.IsAsciiHexDigit)) return null;
        full = full.ToLowerInvariant();
        var key = full[..ClaudeQuotaSignalKeys.HashLength];
        if (!_full.TryAdd((kind, key), full) && _full[(kind, key)] != full)
            _full[(kind, key)] = null;
        return key;
    }

    // WS-C stores 16 hex digits in its root map, 64 in Desktop evidence.
    // A 16-digit prefix can disprove a match but cannot establish one alone.
    public string? Reference(ClaudeIdentityKind kind, string? prefix)
    {
        if (prefix is { Length: 64 }) return Register(kind, prefix);
        if (ClaudeQuotaSignalKeys.NormalizeAccountHash(prefix) is not { } key) return null;
        if (_full.TryGetValue((kind, key), out var full) && full is not null
            && !full.StartsWith(prefix!, StringComparison.OrdinalIgnoreCase))
            _full[(kind, key)] = null;
        return key;
    }

    public string? Issue(ClaudeIdentityKind kind, string? key)
    {
        if (key is null || !_full.TryGetValue((kind, key), out var full)) return "missing_identity";
        return full is null ? "key_collision" : null;
    }

    // Snapshot the already verified identity with the observation decisions.
    // The digest stays private; no short-key comparison and no new API identifier.
    internal Predicate<string>? BindAccount(string key) =>
        _full.TryGetValue((ClaudeIdentityKind.Account, key), out var digest) && digest is not null
            ? scope => string.Equals(scope, digest, StringComparison.Ordinal) : null;

    internal ClaudeIdentityDirectory Freeze() => new(_full
        .Where(item => item.Key.Item1 is ClaudeIdentityKind.Account or ClaudeIdentityKind.Organization)
        .ToDictionary(item => item.Key, item => item.Value));
}

// Only the identity adapter retains the complete digests, in process memory.
// Consumers get a ten-digit handle only after a unique candidate is verified.
internal sealed class ClaudeIdentityDirectory(
    IReadOnlyDictionary<(ClaudeIdentityKind, string), string?> digests)
{
    public string? Resolve(ClaudeIdentityKind kind, string? reference)
    {
        var key = ClaudeQuotaSignalKeys.NormalizeAccountHash(reference);
        return key is not null && digests.TryGetValue((kind, key), out var digest)
            && digest is not null && digest.StartsWith(reference!, StringComparison.OrdinalIgnoreCase)
                ? key : null;
    }

    internal bool HasAccountKey(string key) => digests.ContainsKey((ClaudeIdentityKind.Account, key));

    internal bool SameAs(ClaudeIdentityDirectory other) =>
        digests.Count == other.Entries.Count && digests.All(x => other.Entries.TryGetValue(x.Key, out var v) && v == x.Value);

    private IReadOnlyDictionary<(ClaudeIdentityKind, string), string?> Entries => digests;

    public string? NativeAccount(string? scope) =>
        scope is { Length: 64 } ? Resolve(ClaudeIdentityKind.Account, scope) : null;

    public string? AccountHandle(string key) =>
        digests.GetValueOrDefault((ClaudeIdentityKind.Account, key));
}

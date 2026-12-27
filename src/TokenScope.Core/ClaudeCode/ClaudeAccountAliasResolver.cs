namespace TokenScope.Core.ClaudeCode;

internal sealed record ClaudeAccountSelection(
    string? Account64, string? Account16, string? Account10, string? Slot, string? Gap)
{
    internal static ClaudeAccountSelection Missing(string reason = "missing_account") => new(null, null, null, null, reason);
}

internal sealed class ClaudeAccountException(string gap) : ArgumentException(gap)
{
    internal string Gap => Message;
}

// A short account reference is a lookup, never an identity. Only the current
// verified login can supply a default slot; observations do not vote.
internal sealed class ClaudeAccountAliasResolver
{
    private readonly ClaudeIdentityDirectory? _directory;
    private readonly Dictionary<string, HashSet<string>> _slots = new()
    {
        ["school"] = [], ["personal"] = []
    };
    private readonly Dictionary<string, string> _gaps = [];

    internal ClaudeAccountAliasResolver(ClaudeQuotaSignalStore.NativeBindings? bindings,
        IReadOnlyDictionary<string, string> labels)
    {
        _directory = bindings?.Identities;
        if (bindings is null) return;
        foreach (var (reference, label) in labels)
        {
            if (Slot(label) is not { } slot) continue;
            var selected = Lookup(reference.Trim().ToLowerInvariant());
            if (selected.Account64 is { } full) _slots[slot].Add(full);
            else _gaps[slot] = selected.Gap!;
        }

        foreach (var key in bindings.Logins.Select(x => x.AccountKey).Distinct())
        {
            if (bindings.Identities.AccountHandle(key) is not { } full
                || bindings.ForScope(full) is not { Status: "verified", Tier: { Length: > 0 } } identity)
                continue;
            var slot = identity.Plan switch
            {
                "claude_enterprise" => "school",
                "claude_max" or "claude_pro" => "personal",
                _ => null
            };
            if (slot is not null) _slots[slot].Add(full);
        }
        foreach (var (slot, accounts) in _slots)
            if (accounts.Count > 1 || accounts.Overlaps(_slots[slot == "school" ? "personal" : "school"]))
                _gaps[slot] = "ambiguous_account";
    }

    private static string? Slot(string text) => text.Trim().ToLowerInvariant() switch
    {
        "school" or "学校" => "school",
        "personal" or "个人" => "personal",
        _ => null
    };

    private ClaudeAccountSelection Lookup(string reference)
    {
        if (_directory is null || ClaudeQuotaSignalKeys.NormalizeAccountHash(reference) is not { } key)
            return ClaudeAccountSelection.Missing();
        if (_directory.Resolve(ClaudeIdentityKind.Account, reference) != key
            || _directory.AccountHandle(key) is not { } full)
            return ClaudeAccountSelection.Missing(_directory.HasAccountKey(key) ? "key_collision" : "missing_account");
        return new(full, full[..16], key, null, null);
    }

    internal ClaudeAccountSelection Resolve(string selector)
    {
        var text = selector.Trim().ToLowerInvariant();
        if (Slot(text) is { } slot)
        {
            if (_gaps.TryGetValue(slot, out var gap)) return ClaudeAccountSelection.Missing(gap);
            if (_slots[slot].Count != 1) return ClaudeAccountSelection.Missing();
            text = _slots[slot].Single();
        }
        var result = Lookup(text);
        if (result.Gap is not null) return result;
        foreach (var (name, accounts) in _slots)
        {
            if (!accounts.Contains(result.Account64!)) continue;
            // Ambiguous aliases are unusable, but a uniquely verified explicit
            // hash still identifies its own ledger (without a slot).
            if (_gaps.ContainsKey(name)) return result;
            return result with { Slot = name };
        }
        return result;
    }
}

// Carries the same frozen directory through the historical status/list API.
// Neither type adds JSON keys or exposes private account handles.
internal sealed class ClaudeAccountLabels(Dictionary<string, string> labels, ClaudeQuotaSignalStore.NativeBindings? bindings)
    : Dictionary<string, string>(labels)
{
    internal ClaudeAccountAliasResolver Resolver { get; } = new(bindings, labels);
}

internal sealed class ClaudeAccountViews(IEnumerable<ClaudeQuotaAccountView> rows, ClaudeAccountAliasResolver resolver)
    : List<ClaudeQuotaAccountView>(rows)
{
    internal ClaudeAccountAliasResolver Resolver => resolver;
}

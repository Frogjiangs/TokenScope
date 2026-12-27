using System.Security.Cryptography;
using System.Text;

namespace TokenScope.Core.Analytics;

/// <summary>Logins seen in this run, including those without a quota card. Protected by the quota book's lock.</summary>
internal sealed class QuotaHistoryMembers
{
    private sealed record Member(QuotaOwner Login, long ReadIn, string HistoryRef);

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private Dictionary<string, Member>? _claude, _google;
    private object? _snapshot;
    internal bool Pending { get; private set; }

    // An earlier packet can still carry the previous keys of logins we know now. Only the
    // keys come from that packet: it cannot introduce a member or change a reference.
    internal object Snapshot(QuotaReading? forPacket)
    {
        Dictionary<string, string>? keys = null;
        foreach (var login in forPacket?.Owners ?? [])
        {
            if (login.ScopeKey is not { Length: > 0 } key || string.IsNullOrEmpty(login.Owner) || login.Owner == key) continue;
            var member = login.Provider switch
            {
                "anthropic" when login.Slot is not null => _claude?.GetValueOrDefault(login.Slot),
                "google" => _google?.GetValueOrDefault(login.Owner),
                _ => null
            };
            if (member is not null && member.Login.Owner == login.Owner && member.Login.Slot == login.Slot && member.Login.ScopeKey != key)
                (keys ??= [])[member.HistoryRef] = key;
        }
        return keys is null ? _snapshot ??= Build(null) : Build(keys);
    }

    private object Build(Dictionary<string, string>? keys) => new { anthropic = Rows(_claude, keys), google = Rows(_google, keys) };

    // Null until the first login. Only an explicit withdrawal can leave an empty group.
    private static object? Rows(Dictionary<string, Member>? group, Dictionary<string, string>? keys) => group?.Values
        .Select(m => new { scopeKey = keys?.GetValueOrDefault(m.HistoryRef) ?? m.Login.ScopeKey,
            historyRef = m.HistoryRef, slot = m.Login.Provider == "google" ? null : m.Login.Slot }).ToArray();

    internal void Take(QuotaOwner[] owners, long readIn)
    {
        foreach (var login in owners)
        {
            // QuotaFigures falls back to the scope key when there is no owner to confirm.
            if (login.ScopeKey is not { Length: > 0 } || string.IsNullOrEmpty(login.Owner) || login.Owner == login.ScopeKey) continue;
            if (login.Provider == "anthropic" && login.Slot is "personal" or "school")
            {
                // A label can move the same scope between the two slots.
                var other = login.Slot == "school" ? "personal" : "school";
                if (_claude?.GetValueOrDefault(other)?.Login.ScopeKey == login.ScopeKey)
                {
                    _claude.Remove(other);
                    _snapshot = null;
                }
                Put(_claude ??= [], login.Slot, login, readIn);
            }
            else if (login.Provider == "google")
                Put(_google ??= [], login.Owner, login, readIn);
        }
    }

    // This calculation is independent of which endpoint finished first.
    internal string Reference(string provider, string owner) => Convert.ToHexString(
        HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{provider}:{owner}")).AsSpan(0, 16)).ToLowerInvariant();

    private void Put(Dictionary<string, Member> group, string name, QuotaOwner login, long readIn)
    {
        if (group.TryGetValue(name, out var last) && last.Login == login)
        {
            // Textually equal keys can name different projections. Keep the key object
            // that belongs to this read's epoch for the next ownership check.
            if (last.ReadIn != readIn) group[name] = last with { Login = login, ReadIn = readIn };
            return;
        }
        // Even after leaving and coming back, the same owner has the same name in this run alone.
        var id = last?.Login.Owner == login.Owner ? last.HistoryRef : Reference(login.Provider, login.Owner);
        group[name] = new(login, readIn, id);
        _snapshot = null;
    }

    internal void Follow(Hosting.SnapshotSource changed, Func<string, string, long, bool?> held)
    {
        // An unreadable configuration and a subsequent confirmed sign-out can both have zero bindings.
        // In that case there is no second scope change to tell us the read succeeded.
        if (Pending || (changed & Hosting.SnapshotSource.Claude) != 0)
        {
            Pending = false;
            Check(_claude);
        }
        if ((changed & Hosting.SnapshotSource.Ag) != 0) Check(_google);

        void Check(Dictionary<string, Member>? group)
        {
            if (group is null) return;
            foreach (var (name, member) in group)
            {
                var confirmed = held(member.Login.Provider, member.Login.ScopeKey!, member.ReadIn);
                if (confirmed is null) Pending = true;
                if (confirmed == false)
                {
                    group.Remove(name);
                    _snapshot = null;
                }
            }
        }
    }
}

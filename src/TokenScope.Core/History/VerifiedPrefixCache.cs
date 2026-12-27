namespace TokenScope.Core.History;

/// <summary>
/// Remembers, per lane and source, the last boundary whose whole prefix was proven. A later proof
/// then hashes only from that boundary on. The first proof after the entry is older than the
/// interval covers the whole prefix again, so an in-place rewrite of already proven bytes is noticed
/// at the first append after that interval; a source nobody appends to is not proven again. A new
/// process, another file identity or any mismatch starts from a whole-prefix proof.
/// </summary>
internal sealed class VerifiedPrefixCache(TimeSpan fullProofInterval, Func<TimeSpan>? clock = null)
{
    private const int MaximumEntries = 512;
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<TimeSpan> _clock =
        clock ?? (static () => TimeSpan.FromMilliseconds(Environment.TickCount64));
    private long _fullProofs;
    private long _incrementalProofs;

    private sealed record Entry(string Identity, long Offset, string Fingerprint, TimeSpan FullProofAt,
        byte[]? Witness);

    internal long FullProofs => Interlocked.Read(ref _fullProofs);
    internal long IncrementalProofs => Interlocked.Read(ref _incrementalProofs);

    /// <summary>False when nothing is remembered, the identity differs, or the whole-prefix proof is due.</summary>
    internal bool TryGet(string key, string identity, out VerifiedPrefix prior)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var entry)
                && string.Equals(entry.Identity, identity, StringComparison.Ordinal))
            {
                // A backward clock step makes the whole-prefix proof due.
                var age = _clock() - entry.FullProofAt;
                if (age >= TimeSpan.Zero && age < fullProofInterval)
                {
                    prior = new(entry.Offset, entry.Fingerprint, entry.FullProofAt, entry.Witness);
                    return true;
                }
            }

            prior = default;
            return false;
        }
    }

    internal bool TryGet(string key, string identity, out long offset, out string fingerprint)
    {
        var found = TryGet(key, identity, out VerifiedPrefix prior);
        offset = found ? prior.Offset : 0;
        fingerprint = found ? prior.Fingerprint : "";
        return found;
    }

    /// <param name="witness">Hash of the bytes just before the boundary, checked again before extending.</param>
    /// <param name="fullProofAt">The time of the whole-prefix proof this one extends; null when this is one.</param>
    internal void Record(string key, string identity, long offset, string fingerprint, byte[]? witness,
        TimeSpan? fullProofAt)
    {
        lock (_sync)
        {
            if (!_entries.ContainsKey(key) && _entries.Count >= MaximumEntries)
            {
                _entries.Remove(_entries.MinBy(static pair => pair.Value.FullProofAt).Key);
            }

            _entries[key] = new(identity, offset, fingerprint, fullProofAt ?? _clock(), witness);
        }

        if (fullProofAt is null) Interlocked.Increment(ref _fullProofs);
        else Interlocked.Increment(ref _incrementalProofs);
    }

    internal void Record(string key, string identity, long offset, string fingerprint, bool fullProof)
    {
        TimeSpan? provenAt = null;
        if (!fullProof)
        {
            lock (_sync)
            {
                provenAt = _entries.TryGetValue(key, out var prior)
                    && string.Equals(prior.Identity, identity, StringComparison.Ordinal)
                        ? prior.FullProofAt
                        : _clock();
            }
        }

        Record(key, identity, offset, fingerprint, witness: null, provenAt);
    }

    internal void Forget(string key)
    {
        lock (_sync) _entries.Remove(key);
    }
}

internal readonly record struct VerifiedPrefix(long Offset, string Fingerprint, TimeSpan FullProofAt, byte[]? Witness);

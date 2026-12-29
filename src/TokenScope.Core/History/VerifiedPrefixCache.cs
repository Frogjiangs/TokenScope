namespace TokenScope.Core.History;

/// <summary>
/// History lanes extend a whole-prefix proof until the interval expires, then recheck the prefix.
/// Live collectors use separate caches for boundary witnesses. Their FullProofAt dates the last
/// cache refresh, not a proof of every interior block. They verify block 0 even on cache hits.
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

    private sealed record Entry(
        string Identity,
        long Offset,
        string Fingerprint,
        TimeSpan FullProofAt,
        byte[]? Witness,
        long? ObservedLength,
        long? LastWriteTicks,
        long? ChangeTimeTicks);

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
                    prior = new(
                        entry.Offset,
                        entry.Fingerprint,
                        entry.FullProofAt,
                        entry.Witness,
                        entry.ObservedLength,
                        entry.LastWriteTicks,
                        entry.ChangeTimeTicks);
                    return true;
                }
            }

            prior = default;
            return false;
        }
    }

    /// <summary>
    /// False when nothing is remembered, the identity differs, the whole-prefix proof is due,
    /// the file shrank, or its mtime/change time moved without growing (same-length in-place edit).
    /// </summary>
    internal bool TryGet(
        string key,
        string identity,
        long observedLength,
        long lastWriteTicks,
        long? changeTimeTicks,
        out VerifiedPrefix prior)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var entry)
                && string.Equals(entry.Identity, identity, StringComparison.Ordinal))
            {
                var age = _clock() - entry.FullProofAt;
                if (age >= TimeSpan.Zero && age < fullProofInterval)
                {
                    if (entry.ObservedLength is { } prevLen)
                    {
                        if (observedLength < prevLen)
                        {
                            prior = default;
                            return false;
                        }

                        if (observedLength == prevLen
                            && ((entry.LastWriteTicks is { } prevWrite && lastWriteTicks != prevWrite)
                                || (entry.ChangeTimeTicks is { } prevChange
                                    && changeTimeTicks is { } curChange
                                    && curChange != prevChange)))
                        {
                            prior = default;
                            return false;
                        }
                    }

                    prior = new(
                        entry.Offset,
                        entry.Fingerprint,
                        entry.FullProofAt,
                        entry.Witness,
                        entry.ObservedLength,
                        entry.LastWriteTicks,
                        entry.ChangeTimeTicks);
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
        TimeSpan? fullProofAt) =>
        Record(key, identity, offset, fingerprint, witness, fullProofAt,
            observedLength: null, lastWriteTicks: null, changeTimeTicks: null);

    internal void Record(
        string key,
        string identity,
        long offset,
        string fingerprint,
        byte[]? witness,
        TimeSpan? fullProofAt,
        long? observedLength,
        long? lastWriteTicks,
        long? changeTimeTicks)
    {
        lock (_sync)
        {
            if (!_entries.ContainsKey(key) && _entries.Count >= MaximumEntries)
            {
                _entries.Remove(_entries.MinBy(static pair => pair.Value.FullProofAt).Key);
            }

            _entries[key] = new(
                identity,
                offset,
                fingerprint,
                fullProofAt ?? _clock(),
                witness,
                observedLength,
                lastWriteTicks,
                changeTimeTicks);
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

internal readonly record struct VerifiedPrefix(
    long Offset,
    string Fingerprint,
    TimeSpan FullProofAt,
    byte[]? Witness,
    long? ObservedLength = null,
    long? LastWriteTicks = null,
    long? ChangeTimeTicks = null);

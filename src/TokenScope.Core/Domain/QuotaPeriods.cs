namespace TokenScope.Core.Domain;

/// <summary>
/// Whether two readings of one quota window lie in the same usage period.
/// Shared by every provider that reports a reset time.
/// </summary>
/// <remarks>
/// A period that nobody has used yet has no end of its own: the provider
/// answers with "now plus the whole window", so the end moves with every
/// reading and stands still at the first request. Those are not further
/// resets. Seen on 12-14 for Codex: five readings five minutes apart, each
/// with a reset five minutes later, never confirmed each other.
/// </remarks>
internal static class QuotaPeriods
{
    internal static bool Unstarted(DateTimeOffset at, DateTimeOffset reset, double? used, TimeSpan window, TimeSpan tolerance) =>
        used is <= 1d && (reset - at - window).Duration() <= tolerance;

    internal static bool Same(DateTimeOffset at, DateTimeOffset reset, double? used,
        DateTimeOffset laterAt, DateTimeOffset laterReset, TimeSpan window, TimeSpan tolerance) =>
        (laterReset - reset).Duration() <= tolerance
        || laterAt >= at && Unstarted(at, reset, used, window, tolerance)
            && laterReset >= reset - tolerance && laterReset <= laterAt + window + tolerance;
}

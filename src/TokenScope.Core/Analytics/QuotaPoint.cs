namespace TokenScope.Core.Analytics;

/// <summary>A used percentage and its resolution in percentage points. Only the displayed number can come from
/// another reading. Its precision expires by its own clock, even after a run of matching coarse reports.</summary>
internal readonly record struct QuotaPoint(DateTimeOffset At, DateTimeOffset? Reset, double? Used, double? Step, string? Rounding)
{
    // One account and pool, newest first. A missing or conflicting reading breaks the run.
    internal static double? DisplayUsed(QuotaPoint latest, IEnumerable<QuotaPoint> earlier)
    {
        if (latest is not { Used: > 0 and < 100, Step: > 0 } || latest.Reset is not { } reset || reset <= latest.At) return latest.Used;
        var used = latest.Used.Value;
        var step = latest.Step.Value;
        bool Agrees(double value) => latest.Rounding switch
        {
            "ceil" => value <= used && value > used - step,
            "floor" => value >= used && value < used + step,
            // With no declared direction, a half-step could mean either neighbour.
            _ => Math.Abs(value - used) < step / 2
        };

        QuotaPoint? fine = null;
        foreach (var p in earlier)
        {
            if ((fine ?? latest).At - p.At >= QuotaForecastV2Service.ReadingLifetime
                || p.Reset is not { } end || end <= latest.At || (end - reset).Duration() > TimeSpan.FromSeconds(1)
                || p is not { Used: > 0 and < 100, Step: > 0 }) break;
            if (fine is { } candidate)
            {
                // When the fine meter has just crossed into a new coarse interval, keeping its first
                // fraction can overstate the balance while spending continues. Trust the newer debit.
                if (p.Step <= candidate.Step) return Agrees(p.Used.Value) ? candidate.Used : used;
                continue;
            }
            if (p.Step >= step)
            {
                if (p.Step != step || p.Used != used) break;
                continue;
            }
            if (!Agrees(p.Used.Value)) break;
            if (p.Used >= used) return p.Used;
            fine = p;
        }
        return fine?.Used ?? used;
    }
}

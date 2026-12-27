namespace TokenScope.Core.Domain;

// The compact view deliberately carries no account identifier, local path,
// raw messages, credential, or provider-specific pool key.
public sealed record QuickLookRow(string Provider, string Slot, int Minutes, string Source, string State,
    double? RemainingPercent, double? PreviousPercent, DateTimeOffset? ObservedAt,
    DateTimeOffset? ResetAt, DateTimeOffset? ValidUntil)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WindowName { get; init; }
    internal QuickLookRow At(DateTimeOffset now)
    {
        if (ObservedAt > now) return this with { State = "missing", RemainingPercent = null,
            PreviousPercent = null, ResetAt = null, ObservedAt = null, ValidUntil = null };
        var idleClaude = Provider == "anthropic" && Source == "claude_native" && State == "current"
            && ResetAt is null && RemainingPercent == 100 && Minutes is 300 or 10080;
        if (RemainingPercent is null || ObservedAt is not null && ValidUntil > now && (ResetAt > now || idleClaude))
            return this;
        return this with { State = "expired", RemainingPercent = null, PreviousPercent = RemainingPercent };
    }
}

public sealed record QuickLookSnapshot(DateTimeOffset AsOf, DateTimeOffset DayEndsAt, QuickLookRow[] Rows,
    long? DeepSeekToday, string DeepSeekCoverage)
{
    /// <summary>What is left everywhere. The small windows and the tray read this; the rows above are for the page alone.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public QuotaFigure[] Quota { get; init; } = [];

    public QuickLookSnapshot At(DateTimeOffset now)
    {
        QuickLookRow[]? changes = null;
        for (var i = 0; i < Rows.Length; i++)
        {
            var row = Rows[i].At(now);
            if (!ReferenceEquals(row, Rows[i])) (changes ??= [.. Rows])[i] = row;
        }
        var newDay = now >= DayEndsAt || now < AsOf;
        if (changes is null && (!newDay || DeepSeekToday is null)) return this;
        return this with { Rows = changes ?? Rows, DeepSeekToday = newDay ? null : DeepSeekToday,
            DeepSeekCoverage = newDay ? "unavailable" : DeepSeekCoverage };
    }
}

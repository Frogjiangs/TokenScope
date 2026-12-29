using System.Text.Json.Serialization;

namespace TokenScope.Core.Domain;

/// <summary>
/// What is left of one quota pool of one account, with all that is needed to say at any later moment what the number is
/// worth. The server makes it once. Pages, small windows and the tray show it and judge nothing themselves; the page has
/// the same rule in quota-figures.js, and tests/quota-states.json holds both to it.
/// </summary>
/// <param name="Id">For example claude.personal.7d. It carries no name of an account.</param>
/// <param name="Left">The percentage read last. It stays when it is no longer the current one.</param>
/// <param name="StaleAt">From this moment on the reading is what it was last.</param>
/// <param name="Hold">Why it is not the current one, whatever the time: conflict, inactive, unconfirmed, waiting (a newer one names another reset), lost. Null if nothing is wrong.</param>
public sealed record QuotaFigure(string Id, string Provider, string Slot, int Minutes, string Source, double? Left,
    DateTimeOffset? ReadAt, DateTimeOffset? StaleAt, DateTimeOffset? ResetsAt, string? Hold = null)
{
    /// <summary>The clock that dated a reading may be this far ahead of ours. It has just been made then.</summary>
    internal static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(60);

    /// <summary>current, last, reset (a new round has begun, nothing read in it yet), conflict, idle (not begun), off (the source
    /// says that this limit does not count for the account) or none.</summary>
    public string State { get; private init; } = "none";
    /// <summary>When the state changes by itself if nothing new is read.</summary>
    public DateTimeOffset? Until { get; private init; }
    /// <summary>What has not been confirmed, if it is not the account: plan_unverified, unknown_state or invalid_window. Null
    /// with the hold "unconfirmed" means that nobody knows whose the reading is.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
    /// <summary>Later readings up to this time have been taken back: they were somebody else's. A page may still show one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? TakenBack { get; init; }
    /// <summary>Of Claude: the short handle that its ledger names the account by. A row of the ledger shows a figure of its own account alone.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Account { get; init; }

    // For the server alone: whose it is, by a name that lasts and by the one it had in the scope it was read in, and the
    // reading that decided it. In a conflict that is a later one than the number.
    internal string? Owner { get; init; }
    internal string? ScopeKey { get; init; }
    internal long ReadIn { get; init; }
    /// <summary>The verdict of its source that it was first in. Zero: the source takes nothing back.</summary>
    internal long Verdicts { get; init; }
    /// <summary>What Codex calls the window: primary or secondary.</summary>
    internal string? WindowName { get; init; }
    internal DateTimeOffset? SeenAt { get; init; }
    /// <summary>The newest reading of this window that said whose it is. Codex leaves that out of some.</summary>
    internal (DateTimeOffset At, double Left, DateTimeOffset? ResetsAt)? Named { get; init; }
    /// <summary>Known from the last run alone. Whether its account is still there has yet to be seen.</summary>
    internal bool LastRun { get; init; }
    /// <summary>What it was held for before the login file of its account could not be read. Null: the file can be read.</summary>
    internal (string? Hold, string? Reason)? Unread { get; init; }

    public QuotaFigure At(DateTimeOffset now)
    {
        var state = Hold == "conflict" ? "conflict"
            : Hold == "inactive" ? "off"
            : Left is null || ReadAt is null || ReadAt > now + ClockTolerance ? "none"
            : ResetsAt <= now ? "reset"
            : Hold is not null || StaleAt is null || StaleAt <= now ? "last"
            : ResetsAt is null && Left == 100 ? "idle"
            : "current";
        var until = state switch
        {
            "last" => ResetsAt,
            "current" or "idle" => ResetsAt < StaleAt ? ResetsAt : StaleAt,
            _ => null
        };
        return state == State && until == Until ? this : this with { State = state, Until = until };
    }
}

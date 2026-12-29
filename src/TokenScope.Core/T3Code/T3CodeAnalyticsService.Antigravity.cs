using System.Text.Json;

namespace TokenScope.Core.T3Code;

public sealed record T3AntigravityLimits(
    DateTimeOffset GeneratedAt, string State, IReadOnlyList<T3AntigravityIssue> Issues,
    IReadOnlyList<T3AntigravityInstance> Instances)
{
    public string Source => "t3-provider-cache";
}

public sealed record T3AntigravityIssue(string SourceName, string Reason);

public sealed record T3AntigravityInstance(
    string SourceName, string InstanceId, string State, string? Reason,
    DateTimeOffset? CheckedAt, bool Stale, IReadOnlyList<T3AntigravityWindow> Windows);

public sealed record T3AntigravityWindow(
    string Id, string? Group, string Label, string Kind, int? WindowDurationMins,
    double? UsedPercent, DateTimeOffset? ResetsAt, string State);

public sealed partial class T3CodeAnalyticsService
{
    // Small forward clock-skew tolerance aligned with cross-platform quota readers (no 0ms false rejection).
    internal static readonly TimeSpan ClockSkewTolerance = TimeSpan.FromSeconds(60);

    // Serialize only these small file reads, not the independent T3 turn query.
    private readonly SemaphoreSlim _limitsGate = new(1, 1);
    private Dictionary<(string Root, string Id), T3AntigravityInstance> _lastLimits = [];

    public async Task<T3AntigravityLimits> GetAntigravityLimitsAsync(CancellationToken cancellationToken = default)
    {
        await _limitsGate.WaitAsync(cancellationToken);
        try
        {
            var now = _clock().ToUniversalTime();
            var issues = new List<T3AntigravityIssue>();
            var instances = new List<T3AntigravityInstance>();
            var next = new Dictionary<(string Root, string Id), T3AntigravityInstance>();
            foreach (var location in ResolveLocations())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (settings, error) = await ReadProjectionAsync<ProviderSettings>(
                    Path.Combine(location.Root, "userdata", "settings.json"), "settings", cancellationToken);
                if (error is not null)
                {
                    issues.Add(new(location.Name, error));
                    continue;
                }

                if (settings?.ProviderInstances is not { } providers) continue;
                foreach (var (id, provider) in providers)
                {
                    if (provider?.Driver != "antigravity") continue;
                    // Only configured providers can select a single cache file. Never glob caches.
                    if (!ValidInstanceId(id))
                    {
                        issues.Add(new(location.Name, "invalid_instance"));
                        continue;
                    }

                    var key = (location.Root, id);
                    var current = await ReadLimitsAsync(location, id, provider.Enabled, now, cancellationToken);
                    if (current.Reason is "cache_invalid" or "cache_unreadable"
                        && _lastLimits.TryGetValue(key, out var previous))
                    {
                        current = previous with
                        {
                            SourceName = location.Name, State = "last_known", Reason = current.Reason,
                            Stale = IsStale(previous.CheckedAt, now),
                            Windows = previous.Windows.Select(window => AgeWindow(window, now)).ToArray()
                        };
                    }

                    // Rebuild rather than append: a removed, disabled, mismatched or signed-out
                    // provider must not recover readings from before the transition.
                    if (current.Windows.Any(window => window.UsedPercent.HasValue)) next[key] = current;
                    instances.Add(current);
                }
            }

            _lastLimits = next;
            var state = instances.Count == 0 && issues.Count == 0 ? "not_found"
                : next.Count == 0 ? "unavailable"
                : issues.Count > 0 || instances.Any(i => i.State != "ready") ? "partial" : "ready";
            return new(now, state, issues, instances);
        }
        finally
        {
            _limitsGate.Release();
        }
    }

    internal async Task<AgCachePoll> ReadAntigravityObservationsAsync(CancellationToken token, Action<string>? onFile = null)
    {
        await _limitsGate.WaitAsync(token);
        try
        {
            var now = _clock().ToUniversalTime();
            var sources = new Dictionary<string, AgCacheSource>(StringComparer.Ordinal);
            var reasons = new List<string>();
            foreach (var location in ResolveLocations())
            {
                token.ThrowIfCancellationRequested();
                var (settings, error) = await ReadProjectionAsync<ProviderSettings>(
                    Path.Combine(location.Root, "userdata", "settings.json"), "settings", token, onFile);
                if (error == "path_blocked")
                {
                    reasons.Add(error);
                    continue;
                }

                string slot;
                try { slot = AntigravityObservationStore.SourceSlot(location.Root); }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
                {
                    reasons.Add("path_blocked");
                    continue;
                }
                if (sources.ContainsKey(slot)) continue;
                var instances = new List<AgCacheInstance>();
                sources.Add(slot, new(slot, error, instances));
                if (settings?.ProviderInstances is not { } providers) continue;
                foreach (var (id, provider) in providers)
                {
                    if (provider?.Driver != "antigravity") continue;
                    if (!ValidInstanceId(id))
                    {
                        reasons.Add("invalid_instance");
                        continue;
                    }

                    var windows = new List<AgCacheWindow>();
                    var windowReasons = new HashSet<string>(StringComparer.Ordinal);
                    var current = await ReadLimitsAsync(location, id, provider.Enabled, now, token,
                        raw => ProjectObservationWindows(raw, windows, windowReasons), onFile);
                    if (current.Reason is { } reason && (reason != "invalid_limits" || windows.Count == 0))
                        windowReasons.Add(reason);
                    instances.Add(new(id, current.CheckedAt, windows,
                        windowReasons.Order(StringComparer.Ordinal).ToArray()));
                }
            }
            return new(sources.Values.ToArray(), reasons.Distinct().Order(StringComparer.Ordinal).ToArray());
        }
        finally
        {
            _limitsGate.Release();
        }
    }

    private static void ProjectObservationWindows(CacheWindow?[] raw, List<AgCacheWindow> windows,
        HashSet<string> reasons)
    {
        var candidates = new List<(AgPoolIdentity Identity, T3AntigravityWindow Window, bool Gemini)>();
        foreach (var item in raw)
        {
            var label = item?.Label?.Trim();
            if (string.IsNullOrEmpty(label))
            {
                reasons.Add("ambiguous_pool");
                continue;
            }

            var separator = label.IndexOf(" · ", StringComparison.Ordinal);
            var group = separator > 0 ? label[..separator].Trim() : null;
            var projected = ProjectWindow(item);
            var duration = item!.WindowDurationMins;
            if (!Missing(duration) && projected.WindowDurationMins is null)
            {
                reasons.Add("invalid_limits");
                continue;
            }

            // T3 shortened the Gemini labels. The bare words Session and Weekly
            // are not evidence of a vendor. Preserve the durable raw pool identity.
            bool gemini = (item.Id, projected.WindowDurationMins, label) is
                ("gemini-5h", 300, "Session") or ("gemini-weekly", 10080, "Weekly");
            candidates.Add((new(label, group, projected.WindowDurationMins * 60), projected, gemini));
        }

        foreach (var pool in candidates.GroupBy(candidate => candidate.Identity))
        {
            if (pool.Count() != 1)
            {
                reasons.Add("ambiguous_pool");
                continue;
            }
            var window = pool.Single().Window;
            if (window.State == "invalid")
            {
                reasons.Add("invalid_limits");
                continue;
            }
            windows.Add(new(pool.Key, window.UsedPercent, window.ResetsAt) { GeminiById = pool.Single().Gemini });
        }
    }

    private static async Task<T3AntigravityInstance> ReadLimitsAsync(
        SourceLocation location, string id, bool? enabled, DateTimeOffset now, CancellationToken token, Action<CacheWindow?[]>? observe = null,
        Action<string>? onFile = null)
    {
        T3AntigravityInstance Unavailable(string reason, DateTimeOffset? at = null) =>
            new(location.Name, id, "unavailable", reason, at, IsStale(at, now), []);

        if (enabled == false) return Unavailable("disabled");
        var (cache, error) = await ReadProjectionAsync<ProviderCache>(
            Path.Combine(location.Root, "caches", id + ".json"), "cache", token, onFile);
        if (error is not null) return Unavailable(error);
        if (cache?.Driver != "antigravity" || cache.InstanceId != id) return Unavailable("instance_mismatch");
        if (cache.Enabled == false) return Unavailable("disabled");
        if (cache.Installed == false || cache.Status is not (null or "ready")) return Unavailable("not_ready");
        var limits = cache.UsageLimits;
        var at = limits is null ? null : ReadInstant(limits.CheckedAt);
        if (limits?.NeedsUsageAccess.ValueKind is JsonValueKind.True or JsonValueKind.Object)
            return Unavailable("needs_usage_access", at);
        if (limits?.Unavailable is { } failure)
            return Unavailable(failure.Reason switch
            {
                "unsupported" => "unsupported",
                "probeFailed" => "probe_failed",
                _ => "unavailable"
            }, at);
        if (limits is null) return Unavailable("not_probed");
        if (at is null || at > now + ClockSkewTolerance) return Unavailable("invalid_limits");
        if (limits.Windows is not { Length: > 0 }) return Unavailable("no_windows", at);

        observe?.Invoke(limits.Windows);
        var windows = limits.Windows.Select(w => AgeWindow(ProjectWindow(w), now)).ToArray();
        var stale = IsStale(at, now);
        var state = !windows.Any(w => w.UsedPercent.HasValue) ? "unavailable"
            : stale ? "stale"
            : windows.Any(w => w.State != "observed") ? "partial" : "ready";
        return new(location.Name, id, state, state == "unavailable" ? "invalid_limits" : null, at, stale, windows);
    }

    // Age is a display warning only: twice T3's observed 48h probe-gap P95 (504 s), rounded up.
    private static bool IsStale(DateTimeOffset? at, DateTimeOffset now) => now - at > TimeSpan.FromMinutes(17);

    private static T3AntigravityWindow AgeWindow(T3AntigravityWindow window, DateTimeOffset now) =>
        window.UsedPercent.HasValue && window.ResetsAt <= now ? window with { State = "expired" } : window;

    private static T3AntigravityWindow ProjectWindow(CacheWindow? window)
    {
        var id = window?.Id ?? "";
        var label = string.IsNullOrWhiteSpace(window?.Label) ? id : window.Label.Trim();
        var separator = label.IndexOf(" · ", StringComparison.Ordinal);
        var group = separator > 0 ? label[..separator].Trim() : null;
        var kind = window?.Kind is "session" or "weekly" ? window.Kind : "other";
        var duration = window?.WindowDurationMins ?? default;
        int? minutes = null;
        if (duration.ValueKind == JsonValueKind.Number && duration.TryGetInt32(out var n)
            && n > 0 && n <= int.MaxValue / 60
            && (kind == "session" ? n == 300 : kind != "weekly" || n == 10080))
        {
            minutes = n;
        }
        var reset = window?.ResetsAt ?? default;
        var resetsAt = ReadInstant(reset);
        var used = window?.UsedPercent ?? default;
        var percent = used.ValueKind == JsonValueKind.Number && used.TryGetDouble(out var p) && p is >= 0 and <= 100
            ? (double?)p : null;
        var invalid = string.IsNullOrWhiteSpace(id) || (!Missing(reset) && resetsAt is null)
            || (!Missing(duration) && minutes is null) || (!Missing(used) && percent is null);
        return new(id, group, label, kind, minutes, invalid ? null : percent, resetsAt,
            invalid ? "invalid" : percent.HasValue ? "observed" : "missing");
    }

    private static bool Missing(JsonElement field) => field.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

    private static DateTimeOffset? ReadInstant(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.String || !field.TryGetDateTimeOffset(out var value)) return null;
        var text = field.GetString()!;
        return text.Contains('T') && (text.EndsWith('Z') || text[^6] is '+' or '-') ? value.ToUniversalTime() : null;
    }

    private static bool ValidInstanceId(string id) => id.Length is > 0 and <= 128
        && char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static async Task<(T? Value, string? Error)> ReadProjectionAsync<T>(
        string path, string source, CancellationToken token, Action<string>? onFile = null) where T : class
    {
        try
        {
            if (!Path.IsPathFullyQualified(path)) return (null, "path_blocked");
            var fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)) return (null, "path_blocked");

            // The configured root comes from ResolveLocations, including fixture mode.
            // Recheck ancestors before each open: a junction can appear after startup.
            var components = new Stack<string>();
            for (var part = fullPath; part is not null; part = Path.GetDirectoryName(part))
                components.Push(part);
            while (components.TryPop(out var part))
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    return (null, "path_blocked");

            onFile?.Invoke(fullPath);
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            var value = await JsonSerializer.DeserializeAsync<T>(stream, ProjectionJson, token);
            return value is null ? (null, source + "_invalid") : (value, null);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, source + "_missing");
        }
        catch (JsonException) { return (null, source + "_invalid"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, source + "_unreadable");
        }
    }

    // Only project these fields. The serializer skips unknown subtrees, including
    // provider config, environment, auth, model lists and free-form error messages.
    private static readonly JsonSerializerOptions ProjectionJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private sealed record ProviderSettings(Dictionary<string, ConfiguredProvider?>? ProviderInstances);
    private sealed record ConfiguredProvider(string? Driver, bool? Enabled);
    private sealed record ProviderCache(string? InstanceId, string? Driver, bool? Enabled, bool? Installed,
        string? Status, CacheLimits? UsageLimits);
    private sealed record CacheLimits(JsonElement CheckedAt, CacheFailure? Unavailable,
        JsonElement NeedsUsageAccess, CacheWindow?[]? Windows);
    private sealed record CacheFailure(string? Reason);
    private sealed record CacheWindow(string? Id, string? Label, string? Kind, JsonElement WindowDurationMins,
        JsonElement UsedPercent, JsonElement ResetsAt);
}

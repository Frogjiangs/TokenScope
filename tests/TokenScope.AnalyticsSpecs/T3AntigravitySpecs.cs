using System.Net;
using System.Text.Json;
using TokenScope.Core.T3Code;

internal static class T3AntigravitySpecs
{
    private static readonly DateTimeOffset Probe = DateTimeOffset.Parse("2026-12-12T07:04:22.169Z");

    public static Task RouteAsync() => T3CodeSpecs.WithFixtureAsync(async fixture =>
    {
        var root = Path.Combine(fixture.Root, "t3-home");
        var url = new Uri(fixture.Host.BaseUri!, "api/v1/t3/antigravity/limits");
        using var denied = await fixture.Client.GetAsync(url);
        Expect(denied.StatusCode == HttpStatusCode.Unauthorized, "Limits bypassed dashboard authentication.");
        fixture.Authorize();
        await Settings(root, ("ag", "antigravity", true), ("other", "gemini", true));
        await Cache(root, "other", SingleWindow(Probe, 81));
        await Cache(root, "removed", SingleWindow(Probe, 82));
        await Cache(root, "ag", SingleWindow(DateTimeOffset.UtcNow.AddSeconds(-5), 0));
        using var locked = new FileStream(fixture.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.None);
        using var response = await fixture.Client.GetAsync(url);
        Expect(response.StatusCode == HttpStatusCode.OK && response.Headers.CacheControl?.NoStore == true,
            "Limits require a readable overview or were cacheable.");
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        var result = json.RootElement;
        var instance = result.GetProperty("instances").EnumerateArray().Single();
        var window = instance.GetProperty("windows").EnumerateArray().Single();
        Expect(result.GetProperty("state").GetString() == "ready"
               && result.GetProperty("source").GetString() == "t3-provider-cache"
               && instance.GetProperty("instanceId").GetString() == "ag"
               && window.GetProperty("usedPercent").GetDouble() == 0
               && window.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
               && window.GetProperty("group").GetString() == "Shared pool",
            "A foreign cache was selected or zero and absent reset were conflated.");
        Expect(!body.Contains("private", StringComparison.OrdinalIgnoreCase)
               && !body.Contains("auth", StringComparison.OrdinalIgnoreCase)
               && !body.Contains("config", StringComparison.OrdinalIgnoreCase)
               && !body.Contains("models", StringComparison.OrdinalIgnoreCase)
               && !body.Contains(fixture.Root, StringComparison.OrdinalIgnoreCase),
            "The projection included non-quota data.");

        await File.WriteAllTextAsync(CachePath(root, "ag"), "{");
        using var broken = await fixture.Client.GetAsync(url);
        using var last = JsonDocument.Parse(await broken.Content.ReadAsStringAsync());
        Expect(last.RootElement.GetProperty("instances")[0].GetProperty("state").GetString() == "last_known",
            "An unreadable cache was presented as a current value.");
        await Settings(root, ("other", "gemini", true));
        using var empty = await fixture.Client.GetAsync(url);
        using var unavailable = JsonDocument.Parse(await empty.Content.ReadAsStringAsync());
        Expect(unavailable.RootElement.GetProperty("state").GetString() == "not_found",
            "A removed instance remained on the ordinary API.");
    });

    public static Task WindowsAsync() => T3CodeSpecs.WithFixtureAsync(async fixture =>
    {
        var root = Path.Combine(fixture.Root, "only-cache");
        var now = Probe.AddMinutes(1);
        var reader = new T3CodeAnalyticsService([root], () => now);
        await Settings(root, ("ag", "antigravity", true));
        await Cache(root, "ag", new
        {
            checkedAt = Probe,
            windows = new object[]
            {
                new { id = "future-id", kind = "weekly", label = "A · Weekly", windowDurationMins = 10080,
                    usedPercent = 92.42652133107185, resetsAt = now.AddMinutes(1) },
                new { id = "unknown", kind = "other", label = "Daily", usedPercent = 0 },
                new { id = "missing", kind = "session", windowDurationMins = 300 },
                new { id = "out-of-range", usedPercent = 101 },
                new { id = "string", usedPercent = "0" },
                new { id = "bad-reset", usedPercent = 98, resetsAt = "yesterday" },
                new { id = "bad-duration", kind = "session", usedPercent = 1, windowDurationMins = 10080 },
                new { id = "spent", kind = "session", usedPercent = 100, resetsAt = now }
            }
        });
        var snapshot = await reader.GetAntigravityLimitsAsync();
        var row = snapshot.Instances.Single();
        var windows = row.Windows;
        Expect(snapshot.State == "partial" && row is { State: "partial", Stale: false } && row.CheckedAt == Probe
               && windows[0] is { State: "observed", UsedPercent: 92.42652133107185, Group: "A", WindowDurationMins: 10080 }
               && windows[1] is { State: "observed", UsedPercent: 0, ResetsAt: null, Group: null, WindowDurationMins: null }
               && windows[2] is { State: "missing", UsedPercent: null }
               && windows.Skip(3).Take(4).All(w => w is { State: "invalid", UsedPercent: null })
               && windows[7] is { State: "expired", UsedPercent: 100 },
            "The reader synthesized a group, coerced missing data or lost a valid neighboring window.");
        now = Probe.AddMinutes(18);
        row = (await reader.GetAntigravityLimitsAsync()).Instances.Single();
        Expect(row is { State: "stale", Stale: true } && row.Windows[0].State == "expired"
               && row.Windows[1].State == "observed", "Probe age and per-window reset were conflated.");

        foreach (var (limits, reason) in new (object?, string)[]
        {
            (null, "not_probed"),
            (new { needsUsageAccess = true }, "needs_usage_access"),
            (new { unavailable = new { reason = "unsupported" } }, "unsupported"),
            (new { unavailable = new { reason = "probeFailed", message = "private" } }, "probe_failed"),
            (new { checkedAt = Probe, windows = Array.Empty<object>() }, "no_windows"),
            (new { checkedAt = "bad", windows = new[] { new { id = "ag", usedPercent = 0 } } }, "invalid_limits"),
            (SingleWindow(now.AddDays(1), 8), "invalid_limits")
        })
        {
            await Cache(root, "ag", limits);
            row = (await reader.GetAntigravityLimitsAsync()).Instances.Single();
            Expect(row.State == "unavailable" && row.Reason == reason && row.Windows.Count == 0,
                "Unavailable readings lost reason: " + reason);
        }
    });

    public static Task IsolationAsync() => T3CodeSpecs.WithFixtureAsync(async fixture =>
    {
        var first = Path.Combine(fixture.Root, "first");
        var second = Path.Combine(fixture.Root, "second");
        var now = Probe.AddMinutes(1);
        var reader = new T3CodeAnalyticsService([first, second], () => now);
        await Settings(first, ("ag", "antigravity", true));
        await Settings(second, ("ag", "antigravity", true));
        await Cache(first, "ag", SingleWindow(Probe, 12, Probe.AddMinutes(3)));
        await Cache(second, "ag", SingleWindow(Probe, 91));
        var rows = (await reader.GetAntigravityLimitsAsync()).Instances;
        Expect(rows.Count == 2 && rows[0].Windows.Single().UsedPercent == 12
               && rows[1].Windows.Single().UsedPercent == 91, "Same-id instances shared a quota pool.");

        await File.WriteAllTextAsync(CachePath(first, "ag"), "{");
        now = Probe.AddMinutes(20);
        rows = (await reader.GetAntigravityLimitsAsync()).Instances;
        Expect(rows[0] is { State: "last_known", Reason: "cache_invalid", Stale: true }
               && rows[0].CheckedAt == Probe && rows[0].Windows.Single() is { State: "expired", UsedPercent: 12 }
               && rows[1] is { State: "stale", Reason: null } && rows[1].Windows.Single().UsedPercent == 91,
            "A partial write changed time, lost age or crossed roots.");
        await Cache(first, "ag", SingleWindow(now, 0));
        rows = (await reader.GetAntigravityLimitsAsync()).Instances;
        Expect(rows[0] is { State: "ready", Stale: false } && rows[0].Windows.Single().UsedPercent == 0,
            "A reset or repaired source did not replace stale data.");

        await Settings(first, ("new", "antigravity", true));
        await Cache(second, "ag", SingleWindow(now, 71), "wrong");
        rows = (await reader.GetAntigravityLimitsAsync()).Instances;
        Expect(rows[0] is { InstanceId: "new", Reason: "cache_missing" }
               && rows[1].Reason == "instance_mismatch" && rows.All(s => s.Windows.Count == 0),
            "A switched or mismatching instance inherited a different cache.");
        await Settings(first, ("ag", "antigravity", true), ("../outside", "antigravity", true));
        await File.WriteAllTextAsync(CachePath(first, "ag"), "{");
        await Settings(second, ("ag", "antigravity", false));
        var after = await reader.GetAntigravityLimitsAsync();
        Expect(after.State == "unavailable" && after.Issues.Single().Reason == "invalid_instance"
               && after.Instances[0] is { Reason: "cache_invalid", Windows.Count: 0 }
               && after.Instances[1] is { Reason: "disabled", Windows.Count: 0 },
            "Re-adding a provider revived old values or allowed an unsafe instance key.");
        await File.WriteAllTextAsync(Path.Combine(first, "userdata", "settings.json"), "{");
        await Settings(second, ("ag", "antigravity", true));
        await Cache(second, "ag", SingleWindow(now, 19), driver: "codex");
        after = await reader.GetAntigravityLimitsAsync();
        Expect(after.Issues.Single().Reason == "settings_invalid"
               && after.Instances.Single().Reason == "instance_mismatch",
            "Invalid configuration or a wrong cache driver selected foreign data.");
    });

    private static Task Settings(string home, params (string Id, string Driver, bool Enabled)[] entries)
    {
        Directory.CreateDirectory(Path.Combine(home, "userdata"));
        Directory.CreateDirectory(Path.Combine(home, "caches"));
        return File.WriteAllTextAsync(Path.Combine(home, "userdata", "settings.json"), JsonSerializer.Serialize(new
        {
            providerInstances = entries.ToDictionary(e => e.Id,
                e => new { driver = e.Driver, enabled = e.Enabled, config = new { payload = "private" } })
        }));
    }

    private static string CachePath(string home, string id) => Path.Combine(home, "caches", id + ".json");

    private static Task Cache(string home, string id, object? limits, string? instance = null, string driver = "antigravity") =>
        File.WriteAllTextAsync(CachePath(home, id), JsonSerializer.Serialize(new
        {
            instanceId = instance ?? id, driver, status = "ready", checkedAt = Probe.AddDays(3),
            auth = new { label = "private" }, models = new[] { "private" }, usageLimits = limits
        }));

    private static object SingleWindow(DateTimeOffset checkedAt, double usedPercent, DateTimeOffset? resetsAt = null) =>
        new { checkedAt, windows = new[] { new { id = "ag", kind = "session", label = "Shared pool · 5-hour",
            windowDurationMins = 300, usedPercent, resetsAt } } };

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

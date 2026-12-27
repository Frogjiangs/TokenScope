using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Configuration;
using TokenScope.Core.History;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using ZstdSharp;

internal static class FixtureSourcesSpecs
{
    public static Task LaunchAndDefaultPathsAsync()
    {
        var path = Path.GetFullPath(Path.GetTempPath());
        var normal = AppLaunchOptions.Parse([]);
        var isolated = AppLaunchOptions.Parse(["--isolated-instance", "--data-dir", path, "--sessions-root", path]);
        var fixture = AppLaunchOptions.Parse(["--isolated-instance", "--data-dir", path, "--fixture-root", path]);
        Expect(normal.FixtureRoot is null && !normal.IsolatedInstance
            && isolated.FixtureRoot is null && isolated.SessionsRoot == path,
            "Existing desktop and isolated launch contracts must remain unchanged.");
        Expect(fixture.FixtureRoot == path && fixture.SessionsRoot is null && fixture.IsolatedInstance,
            "Fixture launch must own its source paths.");
        Reject(() => AppLaunchOptions.Parse(["--fixture-root", path]), "--isolated-instance");
        Reject(() => AppLaunchOptions.Parse(["--isolated-instance", "--fixture-root", path]), "--data-dir");
        Reject(() => AppLaunchOptions.Parse(
            ["--isolated-instance", "--data-dir", path, "--fixture-root", path, "--sessions-root", path]), "--sessions-root");

        var configured = Environment.GetEnvironmentVariable("CODEX_HOME");
        try
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", null);
            ExpectCodexRoots(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"));
            Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(path, "explicit-codex-fixture"));
            ExpectCodexRoots(Path.Combine(path, "explicit-codex-fixture"));
        }
        finally { Environment.SetEnvironmentVariable("CODEX_HOME", configured); }
        var claude = ClaudeRootDiscoveryOptions.FromEnvironment();
        var quota = ClaudeQuotaSignalOptions.ForCurrentUser(null);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Expect(claude.UserProfile == profile
            && claude.T3Homes.TakeLast(2).Select(home => home.Path).SequenceEqual(
                new[] { Path.Combine(profile, ".t3"), Path.Combine(local, "T3-School", "t3") })
            && claude.InheritedClaudeConfigDir == Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")
            && quota.DefaultConfigDirectory == Path.Combine(profile, ".claude")
            && quota.DesktopDataRoot == Path.Combine(local, "Claude-Data"),
            "Normal Claude and T3 source resolution must preserve the original machine fallbacks.");
        return Task.CompletedTask;
    }

    private static void ExpectCodexRoots(string home) => Expect(
        CodexPathResolver.GetHomeDirectory() == home
        && CodexPathResolver.GetSessionsRoot() == Path.Combine(home, "sessions")
        && CodexPathResolver.GetArchiveRoot() == Path.Combine(home, "archived_sessions"),
        "Normal Codex roots must preserve CODEX_HOME and its default archive rules.");

    public static async Task DecodedHistoryProvenanceAsync()
    {
        var temp = Path.Combine(Path.GetTempPath(), "tokenscope-fixture-decoding", Guid.NewGuid().ToString("N"));
        var root = Path.Combine(temp, "fixture");
        var sessions = Path.Combine(root, "codex_home", "sessions");
        var archive = Path.Combine(root, "codex_home", "archived_sessions");
        var data = Path.Combine(temp, "data");
        var outsideDecode = Path.Combine(data, "history-decoded");
        var insideDecode = Path.Combine(root, "history-decoded");
        Directory.CreateDirectory(sessions);
        Directory.CreateDirectory(archive);
        Directory.CreateDirectory(outsideDecode);
        Directory.CreateDirectory(insideDecode);
        var old = DateTimeOffset.UtcNow.AddHours(-1);
        const string outsideId = "00000000-0000-4000-8000-000000000031";
        const string unownedId = "00000000-0000-4000-8000-000000000032";
        var outside = Path.Combine(outsideDecode, $"rollout-{outsideId}.jsonl");
        var unowned = Path.Combine(insideDecode, $"rollout-{unownedId}.jsonl");
        var sessionId = "00000000-0000-4000-8000-000000000033";
        var bytes = Encoding.UTF8.GetBytes(Rollout(old, sessionId));
        var original = Path.Combine(sessions, $"rollout-{sessionId}.jsonl");
        var compressed = Path.Combine(archive, Path.GetFileName(original) + ".zst");
        try
        {
            await File.WriteAllTextAsync(outside, Rollout(old, outsideId));
            await File.WriteAllTextAsync(unowned, Rollout(old, unownedId));
            File.SetLastWriteTimeUtc(outside, old.UtcDateTime);
            File.SetLastWriteTimeUtc(unowned, old.UtcDateTime);

            var repository = new TelemetryRepository(Path.Combine(data, "tokenscope.db"));
            await repository.InitializeAsync();
            var fixture = FixtureSources.Open(root);
            var parser = new CodexEventParser();
            var options = new HistoryBackfillOptions
            {
                SessionsRoot = sessions, AdditionalSessionsRoots = [archive],
                DecodedSourcesRoot = outsideDecode, Enabled = true, OnlyWhenIdle = false,
                MinimumFileAge = TimeSpan.Zero, DelayBetweenChunksMilliseconds = 0
            };
            var backfill = new CodexHistoryBackfill(parser, repository, fixture: fixture);
            await backfill.RunBatchAsync(options, true);
            Expect((await repository.GetHistoryBackfillCheckpointsAsync()).Count == 0
                && await repository.CountAsync("token_samples") == 0,
                "Neither the data directory nor an unrelated fixture scratch file is a history source.");

            // Model a pending checkpoint whose source was moved and compressed
            // by Codex. No unrelated archive is needed to recover it.
            using var compressor = new Compressor();
            await File.WriteAllBytesAsync(compressed, compressor.Wrap(bytes).ToArray());
            File.SetLastWriteTimeUtc(compressed, old.UtcDateTime);
            await repository.UpsertHistoryBackfillCheckpointAsync(new HistoryBackfillCheckpoint(
                original, 0, bytes.Length, old, "pending", null, sessionId, null, false, 0, 0, 0, 0, old, null));
            var firstDecode = await backfill.RunBatchAsync(options, true);
            var inventory = backfill.SourceInventory;
            Expect(backfill.DecodedCompressedSources == (1, bytes.Length),
                $"Expected one decoded archive; compressed={inventory?.CompressedSources}, "
                + $"moved-and-compressed={inventory?.MovedAndCompressed}, without-replacement={inventory?.MissingWithoutReplacement}, "
                + $"decoded={backfill.DecodedCompressedSources}, inspected={firstDecode.BytesInspected}.");
            for (var batch = 0; batch < 3 && await repository.CountAsync("token_samples") < 2; batch++)
                await backfill.RunBatchAsync(options, true);
            var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
            var copies = checkpoints.Keys.Where(path => path != original).ToArray();
            Expect(copies.Length == 1,
                $"Expected one decoded checkpoint; copies={copies.Length}, scanned={backfill.SourceInventory?.JsonlSources}.");
            var decoded = copies[0];
            Expect(Path.GetRelativePath(fixture.DecodedHistoryRoot, decoded)
                    .Split(Path.DirectorySeparatorChar).Length == 3
                && fixture.AllowsSourcePath(decoded)
                && Path.GetFileName(decoded) == Path.GetFileName(original)
                && backfill.DecodedCompressedSources == (1, bytes.Length)
                && await repository.CountAsync("token_samples") == 2,
                "A real fixture archive must replay exactly two samples from its private decoded copy.");

            // The old non-fixture input contract still permits its supplied
            // decoded directory. Use a separate, empty synthetic ledger.
            var ordinary = new TelemetryRepository(Path.Combine(data, "ordinary.db"));
            await ordinary.InitializeAsync();
            await new CodexHistoryBackfill(parser, ordinary).RunBatchAsync(options, true);
            Expect(await ordinary.CountAsync("token_samples") == 2
                && (await ordinary.GetHistoryBackfillCheckpointsAsync()).ContainsKey(outside),
                "A normal caller must keep its existing history decoding behavior.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(temp, recursive: true);
        }

        static string Rollout(DateTimeOffset at, string session)
        {
            var lines = new List<string> { JsonSerializer.Serialize(new
            {
                timestamp = at, type = "session_meta",
                payload = new { id = session, cwd = "fixture", originator = "codex_cli_rs", source = "cli" }
            }) };
            for (var index = 1; index <= 2; index++)
            {
                var delta = new { input_tokens = 7, cached_input_tokens = 0, cache_write_input_tokens = 0,
                    output_tokens = 4, reasoning_output_tokens = 0, total_tokens = 11 };
                var total = new { input_tokens = 7 * index, cached_input_tokens = 0, cache_write_input_tokens = 0,
                    output_tokens = 4 * index, reasoning_output_tokens = 0, total_tokens = 11 * index };
                lines.Add(JsonSerializer.Serialize(new { timestamp = at.AddSeconds(index), type = "event_msg",
                    payload = new { type = "token_count", info = new { total_token_usage = total,
                        last_token_usage = delta, model_context_window = 4096 } } }));
            }
            return string.Join('\n', lines) + '\n';
        }
    }

    public static Task ConfinesSourcesAsync()
    {
        var temp = Path.Combine(Path.GetTempPath(), "tokenscope-fixture-sources", Guid.NewGuid().ToString("N"));
        var root = Path.Combine(temp, "fixture");
        var outside = Path.Combine(temp, "fixture-outside");
        var data = Path.Combine(temp, "data");
        var config = Path.Combine(root, "claude_school");
        var variables = new[] { "CODEX_HOME", "T3CODE_HOME", "CLAUDE_CONFIG_DIR" };
        var previous = variables.ToDictionary(name => name, name => Environment.GetEnvironmentVariable(name));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "t3_home", "userdata"));
            Directory.CreateDirectory(outside);
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(config);
            foreach (var name in variables) Environment.SetEnvironmentVariable(name, outside);

            object Instance(string driver, string home) => new { driver, config = new { homePath = home } };
            WriteSettings(new Dictionary<string, object>
            {
                ["inside"] = Instance("claudeAgent", config),
                ["outside"] = Instance("claudeAgent", outside),
                ["codex-outside"] = Instance("codex", outside),
                ["codex-env-outside"] = new
                {
                    driver = "codex",
                    environment = new[] { new { name = "CODEX_HOME", value = outside } }
                }
            });
            var fixture = FixtureSources.Open(root);
            var claude = fixture.ClaudeDiscoveryOptions();
            var quota = fixture.ClaudeSignalOptions();
            var discovered = ClaudeProjectRootDiscovery.Discover(claude);
            Expect(discovered.Roots.Select(item => item.ConfigDirectory).SequenceEqual(new[] { fixture.ClaudeHome, config }),
                "The fixture must ignore inherited Claude/T3 paths and reject an instance outside the root.");
            Expect(discovered.T3Homes.Single().ClaudeInstances.Single(item => item.InstanceId == "outside").ConfigDirectory is null,
                "An out-of-root T3 Claude setting must remain unavailable.");
            var fixtureCodex = fixture.ResolveProviderHome(
                JsonSerializer.SerializeToElement(Instance("codex", outside)), "codex");
            var fixtureCodexEnv = fixture.ResolveProviderHome(JsonSerializer.SerializeToElement(new
            {
                environment = new[] { new { name = "CODEX_HOME", value = outside } }
            }), "codex");
            Expect(fixtureCodex.Directory is null && fixtureCodexEnv.Directory is null
                && fixture.ResolveProviderHome(default, "codex").Directory == fixture.CodexHome,
                "Neither T3 Codex settings nor inherited CODEX_HOME may select a machine path.");
            Expect(quota.T3Homes.SequenceEqual(new[] { fixture.T3Home }) && quota.ExtraConfigDirectories.Count == 0
                && quota.DesktopDataRoot == fixture.DesktopDataRoot && quota.SeedDirectory == fixture.QuotaSeedRoot
                && fixture.Status.T3Projection == Path.Combine(root, "t3_home", "userdata", "statev2.sqlite"),
                "The signal and projection readers must use the same fixture namespace.");

            FixtureSources.ValidateDataDirectory(data, fixture);
            Expect(FixtureSources.ReadStatus(data) is null, "Ordinary data must not be marked as fixture data.");
            fixture.WriteStatus(data);
            var status = FixtureSources.ReadStatus(data);
            Expect(status is { Mode: "fixture", Label: "夹具模式", LiveQuotaPolling: false,
                    DesktopWorker: false, HostProcessSampling: false, LiveOtel: false } && status.Root == root,
                "Read-only diagnostics must report the actual fixture root and disabled machine sources.");
            FixtureSources.ValidateDataDirectory(data, fixture);
            Reject(() => FixtureSources.ValidateDataDirectory(data, null), "--fixture-root");
            Reject(() => FixtureSources.ValidateDataDirectory(data, FixtureSources.Open(outside)), "same --fixture-root");
            var markedDb = Path.Combine(data, "tokenscope.db");
            Reject(() => DatabaseProcessLease.AcquireWriter(markedDb), "--fixture-root");
            Expect(!File.Exists(markedDb + ".writer.lock"), "A rejected writer must not create a fixture lock file.");
            using (DatabaseProcessLease.AcquireWriter(markedDb, fixture))
            {
                Reject(() => DatabaseProcessLease.AcquireWriter(markedDb), "--fixture-root");
                using var sameOwner = DatabaseProcessLease.AcquireWriter(markedDb, fixture);
            }

            File.WriteAllText(Path.Combine(outside, "tokenscope.db"), "an existing non-fixture ledger");
            Reject(() => FixtureSources.ValidateDataDirectory(outside, fixture), "fresh --data-dir");

            void WriteSettings(Dictionary<string, object> instances) => File.WriteAllText(
                Path.Combine(root, "t3_home", "userdata", "settings.json"),
                JsonSerializer.Serialize(new { providerInstances = instances }));
        }
        finally
        {
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
            Directory.Delete(temp, recursive: true);
        }
        return Task.CompletedTask;
    }

    private static void Reject(Action action, string expected)
    {
        try
        {
            action();
        }
        catch (ArgumentException exception) when (exception.Message.Contains(expected, StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException($"Expected argument rejection mentioning {expected}.");
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

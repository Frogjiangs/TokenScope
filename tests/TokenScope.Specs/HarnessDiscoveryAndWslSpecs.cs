using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Configuration;
using TokenScope.Core.Harnesses;
using TokenScope.Core.Harnesses.Collectors;
using TokenScope.Core.T3Code;

internal static class HarnessDiscoveryAndWslSpecs
{
    public static async Task DiscoveryZeroCostAndProbeFirstAsync()
    {
        await ZeroCostWhenAllAbsentAndInitialDelayAsync();
        await DiscoveryTransitionsAndDisposeAsync();
        await WslSlotTransitionsAsync();
        await RestoreRegistryAfterRestartAsync();
        await Tier1CoverageAndFallbackAsync();
        await Tier1PlatformAndReadErrorsAsync();
        await MixedPlatformLoopbackReplayLateAndTakeoverAsync();
        await RegistryWriteRecoveryAsync();
        await RegistryRetryCancellationAsync();
    }

    public static async Task WslResolverSecurityAndBackoffAsync()
    {
        var baseTime = DateTimeOffset.Parse("2026-12-20T10:00:00Z", CultureInfo.InvariantCulture);

        // 1) Default resolver on non-Windows must never throw and must remain empty.
        var defaultResolver = new WslLocalHomeResolver();
        Expect(
            defaultResolver.ProbeTimeout == TimeSpan.FromMilliseconds(150)
            && defaultResolver.FailureBackoff == TimeSpan.FromMinutes(5),
            "WslLocalHomeResolver default timeout/backoff disagreed with 150ms / 5m contract.");
        if (!OperatingSystem.IsWindows())
        {
            await defaultResolver.RefreshAsync(baseTime);
            Expect(
                defaultResolver.ReachableHomes.Count == 0 && defaultResolver.LastErrorCodes.Count == 0,
                "Default WslLocalHomeResolver on non-Windows must report empty homes and no errors.");
            Expect(
                WslLocalHomeResolver.Shared.ReachableHomes.Count == 0,
                "WslLocalHomeResolver.Shared on non-Windows must report empty ReachableHomes.");
        }

        // 2) Registry filtering (docker-desktop*, State==0, invalid names), 150ms timeout, and 5m backoff.
        var registrySource = new MutableWslRegistrySource(
        [
            new WslRegistryDistribution("Ubuntu", BasePath: null, DefaultUid: 1000, State: 1, IsDefault: true),
            new WslRegistryDistribution("Ubuntu-Stopped", BasePath: null, DefaultUid: 1000, State: 0),
            new WslRegistryDistribution("docker-desktop", BasePath: null, DefaultUid: 1000, State: 1),
            new WslRegistryDistribution("docker-desktop-data", BasePath: null, DefaultUid: 1000, State: 1),
            new WslRegistryDistribution("../evil", BasePath: null, DefaultUid: 1000, State: 1),
            new WslRegistryDistribution("", BasePath: null, DefaultUid: 1000, State: 1)
        ]);

        var probeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var probeShouldHang = true;
        var currentTime = baseTime;

        var resolver = new WslLocalHomeResolver(
            registrySource: registrySource,
            reachabilityProbe: async (distro, ct) =>
            {
                probeCounts[distro] = probeCounts.TryGetValue(distro, out var count) ? count + 1 : 1;
                if (probeShouldHang)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }

                return true;
            },
            homePathResolver: (_, _, _) => ValueTask.FromResult<string?>("dev"),
            utcNow: () => currentTime,
            probeTimeout: TimeSpan.FromMilliseconds(150),
            failureBackoff: TimeSpan.FromMinutes(5));

        var timeoutWatch = Stopwatch.StartNew();
        await resolver.RefreshAsync(currentTime);
        timeoutWatch.Stop();

        Expect(
            timeoutWatch.Elapsed >= TimeSpan.FromMilliseconds(120)
            && timeoutWatch.Elapsed < TimeSpan.FromMilliseconds(1000),
            $"Expected bounded 150ms WSL probe timeout, observed {timeoutWatch.Elapsed.TotalMilliseconds:F1}ms.");
        Expect(
            probeCounts.GetValueOrDefault("Ubuntu") == 1
            && !probeCounts.ContainsKey("Ubuntu-Stopped")
            && !probeCounts.ContainsKey("docker-desktop")
            && !probeCounts.ContainsKey("docker-desktop-data")
            && !probeCounts.ContainsKey("../evil"),
            "WSL resolver must probe only active valid non-Docker distros and skip State==0.");
        Expect(
            resolver.ReachableHomes.Count == 0
            && resolver.LastErrorCodes.GetValueOrDefault("Ubuntu") == "wsl_stopped"
            && resolver.LastErrorCodes.GetValueOrDefault("Ubuntu-Stopped") == "wsl_stopped",
            "Timed-out and State==0 distros must report wsl_stopped and no reachable homes.");

        // Within 5m backoff window (+1m, +4m59s): 0 new probes.
        currentTime = baseTime.AddMinutes(1);
        await resolver.RefreshAsync(currentTime);
        Expect(
            probeCounts.GetValueOrDefault("Ubuntu") == 1
            && resolver.LastErrorCodes.GetValueOrDefault("Ubuntu") == "wsl_stopped",
            "WSL resolver must enforce 5-minute failure backoff (+1m triggered unexpected probe).");

        currentTime = baseTime.AddMinutes(4).AddSeconds(59);
        await resolver.RefreshAsync(currentTime);
        Expect(
            probeCounts.GetValueOrDefault("Ubuntu") == 1,
            "WSL resolver must not re-probe before full 5-minute backoff expires.");

        // After 5m backoff: probe runs again and resolves home.
        probeShouldHang = false;
        currentTime = baseTime.AddMinutes(5);
        await resolver.RefreshAsync(currentTime);
        Expect(
            probeCounts.GetValueOrDefault("Ubuntu") == 2
            && resolver.ReachableHomes.Count == 1
            && resolver.ReachableHomes[0] == new WslDistroHome("Ubuntu", @"\\wsl.localhost\Ubuntu\home\dev", true)
            && !resolver.LastErrorCodes.ContainsKey("Ubuntu"),
            "WSL resolver must recover after 5m backoff and publish normalized Ubuntu home.");

        // 3) Unresolved homePath triggers wsl_home_unresolved + 5m backoff.
        var homeResolveCalls = 0;
        var unresolvedClock = baseTime;
        var unresolvedResolver = new WslLocalHomeResolver(
            registrySource: new MutableWslRegistrySource([new WslRegistryDistribution("Ubuntu", DefaultUid: 1000, State: 1)]),
            reachabilityProbe: (_, _) => ValueTask.FromResult(true),
            homePathResolver: (_, _, _) =>
            {
                homeResolveCalls++;
                return ValueTask.FromResult<string?>(null);
            },
            utcNow: () => unresolvedClock);

        await unresolvedResolver.RefreshAsync(unresolvedClock);
        Expect(
            homeResolveCalls == 1
            && unresolvedResolver.ReachableHomes.Count == 0
            && unresolvedResolver.LastErrorCodes.GetValueOrDefault("Ubuntu") == "wsl_home_unresolved",
            "Null home resolution must record wsl_home_unresolved.");

        await unresolvedResolver.RefreshAsync(unresolvedClock.AddMinutes(1));
        Expect(homeResolveCalls == 1, "wsl_home_unresolved must respect 5-minute backoff.");

        await unresolvedResolver.RefreshAsync(unresolvedClock.AddMinutes(5));
        Expect(homeResolveCalls == 2, "wsl_home_unresolved must retry after 5-minute backoff.");

        // 4) _inFlight deduplication prevents piling up un-cancellable hung probes.
        var stuckTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlightCalls = 0;
        var inFlightResolver = new WslLocalHomeResolver(
            registrySource: new MutableWslRegistrySource([new WslRegistryDistribution("Ubuntu", DefaultUid: 1000, State: 1)]),
            reachabilityProbe: (_, _) =>
            {
                inFlightCalls++;
                return new ValueTask<bool>(stuckTcs.Task);
            },
            homePathResolver: (_, _, _) => ValueTask.FromResult<string?>("dev"),
            probeTimeout: TimeSpan.FromMilliseconds(50),
            failureBackoff: TimeSpan.Zero);

        await inFlightResolver.RefreshAsync(baseTime);
        await inFlightResolver.RefreshAsync(baseTime.AddMinutes(1));
        Expect(
            inFlightCalls == 1,
            $"In-flight probe deduplication failed: expected 1 probe call while stuck, got {inFlightCalls}.");
        stuckTcs.TrySetResult(true);
        await inFlightResolver.RefreshAsync(baseTime.AddMinutes(2));
        Expect(
            inFlightResolver.ReachableHomes.Count == 1,
            "Resolver must recover cleanly once an in-flight probe completes.");

        // 5) Registry read exception never throws and surfaces registry_unavailable.
        var failingRegistryResolver = new WslLocalHomeResolver(registrySource: new ThrowingWslRegistrySource());
        await failingRegistryResolver.RefreshAsync(baseTime);
        Expect(
            failingRegistryResolver.ReachableHomes.Count == 0
            && failingRegistryResolver.LastErrorCodes.GetValueOrDefault("registry") == "registry_unavailable",
            "Registry read failure must degrade to registry_unavailable without throwing.");

        // 6) Strict local loopback UNC allowlist and canonicalization.
        Expect(
            resolver.TryNormalizeVerifiedLocalPath(@"\\wsl$\ubuntu\home\dev\proj", out var normalizedWslDollar)
            && normalizedWslDollar == @"\\wsl.localhost\Ubuntu\home\dev\proj",
            "Expected \\\\wsl$\\ubuntu\\home\\dev\\proj to canonicalize to registered casing under \\\\wsl.localhost.");
        Expect(
            resolver.TryNormalizeVerifiedLocalPath("//wsl.localhost/Ubuntu/home/dev/.claude/", out var normalizedForward)
            && normalizedForward == @"\\wsl.localhost\Ubuntu\home\dev\.claude",
            "Expected forward-slash WSL loopback path with trailing slash to normalize cleanly.");
        Expect(
            resolver.IsVerifiedWslLocalPath(@"\\wsl.localhost\Ubuntu\home\dev"),
            "Verified WSL home root must pass IsVerifiedWslLocalPath.");

        var rejectedPaths = new string?[]
        {
            null,
            "",
            "   ",
            @"\\wsl.localhost\FakeDistro\home\dev",
            @"\\wsl.localhost\Ubuntu-Stopped\home\dev",
            @"\\wsl.localhost\docker-desktop\home\dev",
            @"\\wsl.localhost\docker-desktop-data\home\dev",
            @"\\fileserver\share\home\dev",
            @"\\192.168.1.2\share\x",
            "//evil-smb/share/home/dev",
            @"\\wsl.localhost\Ubuntu\etc\passwd",
            @"\\wsl.localhost\Ubuntu\mnt\c\Users\dev",
            @"\\wsl.localhost\Ubuntu\home",
            @"\\wsl.localhost\Ubuntu\home\dev\..\..\etc",
            @"\\wsl.localhost\Ubuntu\home\dev\.\sub",
            @"\\wsl.localhost\Ubuntu\home\dev\a:stream",
            "\\\\wsl.localhost\\Ubuntu\\home\\dev\0tail",
            "\\\\wsl.localhost\\Ubuntu\\home\\dev\n",
            @"\\wsl.localhost\Ubuntu\home\\dev",
            @"\\wsl.localhost\Ubuntu\home\dev\bad*name",
            @"\\?\UNC\wsl.localhost\Ubuntu\home\dev"
        };
        foreach (var badPath in rejectedPaths)
        {
            Expect(
                !resolver.TryNormalizeVerifiedLocalPath(badPath, out _),
                $"Security allowlist unexpectedly accepted unsafe path: '{badPath}'.");
        }

        // 7) Cross-platform CombinePath / CombineHomePath / /etc/passwd parsing.
        Expect(
            WslLocalHomeResolver.CombinePath(@"\\wsl.localhost\Ubuntu\home\dev", ".claude", "projects")
                == @"\\wsl.localhost\Ubuntu\home\dev\.claude\projects"
            && WslLocalHomeResolver.CombineHomePath(@"\\wsl.localhost\Ubuntu\home\dev\", ".local/share", "opencode", "opencode.db")
                == @"\\wsl.localhost\Ubuntu\home\dev\.local\share\opencode\opencode.db",
            "CombinePath / CombineHomePath must produce backslash-separated WSL paths on all OSes.");
        Expect(
            WslLocalHomeResolver.ParseEtcPasswdForHomeUser(
                "root:x:0:0:root:/root:/bin/bash\n"
                + "svc:x:1000:1000::/home/svc:/usr/sbin/nologin\n"
                + "dev:x:1000:1000:,,,:/home/dev:/bin/bash\n",
                1000) == "dev"
            && WslLocalHomeResolver.ParseEtcPasswdForHomeUser("root:x:0:0:root:/root:/bin/bash\n", 1000) is null,
            "ParseEtcPasswdForHomeUser must match DefaultUid, skip nologin, and never guess absent users.");
    }

    public static async Task PathGatesAndRootDiscoveryAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "tokenscope-r48-path-gates-" + Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(tempRoot, "profile");
        var localExtra = Path.Combine(tempRoot, "local-extra");
        var t3Home = Path.Combine(tempRoot, "t3-home");
        var fixtureRoot = Path.Combine(tempRoot, "fixture");
        Directory.CreateDirectory(profile);
        Directory.CreateDirectory(localExtra);
        Directory.CreateDirectory(Path.Combine(t3Home, "userdata"));
        Directory.CreateDirectory(Path.Combine(fixtureRoot, "t3_home", "userdata"));
        Directory.CreateDirectory(Path.Combine(fixtureRoot, ".claude"));

        try
        {
            var resolver = await CreateReachableUbuntuResolverAsync();

            // 1) ClaudeProjectRootDiscovery with WSL resolver + T3 WSL/SMB homePath + configured directories.
            await File.WriteAllTextAsync(
                Path.Combine(t3Home, "userdata", "settings.json"),
                JsonSerializer.Serialize(new
                {
                    providerInstances = new Dictionary<string, object>
                    {
                        ["claude-wsl"] = new
                        {
                            driver = "claudeAgent",
                            enabled = true,
                            config = new { homePath = @"\\wsl$\Ubuntu\home\dev\.claude-t3" }
                        },
                        ["claude-smb"] = new
                        {
                            driver = "claudeAgent",
                            enabled = true,
                            config = new { homePath = @"\\evil-smb\share\claude" }
                        }
                    }
                }));

            var discovery = ClaudeProjectRootDiscovery.Discover(new ClaudeRootDiscoveryOptions
            {
                UserProfile = profile,
                WslResolver = resolver,
                T3Homes = [(t3Home, "test")],
                ConfiguredDirectories =
                [
                    @"\\evil-smb\share\claude",
                    @"\\wsl.localhost\Fake\home\dev\.claude",
                    @"\\wsl.localhost\Ubuntu\home\dev\.claude-extra\projects",
                    localExtra
                ]
            });

            var wslRoot = discovery.Roots.SingleOrDefault(r => r.Key == "wsl:Ubuntu");
            Expect(
                wslRoot is not null
                && wslRoot.ConfigDirectory == @"\\wsl.localhost\Ubuntu\home\dev\.claude"
                && wslRoot.ProjectsPath == @"\\wsl.localhost\Ubuntu\home\dev\.claude\projects"
                && wslRoot.Sources.Count == 1
                && wslRoot.Sources[0].Kind == ClaudeRootKinds.Wsl
                && wslRoot.Sources[0].InstanceId == "Ubuntu"
                && !wslRoot.IsDefaultHome
                && !wslRoot.IsT3InstanceDirectory,
                "ClaudeProjectRootDiscovery must add verified WSL root with Kind=wsl and IsT3InstanceDirectory=false.");

            var extraWslRoot = discovery.Roots.SingleOrDefault(
                r => r.ConfigDirectory == @"\\wsl.localhost\Ubuntu\home\dev\.claude-extra");
            Expect(
                extraWslRoot is not null
                && extraWslRoot.ProjectsPath == @"\\wsl.localhost\Ubuntu\home\dev\.claude-extra\projects",
                "Configured WSL projects directory must normalize to its parent config directory on all platforms.");

            var t3WslRoot = discovery.Roots.SingleOrDefault(
                r => r.ConfigDirectory == @"\\wsl.localhost\Ubuntu\home\dev\.claude-t3");
            Expect(
                t3WslRoot is not null
                && t3WslRoot.IsT3InstanceDirectory
                && t3WslRoot.ProjectsPath == @"\\wsl.localhost\Ubuntu\home\dev\.claude-t3\projects",
                "T3 instance with verified WSL homePath must be admitted as a T3 instance directory.");

            var t3Status = discovery.T3Homes.Single();
            var smbInstance = t3Status.ClaudeInstances.Single(i => i.InstanceId == "claude-smb");
            Expect(
                smbInstance.ConfigDirectory is null && smbInstance.Issue == "网络路径不采集",
                "T3 instance with malicious SMB homePath must be rejected with '网络路径不采集'.");

            Expect(
                discovery.Issues.Count == 2
                && discovery.Issues.All(i => i.Contains("网络路径不采集", StringComparison.Ordinal)),
                $"Expected both SMB and unregistered WSL configured dirs rejected; issues={string.Join("; ", discovery.Issues)}.");

            Expect(
                ClaudeProjectRootDiscovery.NormalizeDirectory(@"\\evil-smb\share\claude", profile, out var smbIssue, resolver) is null
                && smbIssue == "网络路径不采集"
                && ClaudeProjectRootDiscovery.NormalizeDirectory(@"\\wsl.localhost\Fake\home\dev\.claude", profile, out var fakeIssue, resolver) is null
                && fakeIssue == "网络路径不采集"
                && ClaudeProjectRootDiscovery.NormalizeDirectory(localExtra, profile, out var localIssue, resolver) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(localExtra))
                && localIssue is null,
                "NormalizeDirectory must reject SMB/unregistered WSL with '网络路径不采集' while preserving local path behavior.");

            // 2) T3NativeEvidenceReader.IsSafeLocalPath (WSL segmented ReparsePoint + local path gates).
            const string wslProjectsRoot = @"\\wsl.localhost\Ubuntu\home\dev\.claude\projects";
            const string wslProjectDir = @"\\wsl.localhost\Ubuntu\home\dev\.claude\projects\proj-a";
            const string wslSessionFile = @"\\wsl.localhost\Ubuntu\home\dev\.claude\projects\proj-a\session.jsonl";

            var cleanAttrs = new Dictionary<string, FileAttributes>(StringComparer.OrdinalIgnoreCase)
            {
                [wslProjectsRoot] = FileAttributes.Directory,
                [wslProjectDir] = FileAttributes.Directory,
                [wslSessionFile] = FileAttributes.Normal
            };
            FileAttributes ReadClean(string path) => cleanAttrs.TryGetValue(path, out var attr)
                ? attr
                : throw new FileNotFoundException(path);

            var reader = new T3NativeEvidenceReader(wslResolver: resolver);
            Expect(
                reader.TryResolveLocalDirectory(@"\\wsl$\Ubuntu\home\dev\.claude\projects", out var resolved, ReadClean)
                && resolved == wslProjectsRoot
                && !reader.TryResolveLocalDirectory(wslProjectsRoot, out _, _ => FileAttributes.Directory | FileAttributes.ReparsePoint)
                && !reader.TryResolveLocalDirectory(wslProjectsRoot, out _, _ => throw new UnauthorizedAccessException())
                && !reader.TryResolveLocalDirectory(wslProjectsRoot, out _, _ => throw new IOException()),
                "WSL root validation must reject links and unreadable attributes before enumerating files.");

            Expect(
                T3NativeEvidenceReader.IsSafeLocalPath(
                    wslProjectsRoot,
                    @"\\wsl$\Ubuntu\home\dev\.claude\projects\proj-a\session.jsonl",
                    resolver,
                    ReadClean),
                "IsSafeLocalPath must allow verified WSL file under WSL root when no ReparsePoint exists.");
            Expect(
                T3NativeEvidenceReader.IsSafeLocalPath(wslProjectsRoot, wslProjectsRoot, resolver, ReadClean),
                "IsSafeLocalPath must allow a verified WSL path equal to its verified WSL root.");

            Expect(
                !T3NativeEvidenceReader.IsSafeLocalPath(
                    wslProjectsRoot,
                    wslSessionFile,
                    resolver,
                    path => string.Equals(path, wslProjectDir, StringComparison.OrdinalIgnoreCase)
                        ? FileAttributes.Directory | FileAttributes.ReparsePoint
                        : ReadClean(path)),
                "IsSafeLocalPath must reject WSL path when an intermediate segment is a ReparsePoint.");
            Expect(
                !T3NativeEvidenceReader.IsSafeLocalPath(
                    wslProjectsRoot,
                    wslSessionFile,
                    resolver,
                    path => string.Equals(path, wslSessionFile, StringComparison.OrdinalIgnoreCase)
                        ? FileAttributes.ReparsePoint
                        : ReadClean(path)),
                "IsSafeLocalPath must reject WSL path when the leaf file is a ReparsePoint.");
            Expect(
                !T3NativeEvidenceReader.IsSafeLocalPath(
                    wslProjectsRoot,
                    @"\\wsl.localhost\Ubuntu\home\dev\.claude\projects2\session.jsonl",
                    resolver,
                    _ => FileAttributes.Normal),
                "IsSafeLocalPath must reject sibling prefix escape outside WSL root.");
            Expect(
                !T3NativeEvidenceReader.IsSafeLocalPath(
                    wslProjectsRoot,
                    @"\\wsl.localhost\Ubuntu\home\dev\.claude\projects\..\..\etc\passwd",
                    resolver,
                    _ => FileAttributes.Normal),
                "IsSafeLocalPath must reject WSL parent traversal.");
            Expect(
                !T3NativeEvidenceReader.IsSafeLocalPath(
                    @"\\evil-smb\share\projects",
                    @"\\evil-smb\share\projects\session.jsonl",
                    resolver,
                    _ => FileAttributes.Normal),
                "IsSafeLocalPath must reject malicious SMB UNC paths.");

            var localSubDir = Path.Combine(localExtra, "proj-local");
            var localFile = Path.Combine(localSubDir, "session.jsonl");
            Directory.CreateDirectory(localSubDir);
            await File.WriteAllTextAsync(localFile, "{}");
            Expect(
                T3NativeEvidenceReader.IsSafeLocalPath(localExtra, localFile, resolver, _ => FileAttributes.Normal),
                "IsSafeLocalPath must accept clean local file under local root.");
            Expect(
                !T3NativeEvidenceReader.IsSafeLocalPath(
                    localExtra,
                    localFile,
                    resolver,
                    path => string.Equals(path, Path.GetFullPath(localSubDir), StringComparison.OrdinalIgnoreCase)
                        ? FileAttributes.Directory | FileAttributes.ReparsePoint
                        : FileAttributes.Normal),
                "IsSafeLocalPath must reject local file whose intermediate directory is a ReparsePoint.");
            Expect(
                !T3NativeEvidenceReader.IsSafeLocalPath(localExtra, Path.Combine(profile, "outside.jsonl"), resolver, _ => FileAttributes.Normal),
                "IsSafeLocalPath must reject local file outside root.");

            // 3) T3CodeAnalyticsService.NativeRoots WSL homePath admission & malicious SMB rejection.
            using (var claudeWslConfig = JsonDocument.Parse("""{"homePath":"\\\\wsl$\\Ubuntu\\home\\dev\\.claude"}"""))
            {
                var roots = T3CodeAnalyticsService.NativeRoots("claudeAgent", claudeWslConfig.RootElement, resolver);
                Expect(
                    roots.Count == 1 && roots[0] == @"\\wsl.localhost\Ubuntu\home\dev\.claude\projects",
                    "T3CodeAnalyticsService.NativeRoots must admit verified WSL claudeAgent homePath.");
            }

            using (var codexWslConfig = JsonDocument.Parse("""{"homePath":"\\\\wsl.localhost\\Ubuntu\\home\\dev\\.codex"}"""))
            {
                var roots = T3CodeAnalyticsService.NativeRoots("codex", codexWslConfig.RootElement, resolver);
                Expect(
                    roots.SequenceEqual(new[]
                    {
                        @"\\wsl.localhost\Ubuntu\home\dev\.codex\sessions",
                        @"\\wsl.localhost\Ubuntu\home\dev\.codex\archived_sessions"
                    }),
                    "T3CodeAnalyticsService.NativeRoots must admit verified WSL codex homePath.");
            }

            foreach (var badHome in new[]
                     {
                         @"\\evil-smb\share\claude",
                         "//evil-smb/share/claude",
                         @"\\wsl.localhost\FakeDistro\home\dev\.claude",
                         @"\\wsl.localhost\Ubuntu\etc\passwd",
                         @"\\wsl.localhost\Ubuntu\home\dev\..\..\etc"
                     })
            {
                using var badConfig = JsonDocument.Parse(JsonSerializer.Serialize(new { homePath = badHome }));
                var roots = T3CodeAnalyticsService.NativeRoots("claudeAgent", badConfig.RootElement, resolver);
                Expect(
                    roots.Count == 0,
                    $"T3CodeAnalyticsService.NativeRoots unexpectedly admitted unsafe homePath '{badHome}'.");
            }

            using (var localConfig = JsonDocument.Parse(JsonSerializer.Serialize(new { homePath = localExtra })))
            {
                var roots = T3CodeAnalyticsService.NativeRoots("claudeAgent", localConfig.RootElement, resolver);
                Expect(
                    roots.Count == 1 && roots[0] == Path.Combine(Path.GetFullPath(localExtra), "projects"),
                    "T3CodeAnalyticsService.NativeRoots must preserve local homePath resolution.");
            }

            // 4) Zero regression without WslResolver and strict FixtureSources isolation.
            var defaultOnly = ClaudeProjectRootDiscovery.Discover(new ClaudeRootDiscoveryOptions { UserProfile = profile });
            Expect(
                defaultOnly.Roots.Count == 1
                && defaultOnly.Roots[0].Key == "default"
                && defaultOnly.Roots[0].IsDefaultHome
                && !defaultOnly.Roots[0].IsT3InstanceDirectory,
                "Default ClaudeProjectRootDiscovery without WslResolver must remain unchanged.");

            var fixture = FixtureSources.Open(fixtureRoot);
            var fixtureOptions = fixture.ClaudeDiscoveryOptions();
            Expect(
                fixtureOptions.WslResolver is null,
                "FixtureSources.ClaudeDiscoveryOptions must not attach a WslResolver.");
            var fixtureDiscovery = ClaudeProjectRootDiscovery.Discover(fixtureOptions with { WslResolver = resolver });
            Expect(
                fixtureDiscovery.Roots.All(r => r.Sources.All(s => s.Kind != ClaudeRootKinds.Wsl)),
                "Fixture mode must ignore WslResolver and never discover WSL roots.");

            var fixtureReader = new T3NativeEvidenceReader(fixture: fixture, wslResolver: resolver);
            var fixtureRead = await fixtureReader.ReadAsync(
                [
                    new T3NativeEvidenceTarget(
                        "k1",
                        "claudeAgent",
                        "11111111-1111-4111-8111-111111111111",
                        "22222222-2222-4222-8222-222222222222",
                        [wslProjectsRoot])
                ],
                CancellationToken.None);
            Expect(
                fixtureRead.FilesRead == 0 && fixtureRead.Evidence.Count == 0,
                "T3NativeEvidenceReader in fixture mode must never touch WSL roots.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static async Task ZeroCostWhenAllAbsentAndInitialDelayAsync()
    {
        var now = DateTimeOffset.Parse("2026-12-20T10:00:00Z", CultureInfo.InvariantCulture);
        var throwingStore = new ThrowingZeroWriteStore();
        var collector1 = new FakeHarnessCollector(HarnessIds.OpenCode, "OpenCode", HarnessSourceTier.NativeResponseLedger);
        var collector2 = new FakeHarnessCollector(HarnessIds.GeminiCli, "Gemini CLI", HarnessSourceTier.NativeResponseLedger);

        var recordedDelays = new List<TimeSpan>();
        using var runCts = new CancellationTokenSource();

        var options = new HarnessDiscoveryOptions
        {
            WslDiscoveryEnabled = false,
            UtcNow = () => now,
            DelayAsync = (delay, ct) =>
            {
                recordedDelays.Add(delay);
                runCts.Cancel();
                return Task.FromCanceled(ct.IsCancellationRequested ? ct : runCts.Token);
            }
        };
        Expect(
            options.InitialDelay == TimeSpan.FromSeconds(3),
            "HarnessDiscoveryOptions.InitialDelay must default to 3 seconds.");

        await using var service = new HarnessDiscoveryService(throwingStore, [collector1, collector2], options);

        // Warm JIT then measure budget (< 20ms).
        var firstCycle = await service.RefreshAsync();
        Expect(
            firstCycle.ProbedCount == 2
            && firstCycle.CollectedCount == 0
            && firstCycle.InstalledSlotCount == 0
            && firstCycle.ActiveSlotCount == 0
            && firstCycle.EventsRead == 0
            && firstCycle.EventsInserted == 0
            && firstCycle.RegistryWrites == 0
            && throwingStore.TotalCalls == 0
            && collector1.CollectCount == 0
            && collector2.CollectCount == 0
            && service.CurrentStatuses.Count == 0,
            "All-absent discovery cycle must be probe-first with zero store writes and empty CurrentStatuses.");

        var budgetWatch = Stopwatch.StartNew();
        var secondCycle = await service.RefreshAsync(forceProbe: true);
        budgetWatch.Stop();
        Expect(
            secondCycle.ProbedCount == 2
            && secondCycle.CollectedCount == 0
            && throwingStore.TotalCalls == 0
            && budgetWatch.Elapsed < TimeSpan.FromMilliseconds(20),
            $"Absent discovery probe budget exceeded: {budgetWatch.Elapsed.TotalMilliseconds:F2}ms.");

        // RunAsync honors 3s InitialDelay and exits cleanly without throwing on cancellation.
        await service.RunAsync(runCts.Token);
        Expect(
            recordedDelays.Count == 1 && recordedDelays[0] == TimeSpan.FromSeconds(3),
            "RunAsync must pass the default 3-second InitialDelay before the first discovery pass.");

        // DisabledHarnesses skips ProbeAsync completely and performs 0 store calls.
        var disabledCollector = new FakeHarnessCollector(HarnessIds.Cursor, "Cursor", HarnessSourceTier.WrapperHarnessTurn)
        {
            NextProbeState = HarnessInstallState.Active
        };
        await using var disabledService = new HarnessDiscoveryService(
            throwingStore,
            [disabledCollector],
            new HarnessDiscoveryOptions
            {
                WslDiscoveryEnabled = false,
                DisabledHarnesses = new HashSet<string>(StringComparer.Ordinal) { HarnessIds.Cursor },
                UtcNow = () => now
            });
        var disabledCycle = await disabledService.RefreshAsync();
        Expect(
            disabledCycle.ProbedCount == 0
            && disabledCycle.CollectedCount == 0
            && disabledCycle.RegistryWrites == 0
            && disabledCollector.ProbeCount == 0
            && disabledCollector.CollectCount == 0
            && throwingStore.TotalCalls == 0,
            "Disabled harness must never be probed, collected, or written to the store.");

        // Faulting collector cannot crash RefreshAsync or break healthy siblings.
        var recordingStore = new RecordingHarnessUsageStore();
        var throwingCollect = new FakeHarnessCollector(HarnessIds.Cline, "Cline", HarnessSourceTier.WrapperHarnessTurn)
        {
            NextProbeState = HarnessInstallState.Active,
            ThrowOnCollect = true
        };
        var throwingProbe = new FakeHarnessCollector(HarnessIds.Goose, "Goose", HarnessSourceTier.WrapperHarnessTurn)
        {
            ThrowOnProbe = true
        };
        var healthy = new FakeHarnessCollector(HarnessIds.Aider, "Aider", HarnessSourceTier.FallbackEstimate)
        {
            NextProbeState = HarnessInstallState.InstalledIdle,
            NextCollectEventsRead = 1,
            NextCollectEventsInserted = 1
        };

        await using var faultService = new HarnessDiscoveryService(
            recordingStore,
            [throwingCollect, throwingProbe, healthy],
            new HarnessDiscoveryOptions
            {
                WslDiscoveryEnabled = false,
                UtcNow = () => now
            });
        var faultCycle = await faultService.RefreshAsync();
        Expect(
            faultCycle.ProbedCount == 3
            && faultCycle.CollectedCount == 2
            && faultCycle.EventsInserted == 1
            && faultService.CurrentStatuses.Single(s => s.HarnessId == HarnessIds.Cline) is { InstallState: HarnessInstallState.Unavailable, LastErrorCode: "collect_failed" }
            && faultService.CurrentStatuses.Single(s => s.HarnessId == HarnessIds.Goose) is { InstallState: HarnessInstallState.Unavailable, LastErrorCode: "probe_failed" }
            && faultService.CurrentStatuses.Single(s => s.HarnessId == HarnessIds.Aider).InstallState == HarnessInstallState.InstalledIdle,
            "Faulting probe/collect must degrade only the failing slot to Unavailable without crashing siblings.");
    }

    private static async Task DiscoveryTransitionsAndDisposeAsync()
    {
        var now = DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);
        var store = new RecordingHarnessUsageStore();
        var collector = new FakeHarnessCollector(HarnessIds.OpenCode, "OpenCode", HarnessSourceTier.NativeResponseLedger)
        {
            NextProbeState = HarnessInstallState.NotInstalled,
            RootLocatorHash = HarnessFingerprints.HashLocator("opencode-test-root")
        };

        var service = new HarnessDiscoveryService(
            store,
            [collector],
            new HarnessDiscoveryOptions
            {
                WslDiscoveryEnabled = false,
                UtcNow = () => now
            });

        // 1) Initial NotInstalled -> 0 writes, 10m reprobe interval.
        var c1 = await service.RefreshAsync();
        Expect(
            c1.ProbedCount == 1 && c1.CollectedCount == 0 && c1.RegistryWrites == 0 && store.RegistryUpsertCalls == 0,
            "Initial NotInstalled probe must write nothing.");

        // 5m later (< 10m reprobe interval): skipped.
        now = now.AddMinutes(5);
        collector.NextProbeState = HarnessInstallState.InstalledIdle;
        var cSkip = await service.RefreshAsync();
        Expect(cSkip.ProbedCount == 0 && cSkip.CollectedCount == 0, "NotInstalled reprobe interval (10m) was not respected.");

        // 2) At +10m: transitions NotInstalled -> InstalledIdle, collects with FullScan=true, writes registry once.
        now = now.AddMinutes(5);
        collector.NextProbeActivityAt = now.AddMinutes(-20);
        collector.NextCollectEventsRead = 2;
        collector.NextCollectEventsInserted = 2;
        collector.NextCollectLatestObservedAt = now.AddMinutes(-15);

        var c2 = await service.RefreshAsync();
        Expect(
            c2.ProbedCount == 1
            && c2.CollectedCount == 1
            && c2.InstalledSlotCount == 1
            && c2.ActiveSlotCount == 0
            && c2.EventsRead == 2
            && c2.EventsInserted == 2
            && c2.RegistryWrites == 1
            && store.RegistryUpsertCalls == 1
            && collector.LastFullScan == true
            && service.CurrentStatuses.Count == 1
            && service.CurrentStatuses[0].InstallState == HarnessInstallState.InstalledIdle
            && service.CurrentStatuses[0].DedupRole == HarnessRegistryDefaults.DedupRolePrimary,
            "NotInstalled -> InstalledIdle transition must trigger FullScan collect and a single registry write.");

        // 3) Idle cadence (5m): +2m skipped; +5m empty poll -> 0 store writes.
        now = now.AddMinutes(2);
        var cIdleSkip = await service.RefreshAsync();
        Expect(cIdleSkip.ProbedCount == 0 && cIdleSkip.CollectedCount == 0 && store.RegistryUpsertCalls == 1,
            "InstalledIdle poll must wait 5 minutes.");

        now = now.AddMinutes(3);
        collector.NextCollectEventsRead = 0;
        collector.NextCollectEventsInserted = 0;
        collector.NextCollectLatestObservedAt = null;
        var cIdleEmpty = await service.RefreshAsync();
        Expect(
            cIdleEmpty.ProbedCount == 1
            && cIdleEmpty.CollectedCount == 1
            && collector.LastFullScan == false
            && cIdleEmpty.RegistryWrites == 0
            && store.RegistryUpsertCalls == 1,
            "Unchanged empty InstalledIdle poll must incur 0 registry store writes.");

        // 4) Transitions to Active -> 30s cadence.
        now = now.AddMinutes(5);
        collector.NextProbeState = HarnessInstallState.Active;
        collector.NextProbeActivityAt = now;
        var cActive = await service.RefreshAsync();
        Expect(
            cActive.ActiveSlotCount == 1
            && cActive.RegistryWrites == 1
            && store.RegistryUpsertCalls == 2
            && service.CurrentStatuses[0].InstallState == HarnessInstallState.Active,
            "Transition to Active must update registry and CurrentStatuses.");

        now = now.AddSeconds(15);
        var cActiveSkip = await service.RefreshAsync();
        Expect(cActiveSkip.ProbedCount == 0 && cActiveSkip.CollectedCount == 0,
            "Active cadence must wait 30 seconds.");

        now = now.AddSeconds(15);
        var cActiveDue = await service.RefreshAsync();
        Expect(cActiveDue.ProbedCount == 1 && cActiveDue.CollectedCount == 1 && cActiveDue.RegistryWrites == 0,
            "Active slot must re-collect at 30s and avoid redundant registry writes when unchanged.");

        // 5) unsupported_schema degrades slot to Unavailable with 10m retry and subsequent FullScan recovery.
        now = now.AddSeconds(30);
        collector.NextCollectErrorCode = "unsupported_schema";
        var cUnsupported = await service.RefreshAsync();
        Expect(
            cUnsupported.RegistryWrites == 1
            && service.CurrentStatuses.Count == 1
            && service.CurrentStatuses[0].InstallState == HarnessInstallState.Unavailable
            && service.CurrentStatuses[0].LastErrorCode == "unsupported_schema",
            "unsupported_schema must mark the slot Unavailable with LastErrorCode='unsupported_schema'.");

        now = now.AddMinutes(5);
        var cUnavailSkip = await service.RefreshAsync();
        Expect(
            cUnavailSkip.ProbedCount == 0
            && cUnavailSkip.CollectedCount == 0
            && cUnavailSkip.RegistryWrites == 0
            && service.CurrentStatuses.Count == 1
            && service.CurrentStatuses[0].InstallState == HarnessInstallState.Unavailable
            && service.CurrentStatuses[0].LastErrorCode == "unsupported_schema",
            "Unavailable slot must back off for 10 minutes without clearing its error state.");

        now = now.AddMinutes(5);
        collector.NextCollectErrorCode = null;
        var cRecovered = await service.RefreshAsync();
        Expect(
            cRecovered.ProbedCount == 1
            && cRecovered.CollectedCount == 1
            && collector.LastFullScan == true
            && service.CurrentStatuses[0].InstallState == HarnessInstallState.Active
            && service.CurrentStatuses[0].LastErrorCode is null,
            "Recovery after Unavailable must retry at 10m with FullScan=true.");

        // 6) Installed -> NotInstalled clears persisted row once, then returns to zero writes.
        now = now.AddSeconds(30);
        collector.NextProbeState = HarnessInstallState.NotInstalled;
        var cUninstalled = await service.RefreshAsync();
        Expect(
            cUninstalled.RegistryWrites == 1
            && store.LastWrittenEntries[^1].InstallState == HarnessInstallState.NotInstalled
            && service.CurrentStatuses.Count == 0,
            "Transitioning back to NotInstalled must write a single clearing row.");

        now = now.AddMinutes(10);
        var cStillGone = await service.RefreshAsync();
        Expect(
            cStillGone.ProbedCount == 1 && cStillGone.RegistryWrites == 0,
            "Subsequent NotInstalled probes after clearing must emit 0 registry writes.");

        // 7) DisposeAsync enforces bounded 2s timeout even when a collector hangs 10s, without throwing, and is idempotent.
        collector.DisposeDelay = TimeSpan.FromSeconds(10);
        var disposeWatch = Stopwatch.StartNew();
        await service.DisposeAsync();
        disposeWatch.Stop();
        Expect(
            disposeWatch.Elapsed < TimeSpan.FromSeconds(3),
            $"DisposeAsync exceeded 2s bounded budget: {disposeWatch.Elapsed.TotalMilliseconds:F0}ms.");

        // Second DisposeAsync is idempotent and returns immediately.
        var secondDisposeWatch = Stopwatch.StartNew();
        await service.DisposeAsync();
        secondDisposeWatch.Stop();
        Expect(
            secondDisposeWatch.Elapsed < TimeSpan.FromMilliseconds(200),
            "Repeated DisposeAsync must be idempotent and immediate.");
    }

    private static async Task WslSlotTransitionsAsync()
    {
        var now = DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);
        var store = new RecordingHarnessUsageStore();
        var collector = new FakeHarnessCollector(HarnessIds.OpenCode, "OpenCode", HarnessSourceTier.NativeResponseLedger)
        {
            NextProbeState = HarnessInstallState.Active,
            NextWslDistro = "Ubuntu"
        };
        await using var service = new HarnessDiscoveryService(store, [collector],
            new HarnessDiscoveryOptions { WslDiscoveryEnabled = false, UtcNow = () => now });
        await service.RefreshAsync();
        var original = store.LastWrittenEntries.Single();
        Expect(original.InstanceSlot == "wsl:Ubuntu", "Expected a WSL-only installation.");

        now = now.AddMinutes(1);
        collector.NextWslDistro = null;
        collector.NextProbeState = HarnessInstallState.NotInstalled;
        var removed = await service.RefreshAsync(forceProbe: true);
        Expect(removed.RegistryWrites == 1 && service.CurrentStatuses.Count == 0
            && store.LastWrittenEntries[^1] == (original with { InstallState = HarnessInstallState.NotInstalled, LastProbeAt = now })
            && (await service.RefreshAsync(forceProbe: true)).RegistryWrites == 0,
            "A Windows-shaped miss must retire the original WSL registration exactly once.");

        collector.NextWslDistro = "Ubuntu";
        collector.NextProbeState = HarnessInstallState.Active;
        collector.NextProbeActivityAt = now;
        await service.RefreshAsync(forceProbe: true);
        var calls = store.RegistryUpsertCalls;
        collector.NextWslDistro = null;
        collector.NextProbeActivityAt = null;
        var switched = await service.RefreshAsync(forceProbe: true);
        Expect(switched.RegistryWrites == 2 && store.RegistryUpsertCalls == calls + 1
            && store.LastWrittenEntries[^2] is { InstanceSlot: "wsl:Ubuntu", InstallState: HarnessInstallState.NotInstalled }
            && store.LastWrittenEntries[^1] is { InstanceSlot: "windows", InstallState: HarnessInstallState.Active, LastActivityAt: null }
            && service.CurrentStatuses.Single().InstanceSlot == "windows"
            && (await service.RefreshAsync(forceProbe: true)).RegistryWrites == 0,
            "A slot switch must clear WSL and register Windows in one batch without repeating either write.");
    }

    private static async Task RestoreRegistryAfterRestartAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-r48-restart-");
        var path = Path.Combine(root.FullName, "tokenscope.db");
        var store = new HarnessUsageStore(path);
        var now = DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);
        var options = new HarnessDiscoveryOptions { WslDiscoveryEnabled = false, UtcNow = () => now };
        static FakeHarnessCollector Cursor() => new(HarnessIds.Cursor, "Cursor", HarnessSourceTier.WrapperHarnessTurn);
        try
        {
            await using (var fresh = new HarnessDiscoveryService(store, [Cursor()], options))
            {
                Expect((await fresh.RefreshAsync()).RegistryWrites == 0 && !File.Exists(path),
                    "First-run absence must not create a database.");
            }

            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "CREATE TABLE fixture_only (id INTEGER);";
                command.ExecuteNonQuery();
            }
            var before = File.ReadAllBytes(path);
            var installed = Cursor();
            await using (var first = new HarnessDiscoveryService(store, [installed], options))
            {
                Expect((await first.RefreshAsync()).RegistryWrites == 0 && before.SequenceEqual(File.ReadAllBytes(path)),
                    "An existing telemetry database without harness history must not acquire sidecar tables.");
                installed.NextProbeState = HarnessInstallState.Active;
                Expect((await first.RefreshAsync(forceProbe: true)).RegistryWrites == 1,
                    "The first process must register the active Windows slot.");
            }

            // Reproduce a stale WSL key left by a previous release and an independent OTLP source.
            var windows = (await store.GetRegistryEntriesAsync()).Single();
            await store.UpsertRegistryEntriesAsync([
                windows with { InstanceSlot = "wsl:Ubuntu", DiscoveryKind = HarnessDiscoveryKind.WslProbe,
                    PlatformEnv = HarnessPlatformEnvs.Wsl, WslDistro = "Ubuntu", LastErrorCode = "io_error" },
                HarnessRegistryDefaults.CreateOtlpAutoRegistryEntry(HarnessIds.Cursor, now)
            ]);
            store.ClearIdleConnectionPool();
            now = now.AddHours(1);
            var reopened = new HarnessUsageStore(path);
            await using var second = new HarnessDiscoveryService(reopened, [Cursor()], options);
            var removed = await second.RefreshAsync();
            var all = await reopened.GetRegistryEntriesAsync(includeNotInstalled: true);
            Expect(removed is { RegistryWrites: 2, CollectedCount: 0 } && second.CurrentStatuses.Count == 0
                && all.Count == 3 && all.Count(e => (e.InstanceSlot is "windows" or "wsl:Ubuntu")
                    && e.InstallState == HarnessInstallState.NotInstalled && e.LastProbeAt == now && e.LastErrorCode is null) == 2
                && (await reopened.GetRegistryEntriesAsync()).Single() is { InstanceSlot: "otlp", InstallState: HarnessInstallState.Active }
                && (await second.RefreshAsync(forceProbe: true)).RegistryWrites == 0,
                "Restart after uninstall must retire every old local key once and leave OTLP active.");

            await reopened.UpsertRegistryEntryAsync(windows with { LastActivityAt = now });
            var disabled = Cursor();
            await using var disabledService = new HarnessDiscoveryService(reopened, [disabled], new HarnessDiscoveryOptions
            {
                WslDiscoveryEnabled = false,
                DisabledHarnesses = new HashSet<string> { HarnessIds.Cursor },
                UtcNow = () => now
            });
            var disabledCycle = await disabledService.RefreshAsync();
            Expect(disabledCycle is { ProbedCount: 0, CollectedCount: 0, RegistryWrites: 1 }
                && disabledService.CurrentStatuses.Single() is { InstanceSlot: "windows", InstallState: HarnessInstallState.Disabled }
                && (await reopened.GetRegistryEntriesAsync()).Single(e => e.InstanceSlot != "otlp").InstallState == HarnessInstallState.Disabled
                && (await disabledService.RefreshAsync()).RegistryWrites == 0,
                "Disabling a previous installation must update its existing slot once without creating a default slot.");
        }
        finally
        {
            store.ClearIdleConnectionPool();
            root.Delete(recursive: true);
        }
    }

    private static GeminiCliCollector SyntheticGemini(string tmp) => new(new GeminiCliCollectorOptions
    {
        TmpRootOverrides = [tmp],
        ReadEnvironmentOverrides = false,
        ColdFileTiering = false,
        CheckpointFlushInterval = TimeSpan.Zero
    });

    private static string GeminiSnapshot(string id, DateTimeOffset timestamp, int input = 10, int total = 12) =>
        JsonSerializer.Serialize(new
        {
            messages = new[] { new { type = "gemini", id, timestamp, tokens = new { input, output = 2, total } } }
        });

    private static string GeminiSnapshotMessages(params (string Id, DateTimeOffset Timestamp, int Input, int Output, int Total)[] items) =>
        JsonSerializer.Serialize(new
        {
            messages = items.Select(static item => new
            {
                type = "gemini",
                id = item.Id,
                timestamp = item.Timestamp,
                tokens = new { input = item.Input, output = item.Output, total = item.Total }
            }).ToArray()
        });

    private static async Task Tier1CoverageAndFallbackAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-r48-coverage-");
        var store = new HarnessUsageStore(Path.Combine(root.FullName, "usage.db"));
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        try
        {
            var tmp = Path.Combine(root.FullName, "tmp");
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(tmp, "project", "chats")).FullName, "session-test.json");
            Directory.SetLastWriteTimeUtc(tmp, now.UtcDateTime);
            await store.UpsertRegistryEntryAsync(new HarnessRegistryEntry(
                HarnessIds.GeminiCli, "windows", "Gemini CLI", HarnessSourceTier.NativeResponseLedger,
                HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active, HarnessPlatformEnvs.Windows,
                null, HarnessFingerprints.HashLocator(tmp), now, now));

            await using (var disabled = new HarnessDiscoveryService(store, [SyntheticGemini(tmp)],
                new HarnessDiscoveryOptions { Enabled = false, WslDiscoveryEnabled = false, UtcNow = () => now }))
            {
                await disabled.RunAsync();
                Expect(disabled.CurrentDedupContext == HarnessDedupContext.Empty && !disabled.HasCompletedInitialDiscovery,
                    "Disabled discovery must ignore persisted active T1 registrations.");
            }

            await using var service = new HarnessDiscoveryService(store, [SyntheticGemini(tmp)],
                new HarnessDiscoveryOptions { WslDiscoveryEnabled = false, UtcNow = () => now });
            Expect(service.CurrentDedupContext == HarnessDedupContext.Empty && !service.HasCompletedInitialDiscovery,
                "Prior active registrations cannot supply coverage before discovery.");
            var empty = await service.RefreshAsync();
            Expect(empty is { CollectedCount: 1, EventsRead: 0 } && service.CurrentDedupContext == HarnessDedupContext.Empty,
                "A recently touched empty root and a restored last activity are not response evidence.");

            File.WriteAllText(path, """{"messages":[""");
            await service.RefreshAsync(forceProbe: true);
            Expect(service.CurrentStatuses.Single() is { InstallState: HarnessInstallState.Unavailable, LastErrorCode: "invalid_json" }
                && service.CurrentDedupContext == HarnessDedupContext.Empty,
                "A torn Gemini snapshot must leave loopback fallback enabled.");

            var fallback = new HarnessUsageEvent
            {
                EventKey = "otlp:gemini:fallback", HarnessId = HarnessIds.GeminiCli,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi, PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                BillingProviderId = BillingProviderIds.Google, SessionId = "otel-session", ResponseId = "resp-one",
                ObservedAt = now, FreshInputTokens = 10, OutputTokens = 2
            };
            var write = await store.UpsertUsageEventsAsync([fallback], service.CurrentDedupContext);
            Expect(write.ActiveCount == 1 && (await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 12,
                "The sole OTLP response must count while Gemini cannot read its snapshot.");

            File.WriteAllText(path, GeminiSnapshot("resp-one", now));
            Directory.SetLastWriteTimeUtc(tmp, now.AddHours(-1).UtcDateTime);
            var recovered = await service.RefreshAsync(forceProbe: true);
            var healthy = service.CurrentDedupContext;
            Expect(recovered is { EventsRead: 1, ActiveSlotCount: 1 }
                && healthy.ActiveTier1ByPlatform is { Count: 1 }
                && healthy.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.Windows)
                && !healthy.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.OtlpLoopback)
                && healthy.IsTier1ActiveFor(fallback)
                && !healthy.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.Wsl)
                && !healthy.IsTier1ActiveFor(HarnessIds.OpenCode, HarnessPlatformEnvs.Windows)
                && (await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 12,
                "Recent exact responses in an idle directory must cover only their own platform and replace matching fallback once.");
            var corroboration = await store.UpsertUsageEventsAsync([
                fallback with
                {
                    EventKey = "otlp:gemini:other", SessionId = "session-test", ResponseId = "resp-other",
                    ObservedAt = now.AddSeconds(3), FreshInputTokens = 20
                },
                fallback with
                {
                    EventKey = "otlp:gemini:win-explicit", PlatformEnv = HarnessPlatformEnvs.Windows,
                    SessionId = "win-other-session", ResponseId = "resp-win-other",
                    ObservedAt = now.AddSeconds(4), FreshInputTokens = 14
                }
            ], healthy);
            Expect(corroboration.CorroborationOnlyCount == 2 && (await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 12,
                "A confirmed healthy ledger must gate same-session loopback and explicit same-platform T2.");

            now = now.AddSeconds(15);
            Expect((await service.RefreshAsync()).CollectedCount == 0
                && service.CurrentDedupContext.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.Windows),
                "An early wake must preserve coverage without extending it.");
            now = now.AddSeconds(15);
            Expect(service.CurrentDedupContext == HarnessDedupContext.Empty,
                "Evidence must expire by the next scheduled poll even if the loop stalls.");
            File.WriteAllText(path, GeminiSnapshot("resp-partial", now, total: 99));
            Expect((await service.RefreshAsync()).EventsRead == 1 && service.CurrentDedupContext == HarnessDedupContext.Empty,
                "A partial token snapshot must not certify exact T1 coverage.");
            File.WriteAllText(path, GeminiSnapshot("resp-readable", now)[..^2]
                + """,{"type":"gemini","timestamp":"invalid","tokens":{"input":8}}]}""");
            Expect((await service.RefreshAsync(forceProbe: true)).EventsRead == 1
                && service.CurrentDedupContext == HarnessDedupContext.Empty,
                "An unreadable Gemini response must withhold coverage even if a sibling is exact.");
            File.WriteAllText(path, GeminiSnapshot("resp-stale", now.AddHours(-1)));
            Directory.SetLastWriteTimeUtc(tmp, now.UtcDateTime);
            Expect((await service.RefreshAsync(forceProbe: true)).EventsRead == 1
                && service.CurrentDedupContext == HarnessDedupContext.Empty,
                "Old responses must not qualify solely because their root was touched.");
            File.WriteAllText(path, GeminiSnapshot("resp-latest", now));
            await service.RefreshAsync(forceProbe: true);
            Expect(service.CurrentDedupContext.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.Windows),
                "A new exact response should recover coverage.");
            File.WriteAllText(path, "{");
            await service.RefreshAsync(forceProbe: true);
            Expect(service.CurrentDedupContext == HarnessDedupContext.Empty,
                "A failed forced refresh must revoke still-unexpired coverage.");
        }
        finally
        {
            store.ClearIdleConnectionPool();
            root.Delete(recursive: true);
        }
    }

    private static async Task Tier1PlatformAndReadErrorsAsync()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var exact = new HarnessUsageEvent
        {
            EventKey = "windows:exact", HarnessId = HarnessIds.OpenCode,
            HarnessSourceTier = HarnessSourceTier.NativeResponseLedger, PlatformEnv = HarnessPlatformEnvs.Windows,
            BillingProviderId = BillingProviderIds.Google, SessionId = "local", ObservedAt = now, FreshInputTokens = 10
        };
        var collector = new FakeHarnessCollector(HarnessIds.OpenCode, "OpenCode", HarnessSourceTier.NativeResponseLedger)
        {
            NextProbeState = HarnessInstallState.Active,
            NextBatch =
            [
                exact with { EventKey = "windows:partial", Exactness = HarnessExactness.Partial },
                exact,
                exact with { EventKey = "wsl:exact", PlatformEnv = HarnessPlatformEnvs.Wsl,
                    HarnessId = HarnessIds.T3Code, InnerHarnessId = HarnessIds.OpenCode }
            ]
        };
        await using var service = new HarnessDiscoveryService(new RecordingHarnessUsageStore(), [collector],
            new HarnessDiscoveryOptions { WslDiscoveryEnabled = false, UtcNow = () => now });
        await service.RefreshAsync();
        var context = service.CurrentDedupContext;
        Expect(context.ActiveTier1ByPlatform is { Count: 1 }
            && context.IsTier1ActiveFor(HarnessIds.OpenCode, HarnessPlatformEnvs.Wsl)
            && !context.IsTier1ActiveFor(HarnessIds.OpenCode, HarnessPlatformEnvs.Windows)
            && !context.IsTier1ActiveFor(HarnessIds.T3Code, HarnessPlatformEnvs.Wsl),
            "A Windows probe cannot claim mixed partial usage or misattribute the wrapped WSL response.");

        collector.NextBatch = [exact];
        foreach (var error in new[] { "signature_unstable", "sqlite_read_failed", "io_error", "access_denied" })
        {
            collector.NextCollectErrorCode = error;
            var cycle = await service.RefreshAsync(forceProbe: true);
            var status = service.CurrentStatuses.Single();
            Expect(cycle.EventsRead == 1 && status.InstallState == HarnessInstallState.Unavailable
                && status.LastErrorCode == error && service.CurrentDedupContext == HarnessDedupContext.Empty,
                $"A readable sibling cannot certify coverage after {error}.");
        }
        collector.NextCollectErrorCode = null;
        await service.RefreshAsync(forceProbe: true);
        Expect(collector.LastFullScan == true && service.CurrentDedupContext.IsTier1ActiveFor(HarnessIds.OpenCode, HarnessPlatformEnvs.Windows),
            "A successful full scan should restore only the newly verified platform.");
        await service.DisposeAsync();
        Expect(service.CurrentDedupContext == HarnessDedupContext.Empty, "Disposed discovery cannot suppress OTLP.");
    }

    private static async Task MixedPlatformLoopbackReplayLateAndTakeoverAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-r48-mixed-coverage-");
        var replayStore = new HarnessUsageStore(Path.Combine(root.FullName, "replay.db"));
        var lateStore = new HarnessUsageStore(Path.Combine(root.FullName, "late.db"));
        var l3Store = new HarnessUsageStore(Path.Combine(root.FullName, "l3.db"));
        try
        {
            // 1) Replay after WSL becomes healthy (12 + 22 = 34), same-source positive gating, and L1 takeover.
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var replayWinTmp = Directory.CreateDirectory(Path.Combine(root.FullName, "replay-win")).FullName;
            var replayWslTmp = Directory.CreateDirectory(Path.Combine(root.FullName, "replay-wsl")).FullName;
            var replayWinChats = Directory.CreateDirectory(Path.Combine(replayWinTmp, "project", "chats")).FullName;
            var replayWslChats = Directory.CreateDirectory(Path.Combine(replayWslTmp, "project", "chats")).FullName;

            await using (var service = new HarnessDiscoveryService(
                replayStore,
                [new MixedPlatformGeminiCollector(replayWinTmp, replayWslTmp)],
                new HarnessDiscoveryOptions { WslDiscoveryEnabled = false, UtcNow = () => now }))
            {
                var emptyCycle = await service.RefreshAsync();
                Expect(emptyCycle is { CollectedCount: 1, EventsRead: 0 } && service.CurrentDedupContext == HarnessDedupContext.Empty,
                    "Empty Windows and WSL Gemini roots must leave discovery coverage empty.");

                var winR1 = new HarnessUsageEvent
                {
                    EventKey = "otlp:win:r1",
                    HarnessId = HarnessIds.GeminiCli,
                    HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                    PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                    BillingProviderId = BillingProviderIds.Google,
                    SessionId = "session-win",
                    ResponseId = "R1",
                    ObservedAt = now,
                    FreshInputTokens = 10,
                    OutputTokens = 2
                };
                var initialFallback = await replayStore.UpsertUsageEventsAsync([winR1], service.CurrentDedupContext);
                var afterFallback = await replayStore.GetUsageOverviewAsync();
                Expect(initialFallback is { ActiveCount: 1, CorroborationOnlyCount: 0 }
                    && afterFallback is { ActiveEventCount: 1, IsExactConserved: true }
                    && afterFallback.GlobalExactTokens.TotalTokens == 12
                    && await replayStore.GetEventByKeyAsync("otlp:win:r1") is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null },
                    "Windows loopback fallback R1 must be active (12) while Windows Gemini root is empty.");

                var wslSessionFile = Path.Combine(replayWslChats, "session-wsl.json");
                File.WriteAllText(wslSessionFile, GeminiSnapshot("R2", now, input: 20, total: 22));
                var wslCycle = await service.RefreshAsync(forceProbe: true);
                var wslCtx = service.CurrentDedupContext;
                var afterWsl = await replayStore.GetUsageOverviewAsync();
                Expect(wslCycle is { EventsRead: 1, EventsInserted: 1 }
                    && wslCtx.ActiveTier1ByPlatform is { Count: 1 }
                    && wslCtx.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.Wsl)
                    && !wslCtx.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.Windows)
                    && !wslCtx.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.OtlpLoopback)
                    && !wslCtx.IsTier1ActiveFor(winR1)
                    && afterWsl is { ActiveEventCount: 2, IsExactConserved: true }
                    && afterWsl.GlobalExactTokens.TotalTokens == 34
                    && await replayStore.GetEventByKeyAsync("otlp:win:r1") is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null }
                    && await replayStore.GetEventByKeyAsync("gemini_cli:wsl:Ubuntu:session-wsl:R2") is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null, TotalTokens: 22 },
                    "Active WSL session R2 must add 22 (total 34) and prove coverage only for WSL.");

                var replayWrite = await replayStore.UpsertUsageEventsAsync([winR1], wslCtx);
                var afterReplay = await replayStore.GetUsageOverviewAsync();
                Expect(replayWrite is { ActiveCount: 1, CorroborationOnlyCount: 0, UpdatedCount: 0 }
                    && afterReplay is { ActiveEventCount: 2, IsExactConserved: true }
                    && afterReplay.GlobalExactTokens.TotalTokens == 34
                    && await replayStore.GetEventByKeyAsync("otlp:win:r1") is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null }
                    && await replayStore.GetEventByKeyAsync("gemini_cli:wsl:Ubuntu:session-wsl:R2") is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null },
                    "Replaying Windows fallback R1 while WSL coverage is active must keep 12 + 22 = 34.");

                // Positive same-source coverage checks under active WSL discovery:
                // same session on loopback, explicit WSL platform, and matching call identity (metric + span).
                var wslSameSession = winR1 with
                {
                    EventKey = "otlp:wsl:r3",
                    SessionId = "SESSION-WSL",
                    ResponseId = "R3",
                    ObservedAt = now.AddSeconds(3),
                    FreshInputTokens = 13,
                    OutputTokens = 2
                };
                var wslExplicitPlatform = winR1 with
                {
                    EventKey = "otlp:wsl:explicit",
                    PlatformEnv = HarnessPlatformEnvs.Wsl,
                    SessionId = "session-wsl-other",
                    ResponseId = "R4",
                    ObservedAt = now.AddSeconds(3),
                    FreshInputTokens = 16,
                    OutputTokens = 2
                };
                var wslMetricR2 = winR1 with
                {
                    EventKey = "otlp:wsl:r2-metric",
                    SessionId = "otel-opaque",
                    ResponseId = null,
                    MetricResponseId = "R2",
                    FreshInputTokens = 20,
                    OutputTokens = 0
                };
                var wslSpanR2 = winR1 with
                {
                    EventKey = "otlp:wsl:r2-span",
                    SessionId = "otel-opaque",
                    ResponseId = "R2",
                    FreshInputTokens = 20,
                    OutputTokens = 2
                };
                Expect(wslCtx.IsTier1ActiveFor(wslSameSession)
                    && wslCtx.IsTier1ActiveFor(wslExplicitPlatform)
                    && wslCtx.IsTier1ActiveFor(wslMetricR2)
                    && wslCtx.IsTier1ActiveFor(wslSpanR2),
                    "Healthy WSL discovery must cover same-session loopback, explicit WSL, and matching R2 call identities.");

                var positiveWrite = await replayStore.UpsertUsageEventsAsync(
                    [wslSameSession, wslExplicitPlatform, wslMetricR2, wslSpanR2], wslCtx);
                var afterPositive = await replayStore.GetUsageOverviewAsync();
                Expect(positiveWrite is { ActiveCount: 0, CorroborationOnlyCount: 3, SupersededCount: 1 }
                    && afterPositive is { ActiveEventCount: 2, IsExactConserved: true }
                    && afterPositive.GlobalExactTokens.TotalTokens == 34
                    && await replayStore.GetEventByKeyAsync("otlp:wsl:r3") is { SupersedeState: HarnessSupersedeState.CorroborationOnly, SupersededByKey: null }
                    && await replayStore.GetEventByKeyAsync("otlp:wsl:explicit") is { SupersedeState: HarnessSupersedeState.CorroborationOnly, SupersededByKey: null }
                    && await replayStore.GetEventByKeyAsync("otlp:wsl:r2-metric") is { SupersedeState: HarnessSupersedeState.CorroborationOnly, SupersededByKey: null }
                    && await replayStore.GetEventByKeyAsync("otlp:wsl:r2-span") is { SupersedeState: HarnessSupersedeState.SupersededByHigherTier, SupersededByKey: "gemini_cli:wsl:Ubuntu:session-wsl:R2" },
                    "Same-source WSL OTLP must be gated or superseded without altering 34.");

                // Matching takeover: Windows T1 recovers R1, and WSL T1 later collects R3.
                now = now.AddSeconds(3);
                File.WriteAllText(Path.Combine(replayWinChats, "session-win.json"), GeminiSnapshot("R1", now));
                var winTakeover = await service.RefreshAsync(forceProbe: true);
                var afterWinTakeover = await replayStore.GetUsageOverviewAsync();
                Expect(winTakeover is { EventsRead: 1, EventsInserted: 1 }
                    && service.CurrentDedupContext.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.Windows)
                    && !service.CurrentDedupContext.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.Wsl)
                    && afterWinTakeover is { ActiveEventCount: 2, IsExactConserved: true }
                    && afterWinTakeover.GlobalExactTokens.TotalTokens == 34
                    && await replayStore.GetEventByKeyAsync("otlp:win:r1") is { SupersedeState: HarnessSupersedeState.SupersededByHigherTier, SupersededByKey: "gemini_cli:windows:session-win:R1" }
                    && await replayStore.GetEventByKeyAsync("gemini_cli:windows:session-win:R1") is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null, TotalTokens: 12 }
                    && await replayStore.GetEventByKeyAsync("gemini_cli:wsl:Ubuntu:session-wsl:R2") is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null, TotalTokens: 22 },
                    "Matching Windows T1 R1 must supersede earlier Windows fallback while keeping total 34.");

                await replayStore.UpsertUsageEventsAsync([winR1], service.CurrentDedupContext);
                await replayStore.UpsertUsageEventsAsync([winR1], HarnessDedupContext.Empty);
                var afterPostTakeoverReplay = await replayStore.GetUsageOverviewAsync();
                Expect(afterPostTakeoverReplay is { ActiveEventCount: 2, IsExactConserved: true }
                    && afterPostTakeoverReplay.GlobalExactTokens.TotalTokens == 34
                    && await replayStore.GetEventByKeyAsync("otlp:win:r1") is { SupersedeState: HarnessSupersedeState.SupersededByHigherTier, SupersededByKey: "gemini_cli:windows:session-win:R1" },
                    "Replaying Windows fallback R1 after takeover must preserve its T1 winner link and total 34.");

                File.WriteAllText(wslSessionFile, GeminiSnapshotMessages(
                    ("R2", now.AddSeconds(-3), 20, 2, 22),
                    ("R3", now, 13, 2, 15)));
                var wslTakeover = await service.RefreshAsync(forceProbe: true);
                var afterWslTakeover = await replayStore.GetUsageOverviewAsync();
                Expect(wslTakeover.EventsInserted == 1
                    && afterWslTakeover is { ActiveEventCount: 3, IsExactConserved: true }
                    && afterWslTakeover.GlobalExactTokens.TotalTokens == 49
                    && await replayStore.GetEventByKeyAsync("otlp:wsl:r3") is { SupersedeState: HarnessSupersedeState.SupersededByHigherTier, SupersededByKey: "gemini_cli:wsl:Ubuntu:session-wsl:R3" }
                    && await replayStore.GetEventByKeyAsync("gemini_cli:wsl:Ubuntu:session-wsl:R3") is { SupersedeState: HarnessSupersedeState.Active, TotalTokens: 15 },
                    "Appended WSL T1 R3 must supersede earlier corroboration-only OTLP R3 cleanly (34 + 15 = 49).");
            }

            // 2) Late arrival of Windows R1 AFTER WSL R2 is already active (22 + 12 = 34), then Windows takeover.
            var lateNow = new DateTimeOffset(2026, 12, 20, 12, 10, 0, TimeSpan.Zero);
            var lateWinTmp = Directory.CreateDirectory(Path.Combine(root.FullName, "late-win")).FullName;
            var lateWslTmp = Directory.CreateDirectory(Path.Combine(root.FullName, "late-wsl")).FullName;
            var lateWinChats = Directory.CreateDirectory(Path.Combine(lateWinTmp, "project", "chats")).FullName;
            var lateWslChats = Directory.CreateDirectory(Path.Combine(lateWslTmp, "project", "chats")).FullName;
            File.WriteAllText(Path.Combine(lateWslChats, "session-wsl.json"), GeminiSnapshot("R2", lateNow, input: 20, total: 22));

            await using (var service = new HarnessDiscoveryService(
                lateStore,
                [new MixedPlatformGeminiCollector(lateWinTmp, lateWslTmp)],
                new HarnessDiscoveryOptions { WslDiscoveryEnabled = false, UtcNow = () => lateNow }))
            {
                await service.RefreshAsync();
                var wslCtx = service.CurrentDedupContext;
                var beforeLate = await lateStore.GetUsageOverviewAsync();
                Expect(wslCtx.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.Wsl)
                    && !wslCtx.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.Windows)
                    && !wslCtx.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.OtlpLoopback)
                    && beforeLate is { ActiveEventCount: 1, IsExactConserved: true }
                    && beforeLate.GlobalExactTokens.TotalTokens == 22,
                    "Initial WSL-only pass must commit 22 and cover only WSL.");

                var lateWinR1 = new HarnessUsageEvent
                {
                    EventKey = "otlp:win:r1-late",
                    HarnessId = HarnessIds.GeminiCli,
                    HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                    PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                    BillingProviderId = BillingProviderIds.Google,
                    SessionId = "session-win-late",
                    ResponseId = "R1",
                    ObservedAt = lateNow,
                    FreshInputTokens = 10,
                    OutputTokens = 2
                };
                var lateWrite = await lateStore.UpsertUsageEventsAsync([lateWinR1], wslCtx);
                var afterLate = await lateStore.GetUsageOverviewAsync();
                Expect(lateWrite is { ActiveCount: 1, CorroborationOnlyCount: 0 }
                    && afterLate is { ActiveEventCount: 2, IsExactConserved: true }
                    && afterLate.GlobalExactTokens.TotalTokens == 34
                    && await lateStore.GetEventByKeyAsync("otlp:win:r1-late") is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null },
                    "Late Windows loopback R1 arriving during active WSL coverage must count as active (22 + 12 = 34).");

                File.WriteAllText(Path.Combine(lateWinChats, "session-win-late.json"), GeminiSnapshot("R1", lateNow));
                var lateTakeover = await service.RefreshAsync(forceProbe: true);
                var afterLateTakeover = await lateStore.GetUsageOverviewAsync();
                Expect(lateTakeover is { EventsRead: 1, EventsInserted: 1 }
                    && afterLateTakeover is { ActiveEventCount: 2, IsExactConserved: true }
                    && afterLateTakeover.GlobalExactTokens.TotalTokens == 34
                    && await lateStore.GetEventByKeyAsync("otlp:win:r1-late") is { SupersedeState: HarnessSupersedeState.SupersededByHigherTier, SupersededByKey: "gemini_cli:windows:session-win-late:R1" }
                    && await lateStore.GetEventByKeyAsync("gemini_cli:windows:session-win-late:R1") is { SupersedeState: HarnessSupersedeState.Active, TotalTokens: 12 },
                    "Later Windows T1 R1 must take over the late Windows loopback event and keep total 34.");
            }

            // 3) No-ResponseId L3 takeover, partial-platform session isolation, subagent lineage, and legacy manual contexts.
            var l3Now = new DateTimeOffset(2026, 12, 20, 12, 20, 0, TimeSpan.Zero);
            var openCode = new FakeHarnessCollector(HarnessIds.OpenCode, "OpenCode", HarnessSourceTier.NativeResponseLedger)
            {
                NextProbeState = HarnessInstallState.Active,
                NextBatch =
                [
                    new HarnessUsageEvent
                    {
                        EventKey = "oc:win:partial",
                        HarnessId = HarnessIds.OpenCode,
                        HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                        PlatformEnv = HarnessPlatformEnvs.Windows,
                        BillingProviderId = BillingProviderIds.OpenAi,
                        SessionId = "session-win-partial",
                        TurnId = "t-partial",
                        ObservedAt = l3Now,
                        ModelRaw = "gpt-5",
                        FreshInputTokens = 5,
                        Exactness = HarnessExactness.Partial
                    },
                    new HarnessUsageEvent
                    {
                        EventKey = "oc:wsl:r2",
                        HarnessId = HarnessIds.OpenCode,
                        HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                        PlatformEnv = HarnessPlatformEnvs.Wsl,
                        BillingProviderId = BillingProviderIds.OpenAi,
                        SessionId = "session-wsl-oc",
                        TurnId = "t-wsl",
                        ObservedAt = l3Now,
                        ModelRaw = "gpt-5",
                        FreshInputTokens = 20,
                        OutputTokens = 2
                    }
                ]
            };
            await using (var service = new HarnessDiscoveryService(
                l3Store,
                [openCode],
                new HarnessDiscoveryOptions { WslDiscoveryEnabled = false, UtcNow = () => l3Now }))
            {
                await service.RefreshAsync();
                var wslCtx = service.CurrentDedupContext;
                var winPartialLoopback = new HarnessUsageEvent
                {
                    EventKey = "otlp:win:partial-check",
                    HarnessId = HarnessIds.OpenCode,
                    HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                    PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                    BillingProviderId = BillingProviderIds.OpenAi,
                    SessionId = "session-win-partial",
                    ObservedAt = l3Now,
                    ModelRaw = "gpt-5",
                    FreshInputTokens = 5
                };
                var wslSubagentLoopback = new HarnessUsageEvent
                {
                    EventKey = "otlp:wsl:oc-sub",
                    HarnessId = HarnessIds.OpenCode,
                    HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                    PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                    BillingProviderId = BillingProviderIds.OpenAi,
                    SessionId = "session-wsl-sub",
                    ParentSessionId = "session-wsl-oc",
                    ObservedAt = l3Now,
                    ModelRaw = "gpt-5",
                    FreshInputTokens = 9,
                    OutputTokens = 1
                };
                Expect(wslCtx.IsTier1ActiveFor(HarnessIds.OpenCode, HarnessPlatformEnvs.Wsl)
                    && !wslCtx.IsTier1ActiveFor(HarnessIds.OpenCode, HarnessPlatformEnvs.Windows)
                    && !wslCtx.IsTier1ActiveFor(HarnessIds.OpenCode, HarnessPlatformEnvs.OtlpLoopback)
                    && !wslCtx.IsTier1ActiveFor(winPartialLoopback)
                    && wslCtx.IsTier1ActiveFor(wslSubagentLoopback),
                    "An invalidated Windows partial session must not leak into loopback coverage while WSL lineage remains covered.");

                var winOcLate = new HarnessUsageEvent
                {
                    EventKey = "otlp:win:oc",
                    HarnessId = HarnessIds.OpenCode,
                    HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                    PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                    BillingProviderId = BillingProviderIds.OpenAi,
                    SessionId = "session-win-oc",
                    ObservedAt = l3Now,
                    ModelRaw = "gpt-5",
                    FreshInputTokens = 10,
                    OutputTokens = 2
                };
                var lateOcWrite = await l3Store.UpsertUsageEventsAsync([winOcLate, wslSubagentLoopback], wslCtx);
                var replayOcWrite = await l3Store.UpsertUsageEventsAsync([winOcLate], wslCtx);
                var beforeL3Takeover = await l3Store.GetUsageOverviewAsync();
                Expect(lateOcWrite is { ActiveCount: 1, CorroborationOnlyCount: 1 }
                    && replayOcWrite is { ActiveCount: 1, CorroborationOnlyCount: 0, UpdatedCount: 0 }
                    && beforeL3Takeover is { ActiveEventCount: 3, IsExactConserved: true }
                    && beforeL3Takeover.GlobalExactTokens.TotalTokens == 34
                    && beforeL3Takeover.GlobalPartialTokens.TotalTokens == 5
                    && await l3Store.GetEventByKeyAsync("otlp:win:oc") is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null }
                    && await l3Store.GetEventByKeyAsync("otlp:wsl:oc-sub") is { SupersedeState: HarnessSupersedeState.CorroborationOnly, SupersededByKey: null },
                    "Late and replayed Windows OpenCode loopback must remain active (34) while WSL subagent loopback is gated.");

                l3Now = l3Now.AddSeconds(2);
                openCode.NextBatch =
                [
                    new HarnessUsageEvent
                    {
                        EventKey = "oc:win:r1",
                        HarnessId = HarnessIds.OpenCode,
                        HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                        PlatformEnv = HarnessPlatformEnvs.Windows,
                        BillingProviderId = BillingProviderIds.OpenAi,
                        SessionId = "session-win-oc",
                        TurnId = "t-win",
                        ObservedAt = l3Now,
                        ModelRaw = "gpt-5",
                        FreshInputTokens = 10,
                        OutputTokens = 2
                    }
                ];
                await service.RefreshAsync(forceProbe: true);
                await l3Store.UpsertUsageEventsAsync([winOcLate], service.CurrentDedupContext);
                var afterL3Takeover = await l3Store.GetUsageOverviewAsync();
                Expect(afterL3Takeover is { ActiveEventCount: 3, IsExactConserved: true }
                    && afterL3Takeover.GlobalExactTokens.TotalTokens == 34
                    && afterL3Takeover.GlobalPartialTokens.TotalTokens == 5
                    && await l3Store.GetEventByKeyAsync("otlp:win:oc") is { SupersedeState: HarnessSupersedeState.SupersededByHigherTier, SupersededByKey: "oc:win:r1" }
                    && await l3Store.GetEventByKeyAsync("oc:win:r1") is { SupersedeState: HarnessSupersedeState.Active, TotalTokens: 12 },
                    "Matching Windows T1 without ResponseId must supersede the Windows loopback row via L3 tuple and keep exact total 34.");

                // Legacy manual contexts (without discovery-scoped loopback evidence) preserve existing compatibility.
                var manualPlatform = new HarnessDedupContext
                {
                    ActiveTier1ByPlatform = new HashSet<(string HarnessId, string PlatformEnv)>
                    {
                        (HarnessIds.OpenCode, HarnessPlatformEnvs.Wsl)
                    }
                };
                var manualHarness = new HarnessDedupContext
                {
                    ActiveTier1Harnesses = new HashSet<string>(StringComparer.Ordinal)
                    {
                        HarnessIds.OpenCode
                    }
                };
                Expect(manualPlatform.IsTier1ActiveFor(HarnessIds.OpenCode, HarnessPlatformEnvs.OtlpLoopback)
                    && manualPlatform.IsTier1ActiveFor(winOcLate)
                    && !manualPlatform.IsTier1ActiveFor(winOcLate with { PlatformEnv = HarnessPlatformEnvs.Windows })
                    && !manualPlatform.IsTier1ActiveFor(winOcLate with { PlatformEnv = HarnessPlatformEnvs.Remote })
                    && manualHarness.IsTier1ActiveFor(HarnessIds.OpenCode, HarnessPlatformEnvs.OtlpLoopback)
                    && manualHarness.IsTier1ActiveFor(winOcLate)
                    && !manualHarness.IsTier1ActiveFor(winOcLate with { PlatformEnv = HarnessPlatformEnvs.Remote })
                    && !manualHarness.IsTier1ActiveFor(winOcLate with { PlatformEnv = HarnessPlatformEnvs.Container }),
                    "Legacy manual HarnessDedupContext instances must keep existing loopback compatibility.");
            }
        }
        finally
        {
            replayStore.ClearIdleConnectionPool();
            lateStore.ClearIdleConnectionPool();
            l3Store.ClearIdleConnectionPool();
            root.Delete(recursive: true);
        }
    }

    private static async Task RegistryWriteRecoveryAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-r48-registry-retry-");
        var inner = new HarnessUsageStore(Path.Combine(root.FullName, "usage.db"));
        var store = new RecordingHarnessUsageStore { FirstRegistryError = 5, Inner = inner };
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        using var stop = new CancellationTokenSource();
        try
        {
            var tmp = Path.Combine(root.FullName, "tmp");
            var chats = Directory.CreateDirectory(Path.Combine(tmp, "project", "chats")).FullName;
            File.WriteAllText(Path.Combine(chats, "session-first.json"), GeminiSnapshot("resp-first", now));
            Directory.SetLastWriteTimeUtc(tmp, now.UtcDateTime);
            var collector = SyntheticGemini(tmp);
            var step = 0;
            HarnessDiscoveryService? running = null;
            async Task AdvanceAsync(TimeSpan delay, CancellationToken ct)
            {
                var service = running ?? throw new InvalidOperationException();
                ct.ThrowIfCancellationRequested();
                switch (++step)
                {
                    case 1:
                        Expect(delay == TimeSpan.FromSeconds(3) && collector.DirectoryScanCount == 0
                            && service.CurrentDedupContext == HarnessDedupContext.Empty,
                            "The initial delay must not grant native coverage or read sources.");
                        break;
                    case 2:
                        Expect(delay == TimeSpan.FromSeconds(5) && !service.HasCompletedInitialDiscovery
                            && service.CurrentDedupContext == HarnessDedupContext.Empty
                            && store.RegistryUpsertCalls == 1 && store.LastWrittenEntries.Count == 0
                            && (await inner.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 12,
                            "A busy registry must back off without publishing incomplete discovery or losing committed usage.");
                        break;
                    case 3:
                        Expect(delay == TimeSpan.FromSeconds(25) && service.HasCompletedInitialDiscovery
                            && store.RegistryUpsertCalls == 2 && collector.DirectoryScanCount == 1
                            && (await inner.GetRegistryEntriesAsync()).Single().InstallState == HarnessInstallState.Active,
                            "Retry must persist the outstanding registration even when the collector is not due.");
                        File.WriteAllText(Path.Combine(chats, "session-second.json"),
                            GeminiSnapshot("resp-second", now, input: 20, total: 22));
                        break;
                    case 4:
                        var overview = await inner.GetUsageOverviewAsync();
                        Expect(collector.DirectoryScanCount == 2 && store.UsageRowsSubmitted == 2
                            && overview.ActiveEventCount == 2 && overview.GlobalExactTokens.TotalTokens == 34
                            && service.CurrentDedupContext.IsTier1ActiveFor(HarnessIds.GeminiCli, HarnessPlatformEnvs.Windows),
                            "The next automatic poll must collect the second response without replaying the first.");
                        stop.Cancel();
                        return;
                    default:
                        throw new InvalidOperationException("Unexpected wake after cancellation.");
                }
                now += delay;
            }

            await using var discovery = new HarnessDiscoveryService(store, [collector], new HarnessDiscoveryOptions
            {
                WslDiscoveryEnabled = false, UtcNow = () => now, DelayAsync = AdvanceAsync,
                UnavailableRetryInterval = TimeSpan.FromSeconds(5)
            });
            running = discovery;
            await discovery.RunAsync(stop.Token);
            Expect(step == 4 && discovery.CurrentDedupContext == HarnessDedupContext.Empty,
                "Stopping a healthy loop must withdraw its coverage immediately.");
        }
        finally
        {
            inner.ClearIdleConnectionPool();
            root.Delete(recursive: true);
        }
    }

    private static async Task RegistryRetryCancellationAsync()
    {
        var store = new RecordingHarnessUsageStore { FirstRegistryError = 6 };
        var collector = new FakeHarnessCollector(HarnessIds.OpenCode, "OpenCode", HarnessSourceTier.NativeResponseLedger)
        {
            NextProbeState = HarnessInstallState.Active
        };
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var waits = 0;
        await using var service = new HarnessDiscoveryService(store, [collector], new HarnessDiscoveryOptions
        {
            WslDiscoveryEnabled = false, InitialDelay = TimeSpan.Zero, UtcNow = () => now,
            DelayAsync = (delay, ct) =>
            {
                if (++waits == 1)
                {
                    Expect(delay == TimeSpan.FromMinutes(10), "SQLITE_LOCKED must use the configured failure interval.");
                    first.Cancel();
                }
                else second.Cancel();
                return Task.FromCanceled(ct);
            }
        });
        await service.RunAsync(first.Token);
        Expect(waits == 1 && store.RegistryUpsertCalls == 1 && !service.HasCompletedInitialDiscovery,
            "Cancellation during retry backoff must not cause an extra write.");
        await service.RunAsync(second.Token);
        Expect(waits == 2 && store.RegistryUpsertCalls == 2 && store.LastWrittenEntries.Count == 1
            && service.HasCompletedInitialDiscovery && collector.CollectCount == 1,
            "A restarted loop must recover the pending registration without replaying collection.");
    }

    private static async Task<WslLocalHomeResolver> CreateReachableUbuntuResolverAsync()
    {
        var now = DateTimeOffset.Parse("2026-12-20T10:00:00Z", CultureInfo.InvariantCulture);
        var resolver = new WslLocalHomeResolver(
            registrySource: new MutableWslRegistrySource(
            [
                new WslRegistryDistribution("Ubuntu", DefaultUid: 1000, State: 1, IsDefault: true)
            ]),
            reachabilityProbe: (_, _) => ValueTask.FromResult(true),
            homePathResolver: (_, _, _) => ValueTask.FromResult<string?>("dev"),
            utcNow: () => now);
        await resolver.RefreshAsync(now);
        return resolver;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class MutableWslRegistrySource(IReadOnlyList<WslRegistryDistribution> distributions) : IWslRegistrySource
    {
        public IReadOnlyList<WslRegistryDistribution> Distributions { get; set; } = distributions;
        public IReadOnlyList<WslRegistryDistribution> ReadDistributions() => Distributions;
    }

    private sealed class ThrowingWslRegistrySource : IWslRegistrySource
    {
        public IReadOnlyList<WslRegistryDistribution> ReadDistributions() =>
            throw new UnauthorizedAccessException("Simulated Lxss registry denial.");
    }

    private sealed class MixedPlatformGeminiCollector(string windowsTmp, string wslTmp, string wslDistro = "Ubuntu") : IHarnessCollector
    {
        private readonly GeminiCliCollector _windows = SyntheticGemini(windowsTmp);
        private readonly GeminiCliCollector _wsl = SyntheticGemini(wslTmp);

        public string HarnessId => HarnessIds.GeminiCli;
        public string DisplayName => "Gemini CLI";
        public HarnessSourceTier SourceTier => HarnessSourceTier.NativeResponseLedger;
        public bool SupportsWsl => true;

        public async ValueTask<HarnessProbeResult> ProbeAsync(
            HarnessDiscoveryContext context, CancellationToken cancellationToken = default)
        {
            var winProbe = await _windows.ProbeAsync(context, cancellationToken);
            if (winProbe.InstallState != HarnessInstallState.NotInstalled)
                return winProbe;
            var wslProbe = await _wsl.ProbeAsync(context, cancellationToken);
            return wslProbe.InstallState == HarnessInstallState.NotInstalled
                ? wslProbe
                : wslProbe with
                {
                    InstanceSlot = $"wsl:{wslDistro}",
                    DiscoveryKind = HarnessDiscoveryKind.WslProbe,
                    PlatformEnv = HarnessPlatformEnvs.Wsl,
                    WslDistro = wslDistro
                };
        }

        public async Task<HarnessCollectResult> CollectOnceAsync(
            HarnessCollectContext context, CancellationToken cancellationToken = default)
        {
            var win = await _windows.CollectOnceAsync(context, cancellationToken);
            var wslContext = context with { Store = new WslPlatformRewriteStore(context.Store, wslDistro) };
            var wsl = await _wsl.CollectOnceAsync(wslContext, cancellationToken);
            DateTimeOffset? latest = (win.LatestObservedAtUtc, wsl.LatestObservedAtUtc) switch
            {
                (null, var right) => right,
                (var left, null) => left,
                (var left, var right) => left >= right ? left : right
            };
            return new HarnessCollectResult(
                HarnessId: HarnessId,
                InstanceSlot: context.Probe.InstanceSlot,
                EventsRead: win.EventsRead + wsl.EventsRead,
                EventsInserted: win.EventsInserted + wsl.EventsInserted,
                EventsSuperseded: win.EventsSuperseded + wsl.EventsSuperseded,
                EventsCorroborationOnly: win.EventsCorroborationOnly + wsl.EventsCorroborationOnly,
                EventsDuplicate: win.EventsDuplicate + wsl.EventsDuplicate,
                CheckpointsUpdated: win.CheckpointsUpdated + wsl.CheckpointsUpdated,
                LatestObservedAtUtc: latest,
                ErrorCode: win.ErrorCode ?? wsl.ErrorCode);
        }

        public async ValueTask DisposeAsync()
        {
            await _windows.DisposeAsync();
            await _wsl.DisposeAsync();
        }
    }

    private sealed class WslPlatformRewriteStore(IHarnessUsageStore inner, string distro) : IHarnessUsageStore
    {
        private IReadOnlyList<HarnessUsageEvent> Rewrite(IReadOnlyList<HarnessUsageEvent> events) =>
            events.Select(e => e with
            {
                EventKey = e.EventKey.StartsWith("gemini_cli:windows:", StringComparison.Ordinal)
                    ? $"gemini_cli:wsl:{distro}:{e.EventKey["gemini_cli:windows:".Length..]}"
                    : e.EventKey,
                PlatformEnv = HarnessPlatformEnvs.Wsl
            }).ToArray();

        public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) => inner.EnsureSchemaAsync(cancellationToken);
        public Task UpsertRegistryEntryAsync(HarnessRegistryEntry entry, CancellationToken cancellationToken = default) => inner.UpsertRegistryEntryAsync(entry, cancellationToken);
        public Task UpsertRegistryEntriesAsync(IReadOnlyList<HarnessRegistryEntry> entries, CancellationToken cancellationToken = default) => inner.UpsertRegistryEntriesAsync(entries, cancellationToken);
        public Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesAsync(bool includeNotInstalled = false, CancellationToken cancellationToken = default) => inner.GetRegistryEntriesAsync(includeNotInstalled, cancellationToken);
        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, CancellationToken cancellationToken = default) => inner.UpsertUsageEventsAsync(Rewrite(events), cancellationToken);
        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, HarnessDedupContext? dedupContext, CancellationToken cancellationToken = default) => inner.UpsertUsageEventsAsync(Rewrite(events), dedupContext, cancellationToken);
        public Task<int> ReconcileHigherTierEventsAsync(IReadOnlyList<HarnessUsageEvent> higherTierEvents, CancellationToken cancellationToken = default) => inner.ReconcileHigherTierEventsAsync(Rewrite(higherTierEvents), cancellationToken);
        public Task<HarnessCheckpoint?> GetCheckpointAsync(string harnessId, string sourcePath, CancellationToken cancellationToken = default) => inner.GetCheckpointAsync(harnessId, sourcePath, cancellationToken);
        public Task UpsertCheckpointAsync(HarnessCheckpoint checkpoint, CancellationToken cancellationToken = default) => inner.UpsertCheckpointAsync(checkpoint, cancellationToken);
        public Task UpsertCheckpointsAsync(IReadOnlyList<HarnessCheckpoint> checkpoints, CancellationToken cancellationToken = default) => inner.UpsertCheckpointsAsync(checkpoints, cancellationToken);
        public Task<HarnessUsageOverviewSnapshot> GetUsageOverviewAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) => inner.GetUsageOverviewAsync(fromUtc, toUtc, cancellationToken);
        public Task<IReadOnlyList<HarnessUsageBreakdownRow>> GetUsageByHarnessAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) => inner.GetUsageByHarnessAsync(fromUtc, toUtc, cancellationToken);
        public Task<IReadOnlyList<BillingProviderUsageBreakdownRow>> GetUsageByBillingProviderAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) => inner.GetUsageByBillingProviderAsync(fromUtc, toUtc, cancellationToken);
    }

    private sealed class FakeHarnessCollector(
        string harnessId,
        string displayName,
        HarnessSourceTier sourceTier) : IHarnessCollector
    {
        public string HarnessId { get; } = harnessId;
        public string DisplayName { get; } = displayName;
        public HarnessSourceTier SourceTier { get; } = sourceTier;
        public bool SupportsWsl => true;

        public HarnessInstallState NextProbeState { get; set; } = HarnessInstallState.NotInstalled;
        public string? NextWslDistro { get; set; }
        public DateTimeOffset? NextProbeActivityAt { get; set; }
        public string? RootLocatorHash { get; set; }
        public bool ThrowOnProbe { get; set; }
        public bool ThrowOnCollect { get; set; }
        public int NextCollectEventsRead { get; set; }
        public IReadOnlyList<HarnessUsageEvent> NextBatch { get; set; } = [];
        public int NextCollectEventsInserted { get; set; }
        public DateTimeOffset? NextCollectLatestObservedAt { get; set; }
        public string? NextCollectErrorCode { get; set; }
        public TimeSpan DisposeDelay { get; set; } = TimeSpan.Zero;

        public int ProbeCount { get; private set; }
        public int CollectCount { get; private set; }
        public bool? LastFullScan { get; private set; }

        public ValueTask<HarnessProbeResult> ProbeAsync(
            HarnessDiscoveryContext context,
            CancellationToken cancellationToken = default)
        {
            ProbeCount++;
            if (ThrowOnProbe)
            {
                throw new IOException("Simulated probe failure.");
            }

            return ValueTask.FromResult(new HarnessProbeResult(
                HarnessId: HarnessId,
                InstanceSlot: NextWslDistro is null ? "windows" : $"wsl:{NextWslDistro}",
                InstallState: NextProbeState,
                DiscoveryKind: NextWslDistro is null ? HarnessDiscoveryKind.LocalProbe : HarnessDiscoveryKind.WslProbe,
                PlatformEnv: NextWslDistro is null ? HarnessPlatformEnvs.Windows : HarnessPlatformEnvs.Wsl,
                WslDistro: NextWslDistro,
                RootLocatorHash: NextProbeState == HarnessInstallState.NotInstalled ? null : RootLocatorHash,
                ProbedAtUtc: context.NowUtc,
                LastActivityAtUtc: NextProbeState == HarnessInstallState.NotInstalled ? null : NextProbeActivityAt));
        }

        public async Task<HarnessCollectResult> CollectOnceAsync(
            HarnessCollectContext context,
            CancellationToken cancellationToken = default)
        {
            CollectCount++;
            LastFullScan = context.FullScan;
            if (ThrowOnCollect)
            {
                throw new InvalidOperationException("Simulated collect failure.");
            }

            if (NextBatch.Count != 0)
            {
                var written = await context.Store.UpsertUsageEventsAsync(NextBatch, cancellationToken);
                NextCollectEventsRead = NextBatch.Count;
                NextCollectEventsInserted = written.InsertedCount;
                NextCollectLatestObservedAt = NextBatch.Max(static item => item.ObservedAt);
            }
            return new HarnessCollectResult(
                HarnessId: HarnessId,
                InstanceSlot: context.Probe.InstanceSlot,
                EventsRead: NextCollectEventsRead,
                EventsInserted: NextCollectEventsInserted,
                EventsSuperseded: 0,
                EventsCorroborationOnly: 0,
                EventsDuplicate: 0,
                CheckpointsUpdated: 0,
                LatestObservedAtUtc: NextCollectLatestObservedAt,
                ErrorCode: NextCollectErrorCode);
        }

        public async ValueTask DisposeAsync()
        {
            if (DisposeDelay > TimeSpan.Zero)
            {
                await Task.Delay(DisposeDelay);
            }
        }
    }

    private sealed class ThrowingZeroWriteStore : IHarnessUsageStore
    {
        public int TotalCalls { get; private set; }

        private T Fail<T>(string member)
        {
            TotalCalls++;
            throw new InvalidOperationException($"Zero-cost discovery must not invoke IHarnessUsageStore.{member}.");
        }

        public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) => Fail<Task>(nameof(EnsureSchemaAsync));
        public Task UpsertRegistryEntryAsync(HarnessRegistryEntry entry, CancellationToken cancellationToken = default) => Fail<Task>(nameof(UpsertRegistryEntryAsync));
        public Task UpsertRegistryEntriesAsync(IReadOnlyList<HarnessRegistryEntry> entries, CancellationToken cancellationToken = default) => Fail<Task>(nameof(UpsertRegistryEntriesAsync));
        public Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesAsync(bool includeNotInstalled = false, CancellationToken cancellationToken = default) => Fail<Task<IReadOnlyList<HarnessRegistryEntry>>>(nameof(GetRegistryEntriesAsync));
        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, CancellationToken cancellationToken = default) => Fail<Task<HarnessUsageWriteResult>>(nameof(UpsertUsageEventsAsync));
        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, HarnessDedupContext? dedupContext, CancellationToken cancellationToken = default) => Fail<Task<HarnessUsageWriteResult>>(nameof(UpsertUsageEventsAsync));
        public Task<int> ReconcileHigherTierEventsAsync(IReadOnlyList<HarnessUsageEvent> higherTierEvents, CancellationToken cancellationToken = default) => Fail<Task<int>>(nameof(ReconcileHigherTierEventsAsync));
        public Task<HarnessCheckpoint?> GetCheckpointAsync(string harnessId, string sourcePath, CancellationToken cancellationToken = default) => Fail<Task<HarnessCheckpoint?>>(nameof(GetCheckpointAsync));
        public Task UpsertCheckpointAsync(HarnessCheckpoint checkpoint, CancellationToken cancellationToken = default) => Fail<Task>(nameof(UpsertCheckpointAsync));
        public Task UpsertCheckpointsAsync(IReadOnlyList<HarnessCheckpoint> checkpoints, CancellationToken cancellationToken = default) => Fail<Task>(nameof(UpsertCheckpointsAsync));
        public Task<HarnessUsageOverviewSnapshot> GetUsageOverviewAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) => Fail<Task<HarnessUsageOverviewSnapshot>>(nameof(GetUsageOverviewAsync));
        public Task<IReadOnlyList<HarnessUsageBreakdownRow>> GetUsageByHarnessAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) => Fail<Task<IReadOnlyList<HarnessUsageBreakdownRow>>>(nameof(GetUsageByHarnessAsync));
        public Task<IReadOnlyList<BillingProviderUsageBreakdownRow>> GetUsageByBillingProviderAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) => Fail<Task<IReadOnlyList<BillingProviderUsageBreakdownRow>>>(nameof(GetUsageByBillingProviderAsync));
    }

    private sealed class RecordingHarnessUsageStore : IHarnessUsageStore
    {
        public HarnessUsageStore? Inner { get; init; }
        public int? FirstRegistryError { get; init; }
        public int UsageRowsSubmitted { get; private set; }
        public int RegistryUpsertCalls { get; private set; }
        public List<HarnessRegistryEntry> LastWrittenEntries { get; } = [];

        public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertRegistryEntryAsync(HarnessRegistryEntry entry, CancellationToken cancellationToken = default) =>
            UpsertRegistryEntriesAsync([entry], cancellationToken);

        public async Task UpsertRegistryEntriesAsync(IReadOnlyList<HarnessRegistryEntry> entries, CancellationToken cancellationToken = default)
        {
            RegistryUpsertCalls++;
            if (RegistryUpsertCalls == 1 && FirstRegistryError is { } code)
                throw new SqliteException("Synthetic registry contention.", code);
            if (Inner is not null) await Inner.UpsertRegistryEntriesAsync(entries, cancellationToken);
            LastWrittenEntries.AddRange(entries);
        }

        public Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesAsync(bool includeNotInstalled = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<HarnessRegistryEntry>>(LastWrittenEntries.ToArray());

        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, CancellationToken cancellationToken = default)
        {
            UsageRowsSubmitted += events.Count;
            return Inner?.UpsertUsageEventsAsync(events, cancellationToken)
                ?? Task.FromResult(new HarnessUsageWriteResult(events.Count, events.Count, 0, events.Count, 0, 0, 0, 0, 0));
        }

        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, HarnessDedupContext? dedupContext, CancellationToken cancellationToken = default) =>
            UpsertUsageEventsAsync(events, cancellationToken);

        public Task<int> ReconcileHigherTierEventsAsync(IReadOnlyList<HarnessUsageEvent> higherTierEvents, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<HarnessCheckpoint?> GetCheckpointAsync(string harnessId, string sourcePath, CancellationToken cancellationToken = default) =>
            Inner?.GetCheckpointAsync(harnessId, sourcePath, cancellationToken) ?? Task.FromResult<HarnessCheckpoint?>(null);

        public Task UpsertCheckpointAsync(HarnessCheckpoint checkpoint, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertCheckpointsAsync(IReadOnlyList<HarnessCheckpoint> checkpoints, CancellationToken cancellationToken = default) =>
            Inner?.UpsertCheckpointsAsync(checkpoints, cancellationToken) ?? Task.CompletedTask;

        public Task<HarnessUsageOverviewSnapshot> GetUsageOverviewAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HarnessUsageOverviewSnapshot(
                fromUtc, toUtc, 0, 0, HarnessTokenBreakdown.Empty, HarnessTokenBreakdown.Empty, HarnessTokenBreakdown.Empty,
                0m, 0m, Array.Empty<HarnessUsageBreakdownRow>(), Array.Empty<BillingProviderUsageBreakdownRow>(), true));

        public Task<IReadOnlyList<HarnessUsageBreakdownRow>> GetUsageByHarnessAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<HarnessUsageBreakdownRow>>(Array.Empty<HarnessUsageBreakdownRow>());

        public Task<IReadOnlyList<BillingProviderUsageBreakdownRow>> GetUsageByBillingProviderAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<BillingProviderUsageBreakdownRow>>(Array.Empty<BillingProviderUsageBreakdownRow>());
    }
}

using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Contracts;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class R46P2CodexIoSpecs
{
    private const int BlockBytes = SourceContinuityFingerprint.Version2BlockBytes;
    private const int BlockZeroMiddle = 500_000;

    private static void CheckAppendBudget(long bytesRead)
    {
        // Without Windows change times the post-read proof must independently read block 0.
        var postReadBlock = OperatingSystem.IsWindows() ? 0 : BlockBytes;
        Expect(bytesRead - postReadBlock < 2 * BlockBytes,
            $"Append read {bytesRead} B including {postReadBlock} B for mandatory block 0 revalidation.");
    }

    // -------------------------------------------------------------------------
    // 1A. CodexCollector live append continuity read deduplication + tamper checks
    // -------------------------------------------------------------------------
    public static async Task CodexCollectorAppendDeduplicatesAndDetectsTamperAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-collector-");
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        var database = Path.Combine(root, "spec.db");
        const string sessionId = "91000000-0000-4000-8000-000000000001";
        var path = Path.Combine(sessions, $"rollout-2026-12-26T00-00-00-{sessionId}.jsonl");
        var now = DateTimeOffset.UtcNow;
        var baseTime = now.AddMinutes(-5);
        var pad1 = IgnoredLine(baseTime.AddSeconds(1), 'a', BlockBytes + 32 * 1024);
        var pad2 = IgnoredLine(baseTime.AddSeconds(2), 'b', BlockBytes + 48 * 1024);
        var initial = MetaLine(sessionId, baseTime)
            + "\n" + pad1 + "\n" + pad2 + "\n"
            + TokenLine(baseTime.AddSeconds(3), 100) + "\n";
        await File.WriteAllTextAsync(path, initial);
        var initialLen = new FileInfo(path).Length;
        Expect(initialLen > BlockBytes * 2L && initialLen < BlockBytes * 2L + 256 * 1024,
            $"Unexpected fixture size: {initialLen}");

        var repository = new TelemetryRepository(database);
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        var hookArmed = false;
        var hookFired = 0;
        var tamperOldLine = string.Empty;
        var tamperNewLine = string.Empty;

        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessions,
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 1,
                AfterReadBeforeContinuityProofAsync = async (p, startOffset, _, ct) =>
                {
                    if (!hookArmed || startOffset == 0
                        || !string.Equals(Path.GetFullPath(p), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                        return;
                    hookArmed = false;
                    hookFired++;
                    await RewriteSameLengthPreserveTimeAsync(path, tamperOldLine, tamperNewLine, ct);
                }
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);

        try
        {
            await collector.StartAsync();
            await collector.ColdIndexCompletion;
            var baselineCheckpoint = await repository.GetCheckpointAsync(path);
            Expect(baselineCheckpoint is not null && baselineCheckpoint.ByteOffset == initialLen,
                "Baseline checkpoint was not established.");

            // Warm-up append #1
            await File.AppendAllTextAsync(path, TokenLine(baseTime.AddSeconds(10), 120, 20) + "\n");
            await collector.ReconcileAsync();
            Expect((await repository.GetHistoryAsync(24)).Sum(static p => p.TotalTokens) == 20,
                "Warm-up append was not ingested exactly once.");

            // Measured append #2 includes full verification of block 0 and a ~90 KiB trailing block.
            var append2 = TokenLine(baseTime.AddSeconds(20), 145, 25) + "\n";
            await File.AppendAllTextAsync(path, append2);
            var ioBefore = ReadProcessLogicalReadBytes();
            await collector.ReconcileAsync();
            var ioAfter = ReadProcessLogicalReadBytes();
            var bytesRead = ioAfter - ioBefore;
            var trailingBlockBytes = (await repository.GetCheckpointAsync(path))!.ByteOffset % BlockBytes;
            Console.WriteLine($"[r46-p2] CodexCollector append logical read={bytesRead} B (trailingPartial={trailingBlockBytes} B)");

            Expect((await repository.GetHistoryAsync(24)).Sum(static p => p.TotalTokens) == 45,
                "Measured append was not ingested immediately with exact delta.");
            var marker2 = await repository.GetSourceContinuityMarkerAsync("collector", path);
            Expect(marker2 is not null && (await SourceContinuityFingerprint.VerifyAsync(
                    path, marker2.ByteOffset, marker2.Fingerprint, verifyAllBlocks: true)).IsMatch,
                "Persisted v2 continuity marker does not match full file verification.");
            CheckAppendBudget(bytesRead);

            // Tamper test 1: post-read same-length same-mtime rewrite in AfterReadBeforeContinuityProofAsync
            tamperOldLine = TokenLine(baseTime.AddSeconds(30), 160, 15);
            tamperNewLine = TokenLine(baseTime.AddSeconds(30), 170, 25);
            Expect(Encoding.UTF8.GetByteCount(tamperOldLine) == Encoding.UTF8.GetByteCount(tamperNewLine),
                "Post-read tamper fixture must preserve byte length.");
            var cpBeforePostTamper = await repository.GetCheckpointAsync(path);
            await File.AppendAllTextAsync(path, tamperOldLine + "\n");
            hookArmed = true;
            await collector.ReconcileAsync();
            Expect(hookFired == 1, "Post-read hook did not fire.");
            Expect(await repository.GetCheckpointAsync(path) == cpBeforePostTamper
                && (await repository.GetHistoryAsync(24)).Sum(static p => p.TotalTokens) == 45,
                "Post-read tampered batch was published.");
            // Next reconcile accepts replacement cleanly.
            await collector.ReconcileAsync();
            Expect((await repository.GetHistoryAsync(24)).Sum(static p => p.TotalTokens) == 70,
                "Replacement after rejected post-read tamper was not accepted once.");

            // Tamper test 2: in-place rewrite in trailing partial block + append
            var trailingStart = (new FileInfo(path).Length / BlockBytes) * BlockBytes;
            RewriteByteInPlace(path, trailingStart + 1024);
            await File.AppendAllTextAsync(path, TokenLine(baseTime.AddSeconds(40), 190, 20) + "\n");
            await collector.ReconcileAsync();
            var afterTrailingTamper = await repository.GetCheckpointAsync(path);
            Expect(afterTrailingTamper?.TokenOrdinalContract == "untrusted",
                "In-place rewrite of trailing partial block + append escaped fail-closed rebase.");

            // Tamper test 3: fresh file -> rewrite head of block 0 + append
            const string session2 = "91000000-0000-4000-8000-000000000002";
            var path2 = Path.Combine(sessions, $"rollout-2026-12-26T00-01-00-{session2}.jsonl");
            var content2 = MetaLine(session2, baseTime)
                + "\n" + pad1 + "\n" + pad2 + "\n"
                + TokenLine(baseTime.AddSeconds(3), 100) + "\n";
            await File.WriteAllTextAsync(path2, content2);
            await collector.ReconcileAsync();
            await File.AppendAllTextAsync(path2, TokenLine(baseTime.AddSeconds(5), 110, 10) + "\n");
            await collector.ReconcileAsync();
            Expect((await repository.GetCheckpointAsync(path2))?.TokenOrdinalContract == CodexSemanticContract.TokenOrdinalContractId,
                "Fresh file 2 did not establish trusted ordinal contract.");
            // Mutate cli_version in block 0 head + append
            var text2 = await File.ReadAllTextAsync(path2);
            var headTampered = text2.Replace("1.2.3", "9.9.9", StringComparison.Ordinal);
            Expect(headTampered != text2 && Encoding.UTF8.GetByteCount(headTampered) == Encoding.UTF8.GetByteCount(text2),
                "Head tamper fixture invalid.");
            await File.WriteAllTextAsync(path2, headTampered + TokenLine(baseTime.AddSeconds(8), 125, 15) + "\n");
            await collector.ReconcileAsync();
            Expect((await repository.GetCheckpointAsync(path2))?.TokenOrdinalContract == "untrusted",
                "Head block-0 rewrite + append escaped fail-closed rebase.");

            // Tamper test 4: fresh file -> same-length middle block rewrite (with mtime change)
            const string session3 = "91000000-0000-4000-8000-000000000003";
            var path3 = Path.Combine(sessions, $"rollout-2026-12-26T00-02-00-{session3}.jsonl");
            var midOriginal = TokenLine(baseTime.AddSeconds(3), 100);
            var midReplaced = TokenLine(baseTime.AddSeconds(3), 500);
            var content3 = MetaLine(session3, baseTime)
                + "\n" + pad1 + "\n" + midOriginal + "\n" + pad2 + "\n";
            await File.WriteAllTextAsync(path3, content3);
            await collector.ReconcileAsync();
            var cp3 = await repository.GetCheckpointAsync(path3);
            var midText = content3.Replace(midOriginal, midReplaced, StringComparison.Ordinal);
            await File.WriteAllTextAsync(path3, midText);
            File.SetLastWriteTimeUtc(path3, cp3!.LastWriteAt.UtcDateTime.AddSeconds(3));
            await collector.ReconcileAsync();
            Expect((await repository.GetCheckpointAsync(path3))?.TokenOrdinalContract == "untrusted",
                "Same-length middle block rewrite escaped fail-closed rebase.");

            // Tamper test 5: truncation + append
            const string session4 = "91000000-0000-4000-8000-000000000004";
            var path4 = Path.Combine(sessions, $"rollout-2026-12-26T00-03-00-{session4}.jsonl");
            await File.WriteAllTextAsync(path4, content2);
            await collector.ReconcileAsync();
            await File.WriteAllTextAsync(path4, MetaLine(session4, baseTime) + "\n" + TokenLine(baseTime.AddSeconds(4), 200) + "\n");
            await collector.ReconcileAsync();
            Expect((await repository.GetCheckpointAsync(path4))?.TokenOrdinalContract == "untrusted",
                "Truncated file escaped fail-closed rebase.");

            // A short file's first 4 KiB are still growing with each append.
            const string session5 = "91000000-0000-4000-8000-000000000005";
            var path5 = Path.Combine(sessions, $"rollout-2026-12-26T00-04-00-{session5}.jsonl");
            await File.WriteAllTextAsync(path5, MetaLine(session5, baseTime) + "\n" + TokenLine(baseTime, 100) + "\n");
            await collector.ReconcileAsync();
            for (var i = 1; i <= 2; i++)
            {
                await File.AppendAllTextAsync(path5, TokenLine(baseTime.AddSeconds(i), 100 + i * 10, 10) + "\n");
                await collector.ReconcileAsync();
                var checkpoint = await repository.GetCheckpointAsync(path5);
                Expect(checkpoint?.ByteOffset == new FileInfo(path5).Length
                    && checkpoint.TokenOrdinalContract == CodexSemanticContract.TokenOrdinalContractId,
                    $"Short file lost its trusted checkpoint on append {i}.");
            }
        }
        finally
        {
            await collector.StopAsync();
            CleanupDir(root);
        }
    }

    public static async Task CollectorBlockZeroRewriteAsync(bool duringRead)
    {
        var root = CreateTempDir("tokenscope-r46-p2-block0-");
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        const string sessionId = "91000000-0000-4000-8000-000000000006";
        var path = Path.Combine(sessions, $"rollout-2026-12-26T00-05-00-{sessionId}.jsonl");
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        var armed = false;
        await using var collector = new CodexCollector(new CodexCollectorOptions
        {
            SessionsRoot = sessions,
            EnableFileSystemWatcher = false,
            AfterReadBeforeContinuityProofAsync = (file, start, _, _) =>
            {
                if (armed && start > 0)
                {
                    armed = false;
                    var stamp = File.GetLastWriteTimeUtc(file);
                    RewriteByteInPlace(file, BlockZeroMiddle);
                    File.SetLastWriteTimeUtc(file, stamp);
                }
                return Task.CompletedTask;
            }
        }, new TelemetryIngestor(new CodexEventParser(), repository), repository);
        try
        {
            await File.WriteAllLinesAsync(path, [MetaLine(sessionId, at),
                IgnoredLine(at, 'a', BlockBytes + 32 * 1024), IgnoredLine(at, 'b', BlockBytes + 48 * 1024),
                TokenLine(at, 100)]);
            await collector.StartAsync();
            await collector.ColdIndexCompletion;
            await File.AppendAllTextAsync(path, TokenLine(at.AddSeconds(1), 120, 20) + "\n");
            await collector.ReconcileAsync();
            var before = await repository.GetCheckpointAsync(path);
            var marker = await repository.GetSourceContinuityMarkerAsync("collector", path);
            Expect(before?.TokenOrdinalContract == CodexSemanticContract.TokenOrdinalContractId
                && before.ByteOffset == new FileInfo(path).Length && marker?.ByteOffset == before.ByteOffset
                && (await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 20,
                "Warm append failed to establish a trusted boundary.");

            armed = duringRead;
            if (!duringRead) RewriteByteInPlace(path, BlockZeroMiddle);
            await File.AppendAllTextAsync(path, TokenLine(at.AddSeconds(2), 145, 25) + "\n");
            await collector.ReconcileAsync();
            if (duringRead)
            {
                Expect(!armed && await repository.GetCheckpointAsync(path) == before
                    && await repository.GetSourceContinuityMarkerAsync("collector", path) == marker
                    && (await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 20,
                    "Collector published a batch after a post-read block 0 rewrite at 500000.");
                await collector.ReconcileAsync();
            }

            var after = await repository.GetCheckpointAsync(path);
            var rebased = await repository.GetSourceContinuityMarkerAsync("collector", path);
            Expect(after?.TokenOrdinalContract == CodexSemanticContract.UntrustedTokenOrdinalContractId
                && after.NextTokenOrdinal is null && after.ByteOffset == new FileInfo(path).Length
                && (await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 20,
                "Block 0 rewrite at 500000 plus append escaped rebase or published exact usage.");
            Expect(rebased is not null && rebased.ByteOffset == after!.ByteOffset
                && (await SourceContinuityFingerprint.VerifyAsync(path, rebased.ByteOffset, rebased.Fingerprint, true)).IsMatch,
                "Rebased marker does not match the rewritten source.");
        }
        finally
        {
            await collector.StopAsync();
            CleanupDir(root);
        }
    }

    public static async Task CollectorTrailingBlockRewriteDuringReadAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-tail-block-");
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        const string sessionId = "91000000-0000-4000-8000-000000000008";
        var path = Path.Combine(sessions, $"rollout-2026-12-26T00-07-00-{sessionId}.jsonl");
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        var armed = false;
        long rewriteOffset = 0;
        await using var collector = new CodexCollector(new CodexCollectorOptions
        {
            SessionsRoot = sessions,
            EnableFileSystemWatcher = false,
            AfterReadBeforeContinuityProofAsync = (file, start, _, _) =>
            {
                if (armed && start > 0)
                {
                    armed = false;
                    var stamp = File.GetLastWriteTimeUtc(file);
                    RewriteByteInPlace(file, rewriteOffset);
                    File.SetLastWriteTimeUtc(file, stamp);
                }
                return Task.CompletedTask;
            }
        }, new TelemetryIngestor(new CodexEventParser(), repository), repository);
        try
        {
            await File.WriteAllLinesAsync(path, [MetaLine(sessionId, at),
                IgnoredLine(at, 'a', BlockBytes + 32 * 1024), IgnoredLine(at, 'b', BlockBytes + 48 * 1024),
                TokenLine(at, 100)]);
            await collector.StartAsync();
            await collector.ColdIndexCompletion;
            await File.AppendAllTextAsync(path, TokenLine(at.AddSeconds(1), 120, 20) + "\n");
            await collector.ReconcileAsync();
            var before = await repository.GetCheckpointAsync(path);
            var marker = await repository.GetSourceContinuityMarkerAsync("collector", path);
            Expect(before?.TokenOrdinalContract == CodexSemanticContract.TokenOrdinalContractId
                && before.ByteOffset == new FileInfo(path).Length && marker?.ByteOffset == before.ByteOffset
                && (await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 20,
                "Warm append failed to establish a trusted boundary.");

            armed = true;
            await File.AppendAllTextAsync(path, TokenLine(at.AddSeconds(2), 145, 25) + "\n");
            var length = new FileInfo(path).Length;
            var trailingStart = (length / BlockBytes) * BlockBytes;
            rewriteOffset = trailingStart + 1024;
            Expect(trailingStart > 0
                && rewriteOffset < length - SourceContinuityFingerprint.TailWitnessBytes,
                $"Trailing-block rewrite fixture invalid: offset={rewriteOffset}, length={length}.");
            await collector.ReconcileAsync();
            Expect(!armed && await repository.GetCheckpointAsync(path) == before
                && await repository.GetSourceContinuityMarkerAsync("collector", path) == marker
                && (await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 20,
                "Collector published a batch after a post-read rewrite before the 64 KiB tail window.");
            await collector.ReconcileAsync();

            var after = await repository.GetCheckpointAsync(path);
            var rebased = await repository.GetSourceContinuityMarkerAsync("collector", path);
            Expect(after?.TokenOrdinalContract == CodexSemanticContract.UntrustedTokenOrdinalContractId
                && after.NextTokenOrdinal is null && after.ByteOffset == new FileInfo(path).Length
                && (await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 20,
                "Trailing-block middle rewrite plus append escaped rebase or published exact usage.");
            Expect(rebased is not null && rebased.ByteOffset == after!.ByteOffset
                && (await SourceContinuityFingerprint.VerifyAsync(path, rebased.ByteOffset, rebased.Fingerprint, true)).IsMatch,
                "Rebased marker does not match the rewritten source.");
        }
        finally
        {
            await collector.StopAsync();
            CleanupDir(root);
        }
    }

    public static async Task CollectorAlignedTrailingBlockRewriteDuringReadAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-tail-aligned-");
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        const string sessionId = "91000000-0000-4000-8000-000000000009";
        var path = Path.Combine(sessions, $"rollout-2026-12-26T00-08-00-{sessionId}.jsonl");
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var warmLine = TokenLine(at.AddSeconds(1), 120, 20) + "\n";
        var targetLine = TokenLine(at.AddSeconds(2), 145, 25) + "\n";
        var warmBytes = Encoding.UTF8.GetByteCount(warmLine);
        var targetBytes = Encoding.UTF8.GetByteCount(targetLine);
        var head = MetaLine(sessionId, at) + "\n" + TokenLine(at, 100) + "\n";
        var initialLength = 2 * BlockBytes - warmBytes - targetBytes;
        var padBytes = initialLength - Encoding.UTF8.GetByteCount(head) - 1;
        var padSize = padBytes - Encoding.UTF8.GetByteCount(IgnoredLine(at, 'a', 0));
        Expect(padSize > BlockBytes, $"Aligned rewrite fixture padding is too small: {padSize}.");
        var pad = IgnoredLine(at, 'a', padSize);
        Expect(Encoding.UTF8.GetByteCount(pad) == padBytes,
            $"Aligned rewrite fixture padding drifted: expected={padBytes}, actual={Encoding.UTF8.GetByteCount(pad)}.");
        var content = head + pad + "\n";
        Expect(Encoding.UTF8.GetByteCount(content) == initialLength
            && initialLength + warmBytes + targetBytes == 2 * BlockBytes,
            "Aligned trailing-block rewrite fixture length drifted.");

        var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        var armed = false;
        var rewriteOffset = BlockBytes + 1024;
        await using var collector = new CodexCollector(new CodexCollectorOptions
        {
            SessionsRoot = sessions,
            EnableFileSystemWatcher = false,
            AfterReadBeforeContinuityProofAsync = (file, start, _, _) =>
            {
                if (armed && start > 0)
                {
                    armed = false;
                    var stamp = File.GetLastWriteTimeUtc(file);
                    RewriteByteInPlace(file, rewriteOffset);
                    File.SetLastWriteTimeUtc(file, stamp);
                }
                return Task.CompletedTask;
            }
        }, new TelemetryIngestor(new CodexEventParser(), repository), repository);
        try
        {
            await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes(content));
            await collector.StartAsync();
            await collector.ColdIndexCompletion;
            await File.AppendAllTextAsync(path, warmLine);
            await collector.ReconcileAsync();
            var before = await repository.GetCheckpointAsync(path);
            var marker = await repository.GetSourceContinuityMarkerAsync("collector", path);
            Expect(before?.TokenOrdinalContract == CodexSemanticContract.TokenOrdinalContractId
                && before.ByteOffset == new FileInfo(path).Length && marker?.ByteOffset == before.ByteOffset
                && (await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 20,
                "Warm append failed to establish a trusted aligned boundary.");

            armed = true;
            await File.AppendAllTextAsync(path, targetLine);
            var length = new FileInfo(path).Length;
            Expect(length == 2 * BlockBytes
                && rewriteOffset < length - SourceContinuityFingerprint.TailWitnessBytes,
                $"Aligned trailing-block rewrite fixture invalid: offset={rewriteOffset}, length={length}.");
            await collector.ReconcileAsync();
            Expect(!armed && await repository.GetCheckpointAsync(path) == before
                && await repository.GetSourceContinuityMarkerAsync("collector", path) == marker
                && (await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 20,
                "Collector published a batch after an aligned complete trailing-block rewrite during read.");
            await collector.ReconcileAsync();

            var after = await repository.GetCheckpointAsync(path);
            var rebased = await repository.GetSourceContinuityMarkerAsync("collector", path);
            Expect(after?.TokenOrdinalContract == CodexSemanticContract.UntrustedTokenOrdinalContractId
                && after.NextTokenOrdinal is null && after.ByteOffset == new FileInfo(path).Length
                && (await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 20,
                "Aligned trailing-block rewrite plus append escaped rebase or published exact usage.");
            Expect(rebased is not null && rebased.ByteOffset == after!.ByteOffset
                && (await SourceContinuityFingerprint.VerifyAsync(path, rebased.ByteOffset, rebased.Fingerprint, true)).IsMatch,
                "Aligned rebased marker does not match the rewritten source.");
        }
        finally
        {
            await collector.StopAsync();
            CleanupDir(root);
        }
    }

    public static async Task CollectorIncompleteTailShrinksAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-shrink-");
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        const string sessionId = "91000000-0000-4000-8000-000000000007";
        var path = Path.Combine(sessions, $"rollout-2026-12-26T00-06-00-{sessionId}.jsonl");
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        await using var collector = new CodexCollector(new CodexCollectorOptions
        {
            SessionsRoot = sessions, EnableFileSystemWatcher = false
        }, new TelemetryIngestor(new CodexEventParser(), repository), repository);
        try
        {
            await File.WriteAllLinesAsync(path, [MetaLine(sessionId, at), TokenLine(at, 100)]);
            await collector.StartAsync();
            await collector.ColdIndexCompletion;
            await File.AppendAllTextAsync(path, TokenLine(at.AddSeconds(1), 120, 20) + "\n"
                + IgnoredLine(at, 'a', 4096)[..^1]);
            await collector.ReconcileAsync();
            var pending = await repository.GetCheckpointAsync(path);
            Expect(pending?.PendingReason == "incomplete_tail"
                && pending.TokenOrdinalContract == CodexSemanticContract.TokenOrdinalContractId,
                "Expected a trusted checkpoint with an incomplete tail.");
            using (var stream = File.OpenWrite(path)) stream.SetLength(pending!.ByteOffset);
            await File.AppendAllTextAsync(path, TokenLine(at.AddSeconds(2), 145, 25) + "\n");
            var length = new FileInfo(path).Length;
            Expect(pending.ByteOffset < length && length < pending.FileLength, "Invalid tail shrink fixture.");
            await collector.ReconcileAsync();
            var after = await repository.GetCheckpointAsync(path);
            Expect(after?.ByteOffset == length && after.NextTokenOrdinal is null
                && after.TokenOrdinalContract == CodexSemanticContract.UntrustedTokenOrdinalContractId
                && (await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 20,
                "Shortened incomplete tail continued the trusted ordinal chain.");
        }
        finally
        {
            await collector.StopAsync();
            CleanupDir(root);
        }
    }

    // -------------------------------------------------------------------------
    // 1B. CodexRateLimitObservationCollector live append read budget + tamper checks
    // -------------------------------------------------------------------------
    public static async Task RateLimitCollectorAppendDeduplicatesAndDetectsTamperAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-ratelimit-");
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        var database = Path.Combine(root, "spec.db");
        const string threadId = "92000000-0000-4000-8000-000000000001";
        var path = Path.Combine(sessions, $"rollout-2026-12-26T00-00-00-{threadId}.jsonl");
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-5);
        var pad1 = IgnoredLine(baseTime.AddSeconds(1), 'a', BlockBytes + 32 * 1024);
        var pad2 = IgnoredLine(baseTime.AddSeconds(2), 'b', BlockBytes + 48 * 1024);
        var initial = RateLimitMetaLine(threadId) + "\n" + pad1 + "\n" + pad2 + "\n"
            + RateLimitTokenLine(1, "2026-12-26T00:00:01.000Z", 10) + "\n";
        await File.WriteAllTextAsync(path, initial);

        var repository = new TelemetryRepository(database);
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        var collector = new CodexRateLimitObservationCollector(repository, new CodexRateLimitObservationCollectorOptions
        {
            Roots = [sessions],
            StartupDelay = TimeSpan.Zero
        });

        try
        {
            var first = await collector.RunPassAsync();
            Expect(first.ObservationsInserted == 1, $"Expected 1 initial observation, got {first.ObservationsInserted}.");

            // Warm-up append #1
            await File.AppendAllTextAsync(path, RateLimitTokenLine(2, "2026-12-26T00:00:02.000Z", 12) + "\n");
            var warm = await collector.RunPassAsync();
            Expect(warm.ObservationsInserted == 1, "Warm-up rate-limit append was not inserted.");

            // Measure a warmed append before testing rewrites in the same file.
            await File.AppendAllTextAsync(path, RateLimitTokenLine(3, "2026-12-26T00:00:03.000Z", 15) + "\n");
            var ioBefore = ReadProcessLogicalReadBytes();
            var pass = await collector.RunPassAsync();
            var ioAfter = ReadProcessLogicalReadBytes();
            var bytesRead = ioAfter - ioBefore;
            Console.WriteLine($"[r46-p2] CodexRateLimitObservationCollector append logical read={bytesRead} B");

            Expect(pass.ObservationsInserted == 1 && collector.GetStatus().ContinuityRestarts == 0,
                $"Measured rate-limit append failed: inserted={pass.ObservationsInserted}, restarts={collector.GetStatus().ContinuityRestarts}.");
            CheckAppendBudget(bytesRead);

            RewriteByteInPlace(path, BlockZeroMiddle);
            await File.AppendAllTextAsync(path, RateLimitTokenLine(4, "2026-12-26T00:00:03.500Z", 16) + "\n");
            var afterMiddle = await collector.RunPassAsync();
            Expect(afterMiddle.ObservationsInserted == 1 && collector.GetStatus().ContinuityRestarts == 1,
                $"Block 0 rewrite at 500000 plus append: inserted={afterMiddle.ObservationsInserted}, restarts={collector.GetStatus().ContinuityRestarts}.");

            // Tamper test 1: rewrite trailing partial block + append -> must trigger ContinuityRestarts
            var restartsBefore = collector.GetStatus().ContinuityRestarts;
            var trailingStart = (new FileInfo(path).Length / BlockBytes) * BlockBytes;
            RewriteByteInPlace(path, trailingStart + 1024);
            await File.AppendAllTextAsync(path, RateLimitTokenLine(4, "2026-12-26T00:00:04.000Z", 18) + "\n");
            var afterTrailing = await collector.RunPassAsync();
            Expect(afterTrailing.ObservationsInserted == 1 && collector.GetStatus().ContinuityRestarts == restartsBefore + 1,
                $"Trailing block tamper did not restart observation collector: inserted={afterTrailing.ObservationsInserted}, restarts={collector.GetStatus().ContinuityRestarts}.");

            // Tamper test 2: rewrite block 0 head + append -> must trigger ContinuityRestarts
            restartsBefore = collector.GetStatus().ContinuityRestarts;
            RewriteByteInPlace(path, 30);
            await File.AppendAllTextAsync(path, RateLimitTokenLine(5, "2026-12-26T00:00:05.000Z", 21) + "\n");
            var afterHead = await collector.RunPassAsync();
            Expect(afterHead.ObservationsInserted == 1 && collector.GetStatus().ContinuityRestarts == restartsBefore + 1,
                $"Head block-0 tamper did not restart observation collector: restarts={collector.GetStatus().ContinuityRestarts}.");

            // Tamper test 3: truncation -> must trigger ContinuityRestarts
            restartsBefore = collector.GetStatus().ContinuityRestarts;
            await File.WriteAllTextAsync(path, RateLimitMetaLine(threadId) + "\n"
                + RateLimitTokenLine(6, "2026-12-26T00:00:06.000Z", 24) + "\n");
            var afterTruncate = await collector.RunPassAsync();
            Expect(afterTruncate.ObservationsInserted == 1 && collector.GetStatus().ContinuityRestarts == restartsBefore + 1,
                $"Truncation did not restart observation collector: restarts={collector.GetStatus().ContinuityRestarts}.");

            restartsBefore = collector.GetStatus().ContinuityRestarts;
            for (var i = 7; i <= 8; i++)
            {
                await File.AppendAllTextAsync(path, RateLimitTokenLine(i, $"2026-12-26T00:00:0{i}.000Z", 4 * i) + "\n");
                var appended = await collector.RunPassAsync();
                Expect(appended.ObservationsInserted == 1 && collector.GetStatus().ContinuityRestarts == restartsBefore,
                    $"Short rate-limit file restarted on ordinal {i}.");
            }
        }
        finally
        {
            CleanupDir(root);
        }
    }

    public static async Task RateLimitPostReadRewriteAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-rate-proof-");
        try
        {
            var path = Path.Combine(root, "rollout.jsonl");
            var prefix = CreateLineContent(2 * BlockBytes + 80 * 1024, seed: 35);
            await File.WriteAllBytesAsync(path, prefix);
            var marker = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);
            var cache = new VerifiedPrefixCache(TimeSpan.FromMinutes(60));
            await SourceContinuityFingerprint.RecordVerifiedPrefixAsync(
                path, prefix.Length, marker, cache, path, fullProofAt: null, cancellationToken: default);
            AppendBytes(path, CreateLineContent(512, seed: 36));
            using var proof = new SourceContinuityFingerprint.VerifiedAppend();
            var check = await SourceContinuityFingerprint.VerifyIncrementalAppendAsync(
                path, prefix.Length, marker, cache, path, proof, default);
            Expect(check.IsMatch, "Rate-limit pre-read verification failed.");
            await using var reader = RolloutLineReader.Open(path, new RolloutReadOptions { StartOffset = prefix.Length });
            while (await reader.ReadLineAsync(default) is not null) { }
            var stamp = File.GetLastWriteTimeUtc(path);
            RewriteByteInPlace(path, BlockZeroMiddle);
            File.SetLastWriteTimeUtc(path, stamp);
            await ExpectThrowsAsync<IOException>(() => SourceContinuityFingerprint.UpdateAfterReadAsync(
                path, prefix.Length, marker, reader.Offset, proof, reader.TryReadGeneration(), default),
                "Rate-limit proof reused block 0 after a post-read rewrite at 500000.");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    public static async Task RateLimitPostReadTailRewriteAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-rate-tail-");
        try
        {
            var path = Path.Combine(root, "rollout.jsonl");
            var prefix = CreateLineContent(2 * BlockBytes + 80 * 1024, seed: 37);
            await File.WriteAllBytesAsync(path, prefix);
            var marker = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);
            var cache = new VerifiedPrefixCache(TimeSpan.FromMinutes(60));
            await SourceContinuityFingerprint.RecordVerifiedPrefixAsync(
                path, prefix.Length, marker, cache, path, fullProofAt: null, cancellationToken: default);
            AppendBytes(path, CreateLineContent(512, seed: 38));
            using var proof = new SourceContinuityFingerprint.VerifiedAppend();
            var check = await SourceContinuityFingerprint.VerifyIncrementalAppendAsync(
                path, prefix.Length, marker, cache, path, proof, default);
            Expect(check.IsMatch, "Rate-limit pre-read verification failed.");
            await using var reader = RolloutLineReader.Open(path, new RolloutReadOptions { StartOffset = prefix.Length });
            while (await reader.ReadLineAsync(default) is not null) { }
            var stamp = File.GetLastWriteTimeUtc(path);
            RewriteByteInPlace(path, 2 * BlockBytes + 1024);
            File.SetLastWriteTimeUtc(path, stamp);
            await ExpectThrowsAsync<IOException>(() => SourceContinuityFingerprint.UpdateAfterReadAsync(
                path, prefix.Length, marker, reader.Offset, proof, reader.TryReadGeneration(), default),
                "Rate-limit proof reused the stale trailing block after a post-read rewrite before the 64 KiB tail window.");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    public static async Task RateLimitPostReadAlignedTailRewriteAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-rate-tail-aligned-");
        try
        {
            var path = Path.Combine(root, "rollout.jsonl");
            var prefix = CreateLineContent(2 * BlockBytes, seed: 39);
            await File.WriteAllBytesAsync(path, prefix);
            var marker = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);
            var cache = new VerifiedPrefixCache(TimeSpan.FromMinutes(60));
            await SourceContinuityFingerprint.RecordVerifiedPrefixAsync(
                path, prefix.Length, marker, cache, path, fullProofAt: null, cancellationToken: default);
            AppendBytes(path, CreateLineContent(512, seed: 40));
            using var proof = new SourceContinuityFingerprint.VerifiedAppend();
            var check = await SourceContinuityFingerprint.VerifyIncrementalAppendAsync(
                path, prefix.Length, marker, cache, path, proof, default);
            Expect(check.IsMatch, "Aligned rate-limit pre-read verification failed.");
            await using var reader = RolloutLineReader.Open(path, new RolloutReadOptions { StartOffset = prefix.Length });
            while (await reader.ReadLineAsync(default) is not null) { }
            var stamp = File.GetLastWriteTimeUtc(path);
            RewriteByteInPlace(path, BlockBytes + 1024);
            File.SetLastWriteTimeUtc(path, stamp);
            await ExpectThrowsAsync<IOException>(() => SourceContinuityFingerprint.UpdateAfterReadAsync(
                path, prefix.Length, marker, reader.Offset, proof, reader.TryReadGeneration(), default),
                "Rate-limit proof reused a complete trailing block after a post-read rewrite at an aligned boundary.");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Shared VerifiedPrefixCache across history & quota-history + immediate mutation invalidation
    // -------------------------------------------------------------------------
    public static async Task SharedVerifiedPrefixCacheAcrossLanesAndMutationInvalidationAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-shared-cache-");
        try
        {
            var path = Path.Combine(root, "session.jsonl");
            var prefix = CreateLineContent(BlockBytes * 2 + 512 * 1024, seed: 11);
            var append1 = CreateLineContent(64 * 1024, seed: 12);
            await File.WriteAllBytesAsync(path, prefix);
            var boundary = (long)prefix.Length;
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);

            var clock = TimeSpan.Zero;
            var cache = new VerifiedPrefixCache(TimeSpan.FromMinutes(10), () => clock);

            // Lane 1 ("history") proves whole prefix once.
            await using (var historyReader = new ActivePrefixRead(path, cache, "history"))
            {
                var verify = await historyReader.VerifyAsync(boundary, proof, discard: false, CancellationToken.None);
                verify();
            }
            Expect(cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                $"First history proof unexpected: full={cache.FullProofs}, inc={cache.IncrementalProofs}.");

            // Lane 2 ("quota-history") on the SAME unchanged file must share the cache entry (NO second full proof!).
            await using (var quotaReader = new ActivePrefixRead(path, cache, "quota-history"))
            {
                var verify = await quotaReader.VerifyAsync(boundary, proof, discard: false, CancellationToken.None);
                verify();
            }
            Expect(cache.FullProofs == 1 && cache.IncrementalProofs == 1,
                $"history and quota-history did not share VerifiedPrefixCache key: full={cache.FullProofs}, inc={cache.IncrementalProofs}.");

            // Append: history extends incrementally, then quota-history reuses the shared extended entry!
            AppendBytes(path, append1);
            boundary += append1.Length;
            proof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);

            var options = new HistoryBackfillOptions { SessionsRoot = root, Enabled = true }.Normalize();
            var prevMarker = new SourceContinuityMarker("history", path, prefix.Length,
                await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length), DateTimeOffset.UtcNow);
            await using (var historyReader = new ActivePrefixRead(path, cache, "history"))
            {
                var ioBefore = ReadProcessLogicalReadBytes();
                var read = await historyReader.ReadAsync(prefix.Length, historyReader.Length, options,
                    prevMarker, discard: false, nonToken: false, CancellationToken.None);
                var verify = await historyReader.VerifyAsync(read.NextOffset, read.ContinuityFingerprint!,
                    discard: false, CancellationToken.None);
                verify();
                var ioAfter = ReadProcessLogicalReadBytes();
                Console.WriteLine($"[r46-p2] ActivePrefixRead ReadAsync+VerifyAsync logical read={ioAfter - ioBefore} B (trailingPartial={prefix.Length % BlockBytes} B)");
                Expect(ioAfter - ioBefore < BlockBytes,
                    $"ActivePrefixRead double-read trailing block across ReadAsync + VerifyAsync: read {ioAfter - ioBefore} bytes.");
            }
            Expect(cache.FullProofs == 1 && cache.IncrementalProofs == 2,
                $"History append did not verify incrementally: full={cache.FullProofs}, inc={cache.IncrementalProofs}.");

            await using (var quotaReader = new ActivePrefixRead(path, cache, "quota-history"))
            {
                var verify = await quotaReader.VerifyAsync(boundary, proof, discard: false, CancellationToken.None);
                verify();
            }
            Expect(cache.FullProofs == 1 && cache.IncrementalProofs == 3,
                $"Quota-history did not reuse shared entry after append: full={cache.FullProofs}, inc={cache.IncrementalProofs}.");

            // Mutation check A: mtime change at same length (touch-only) -> forces full re-verification!
            var originalWrite = File.GetLastWriteTimeUtc(path);
            File.SetLastWriteTimeUtc(path, originalWrite.AddSeconds(5));
            await using (var touchedReader = new ActivePrefixRead(path, cache, "quota-history"))
            {
                var verify = await touchedReader.VerifyAsync(boundary, proof, discard: false, CancellationToken.None);
                verify();
            }
            Expect(cache.FullProofs == 2,
                $"mtime change at same length did not force immediate full re-verification (full={cache.FullProofs}).");

            // Mutation check B: in-place block-0 content rewrite at same length (mtime changes) -> immediately rejected!
            var savedWrite = File.GetLastWriteTimeUtc(path);
            RewriteByteInPlace(path, 4096);
            File.SetLastWriteTimeUtc(path, savedWrite.AddSeconds(10));
            await using (var tamperedReader = new ActivePrefixRead(path, cache, "quota-history"))
            {
                await ExpectThrowsAsync<InvalidDataException>(
                    () => tamperedReader.VerifyAsync(boundary, proof, discard: false, CancellationToken.None),
                    "Same-length block-0 rewrite with mtime change bypassed shared cache invalidation.");
            }
            // Restore byte 4096 and verify full proof runs again (since failed check forgot entry).
            RewriteByteInPlace(path, 4096);
            await using (var restoredReader = new ActivePrefixRead(path, cache, "history"))
            {
                var verify = await restoredReader.VerifyAsync(boundary, proof, discard: false, CancellationToken.None);
                verify();
            }
            Expect(cache.FullProofs == 3,
                $"Restored file after failed check did not force full proof (full={cache.FullProofs}).");

            // Mutation check C: identity change (hold first handle open, delete and recreate file) -> forces full proof!
            var allBytes = await File.ReadAllBytesAsync(path);
            await using (var pinned = new ActivePrefixRead(path, cache, "history"))
            {
                var verify = await pinned.VerifyAsync(boundary, proof, discard: false, CancellationToken.None);
                verify();
                var fullBeforeReplace = cache.FullProofs;
                File.Delete(path);
                await File.WriteAllBytesAsync(path, allBytes);
                await using var replaced = new ActivePrefixRead(path, cache, "quota-history");
                var verify2 = await replaced.VerifyAsync(boundary, proof, discard: false, CancellationToken.None);
                verify2();
                Expect(cache.FullProofs == fullBeforeReplace + 1,
                    $"Identity change did not force full re-verification (before={fullBeforeReplace}, after={cache.FullProofs}).");
            }

            // Mutation check D: length shrink -> forces full proof / rejection!
            var truncatedLength = BlockBytes;
            await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                fs.SetLength(truncatedLength);
            var truncatedProof = await SourceContinuityFingerprint.ComputeAsync(path, truncatedLength);
            var fullBeforeShrink = cache.FullProofs;
            await using (var shrunk = new ActivePrefixRead(path, cache, "history"))
            {
                var verify = await shrunk.VerifyAsync(truncatedLength, truncatedProof, discard: false, CancellationToken.None);
                verify();
            }
            Expect(cache.FullProofs == fullBeforeShrink + 1,
                $"Length shrink did not force full re-verification (before={fullBeforeShrink}, after={cache.FullProofs}).");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    // -------------------------------------------------------------------------
    // 3. ActiveSampleLookupSql token_ordinal partial covering index + equivalence
    // -------------------------------------------------------------------------
    public static async Task OrdinalIndexDefersOnBusyAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-busy-");
        var database = Path.Combine(root, "spec.db");
        try
        {
            await using var writer = new SqliteConnection($"Data Source={database};Pooling=False;Default Timeout=1");
            SqliteTransaction? competingWrite = null;
            var contend = false;
            var repository = new TelemetryRepository(database, _ =>
            {
                // Another writer must still be able to start during the capacity check.
                if (contend) competingWrite = writer.BeginTransaction(deferred: false);
                return long.MaxValue;
            });
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            await writer.OpenAsync();
            await using var command = writer.CreateCommand();
            command.CommandText = "DROP INDEX ix_token_samples_codex_ordinal;";
            await command.ExecuteNonQueryAsync();
            contend = true;
            try
            {
                await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
                Expect(competingWrite is not null, "Preflight did not run before the optional index write lock.");
            }
            finally
            {
                competingWrite?.Dispose();
                contend = false;
            }

            command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name='ix_token_samples_codex_ordinal';";
            Expect(Convert.ToInt64(await command.ExecuteScalarAsync()) == 0, "Busy index upgrade should have been deferred.");
            await new TelemetryRepository(database).InitializeAsync(runAccountingQualityDiagnostic: false);
            Expect(Convert.ToInt64(await command.ExecuteScalarAsync()) == 1, "Next startup did not retry the deferred index.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            CleanupDir(root);
        }
    }

    public static async Task ActiveSampleLookupUsesOrdinalIndexAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-ordinal-idx-");
        var database = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(database);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);

            const string sessionId = "93abcdef-0000-4000-8000-000000000001";
            const string otherSession = "93000000-0000-4000-8000-000000000002";
            var t0 = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
            await repository.UpsertSessionAsync(new SessionSnapshot
            {
                Provider = "codex",
                SessionId = sessionId,
                SourcePath = "/tmp/s1.jsonl",
                Model = "gpt-5",
                CliVersion = "1.0",
                StartedAt = t0,
                LastEventAt = t0.AddMinutes(10),
                TotalUsage = new TokenUsage(1000, 0, 0, 0, 0, 1000),
                Coverage = "complete",
                Provenance = ProvenanceGrade.LocalExact
            });

            await using var conn = new SqliteConnection($"Data Source={database};Pooling=False");
            await conn.OpenAsync();
            await using (var tx = conn.BeginTransaction())
            {
                await using var insert = conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO token_samples (
                        event_key, raw_event_key, logical_event_key, token_ordinal, semantic_fingerprint,
                        provider, session_id, observed_at, input_tokens, cached_input_tokens,
                        cache_write_input_tokens, output_tokens, reasoning_output_tokens, total_tokens,
                        delta_input_tokens, delta_cached_input_tokens, delta_cache_write_input_tokens,
                        delta_output_tokens, delta_reasoning_output_tokens, delta_total_tokens,
                        is_baseline, provenance, quality_epoch)
                    VALUES (
                        $ek, $rk, $lk, $ord, $fp, $prov, $sid, $at,
                        10, 0, 0, 5, 0, 15, 10, 0, 0, 5, 0, 15, 0, 'local_exact', $epoch);
                    """;
                var pEk = insert.Parameters.Add("$ek", SqliteType.Text);
                var pRk = insert.Parameters.Add("$rk", SqliteType.Text);
                var pLk = insert.Parameters.Add("$lk", SqliteType.Text);
                var pOrd = insert.Parameters.Add("$ord", SqliteType.Integer);
                var pFp = insert.Parameters.Add("$fp", SqliteType.Text);
                var pProv = insert.Parameters.Add("$prov", SqliteType.Text);
                var pSid = insert.Parameters.Add("$sid", SqliteType.Text);
                var pAt = insert.Parameters.Add("$at", SqliteType.Text);
                insert.Parameters.AddWithValue("$epoch", TelemetryRepository.CurrentQualityEpoch);

                for (var i = 0; i < 600; i++)
                {
                    pEk.Value = $"ek-s1-{i}";
                    pRk.Value = $"rk-s1-{i}";
                    pLk.Value = $"lk-s1-{i}";
                    pOrd.Value = i;
                    pFp.Value = $"fp-{i}";
                    pProv.Value = "codex";
                    pSid.Value = i == 42 ? sessionId.ToUpperInvariant() : sessionId;
                    pAt.Value = t0.AddSeconds(i).UtcDateTime.ToString("O");
                    await insert.ExecuteNonQueryAsync();
                }

                // Row with NULL token_ordinal in same session + row in other provider + row in other session.
                pEk.Value = "ek-s1-null-ord"; pRk.Value = "rk-s1-null-ord"; pLk.Value = DBNull.Value;
                pOrd.Value = DBNull.Value; pFp.Value = "fp-null"; pProv.Value = "codex"; pSid.Value = sessionId;
                pAt.Value = t0.AddSeconds(700).UtcDateTime.ToString("O");
                await insert.ExecuteNonQueryAsync();

                pEk.Value = "ek-claude-5"; pRk.Value = "rk-claude-5"; pLk.Value = DBNull.Value;
                pOrd.Value = 5; pFp.Value = "fp-c"; pProv.Value = "claude"; pSid.Value = sessionId;
                pAt.Value = t0.AddSeconds(5).UtcDateTime.ToString("O");
                await insert.ExecuteNonQueryAsync();

                pEk.Value = "ek-s2-5"; pRk.Value = "rk-s2-5"; pLk.Value = "lk-s2-5";
                pOrd.Value = 5; pFp.Value = "fp-s2"; pProv.Value = "codex"; pSid.Value = otherSession;
                pAt.Value = t0.AddSeconds(5).UtcDateTime.ToString("O");
                await insert.ExecuteNonQueryAsync();

                await tx.CommitAsync();
            }

            async Task CheckPlanAsync(string stage)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "EXPLAIN QUERY PLAN " + TelemetryRepository.ActiveSampleLookupSql;
                cmd.Parameters.AddWithValue("$session", sessionId);
                cmd.Parameters.AddWithValue("$epoch", TelemetryRepository.CurrentQualityEpoch);
                cmd.Parameters.AddWithValue("$keys", "[\"ek-s1-10\"]");
                cmd.Parameters.AddWithValue("$times", $"[\"{t0.AddSeconds(10).UtcDateTime:O}\"]");
                cmd.Parameters.AddWithValue("$ordinals", "[42, 599]");
                var steps = new List<string>();
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync()) steps.Add(reader.GetString(3));
                Console.WriteLine($"[r46-p2] ActiveSampleLookupSql plan ({stage}):\n  " + string.Join("\n  ", steps));

                Expect(!steps.Any(s => s.Contains("SCAN token_samples", StringComparison.OrdinalIgnoreCase)),
                    $"Full table scan on token_samples ({stage}): " + string.Join("; ", steps));
                Expect(!steps.Any(s => s.Contains("ix_token_samples_session_time", StringComparison.Ordinal)
                        && !s.Contains("observed_at=?", StringComparison.Ordinal)),
                    $"Branch 4 still scanned entire session via ix_token_samples_session_time ({stage}): " + string.Join("; ", steps));
                Expect(steps.Any(s => s.Contains("ix_token_samples_codex_ordinal", StringComparison.Ordinal)
                        && s.Contains("token_ordinal=?", StringComparison.Ordinal)),
                    $"Branch 4 did not seek via ix_token_samples_codex_ordinal ({stage}): " + string.Join("; ", steps));
            }

            await CheckPlanAsync("before ANALYZE");
            await using (var analyze = conn.CreateCommand())
            {
                analyze.CommandText = "ANALYZE;";
                await analyze.ExecuteNonQueryAsync();
            }
            await CheckPlanAsync("after ANALYZE");

            // Row-for-row equivalence against NOT INDEXED full scan across edge-case inputs.
            var unindexedSql = TelemetryRepository.ActiveSampleLookupSql.Replace(
                "SELECT rowid FROM token_samples WHERE",
                "SELECT rowid FROM token_samples NOT INDEXED WHERE",
                StringComparison.Ordinal);
            Expect(unindexedSql != TelemetryRepository.ActiveSampleLookupSql,
                "Reference query must disable the lookup indexes.");

            async Task<string[]> QueryRowsAsync(string sql, string keys, string times, string ordinals)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$session", sessionId);
                cmd.Parameters.AddWithValue("$epoch", TelemetryRepository.CurrentQualityEpoch);
                cmd.Parameters.AddWithValue("$keys", keys);
                cmd.Parameters.AddWithValue("$times", times);
                cmd.Parameters.AddWithValue("$ordinals", ordinals);
                var rows = new List<string>();
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var cols = Enumerable.Range(0, reader.FieldCount)
                        .Select(i => reader.IsDBNull(i) ? "<null>" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture));
                    rows.Add(string.Join("|", cols));
                }
                rows.Sort(StringComparer.Ordinal);
                return rows.ToArray();
            }

            var cases = new[]
            {
                ("[]", "[]", "[0, 42, 599]"),
                ("[]", "[]", "[null, 5, 9999]"),
                ("[]", "[]", "[null]"),
                ("[\"ek-s1-null-ord\", \"lk-s1-17\"]", $"[\"{t0.AddSeconds(700).UtcDateTime:O}\"]", "[42, 100]")
            };
            foreach (var (keys, times, ordinals) in cases)
            {
                var indexed = await QueryRowsAsync(TelemetryRepository.ActiveSampleLookupSql, keys, times, ordinals);
                var reference = await QueryRowsAsync(unindexedSql, keys, times, ordinals);
                Expect(indexed.SequenceEqual(reference),
                    $"Indexed ActiveSampleLookupSql diverged from reference for ordinals={ordinals}: indexed={indexed.Length}, ref={reference.Length}.");
            }
            Expect((await QueryRowsAsync(TelemetryRepository.ActiveSampleLookupSql, "[]", "[]", "[42]")).Length == 1,
                "Case-variant session alias ordinal lookup missed row 42.");

            // Existing v12 database missing ix_token_samples_codex_ordinal must upgrade seamlessly without bumping user_version.
            await using (var drop = conn.CreateCommand())
            {
                drop.CommandText = "DROP INDEX ix_token_samples_codex_ordinal;";
                await drop.ExecuteNonQueryAsync();
            }
            await conn.CloseAsync();
            SqliteConnection.ClearAllPools();

            await new TelemetryRepository(database).InitializeAsync(runAccountingQualityDiagnostic: false);
            await conn.OpenAsync();
            await CheckPlanAsync("after v12 fast-path upgrade");
            long schemaBefore;
            await using (var sv = conn.CreateCommand())
            {
                sv.CommandText = "PRAGMA schema_version;";
                schemaBefore = Convert.ToInt64(await sv.ExecuteScalarAsync());
            }
            await new TelemetryRepository(database).InitializeAsync(runAccountingQualityDiagnostic: false);
            await using (var sv2 = conn.CreateCommand())
            {
                sv2.CommandText = "PRAGMA schema_version;";
                var schemaAfter = Convert.ToInt64(await sv2.ExecuteScalarAsync());
                Expect(schemaAfter == schemaBefore,
                    $"Second startup altered schema_version ({schemaBefore} -> {schemaAfter}).");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            CleanupDir(root);
        }
    }

    // -------------------------------------------------------------------------
    // 4A. CodexResponseLedgerService zero-change checkpoint reload short-circuit
    // -------------------------------------------------------------------------
    public static async Task ResponseLedgerZeroChangeShortCircuitAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-ledger-");
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        var archived = Directory.CreateDirectory(Path.Combine(root, "archived_sessions")).FullName;
        var database = Path.Combine(root, "usage.db");
        const string threadId = "94000000-0000-4000-8000-000000000001";
        var file = Path.Combine(sessions, $"rollout-2026-12-26T00-00-00-{threadId}.jsonl");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);

        try
        {
            await File.WriteAllTextAsync(file, LedgerRollout(threadId, t0, "resp_1", 100));
            var repository = new TelemetryRepository(database);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            long clockMs = 1_000_000;
            var metrics = new RuntimeOperationMetrics();
            var service = new CodexResponseLedgerService(repository, [sessions, archived])
            {
                ColdFileTiering = true,
                MonotonicMilliseconds = () => clockMs,
                Metrics = metrics
            };

            long CheckpointReads() => metrics.Snapshot().Operations
                .FirstOrDefault(static op => op.Operation == "response_ledger.checkpoints")?.Count ?? 0;

            // Sweep 1 (initial full): loads checkpoints once and books resp_1.
            var (s1, f1) = await service.SweepLoopStepAsync();
            Expect(f1 && s1.ResponsesInserted == 1 && CheckpointReads() == 1,
                $"Initial full sweep unexpected: full={f1}, inserted={s1.ResponsesInserted}, reads={CheckpointReads()}.");

            // Sweeps 2, 3, 4 (three more 10s full sweeps with zero change): must NOT reload checkpoint table!
            for (var i = 0; i < 3; i++)
            {
                clockMs += 11_000;
                var (s, f) = await service.SweepLoopStepAsync();
                Expect(f && s.FilesRead == 0 && s.FilesFailed == 0,
                    $"Zero-change full sweep #{i + 2} did unexpected work: full={f}, read={s.FilesRead}, failed={s.FilesFailed}.");
            }
            var readsAfterIdleFulls = CheckpointReads();
            Console.WriteLine($"[r46-p2] CodexResponseLedgerService checkpoint table loads across 4 full sweeps={readsAfterIdleFulls}");
            Expect(readsAfterIdleFulls == 1,
                $"CodexResponseLedgerService reloaded full checkpoint table on unchanged 10s full sweeps: count={readsAfterIdleFulls}.");

            // Append a new response -> hot sweep + next full sweep must book it immediately without reloading checkpoint table.
            await File.AppendAllTextAsync(file, LedgerResponseAppend(threadId, t0.AddMinutes(1), "resp_2", 50));
            clockMs += 1_000;
            var (hot, hotFull) = await service.SweepLoopStepAsync();
            Expect(!hotFull && hot.ResponsesInserted == 1,
                $"Appended response was not booked on hot sweep: full={hotFull}, inserted={hot.ResponsesInserted}.");
            clockMs += 11_000;
            var (afterAppendFull, isFull) = await service.SweepLoopStepAsync();
            Expect(isFull && afterAppendFull.FilesRead == 0 && CheckpointReads() == 1,
                $"Post-append full sweep reloaded checkpoint table or reread completed file: read={afterAppendFull.FilesRead}, cpReads={CheckpointReads()}.");

            // Corrupt archive causes read failure -> checkpoint table MUST reload to stay consistent.
            await File.WriteAllBytesAsync(Path.Combine(archived, "rollout-corrupt.jsonl.zst"), [0x28, 0xB5, 0x2F, 0xFD]);
            clockMs += 11_000;
            var (failSweep, failFull) = await service.SweepLoopStepAsync();
            Expect(failFull && failSweep.FilesFailed == 1 && CheckpointReads() == 2,
                $"Failed read did not trigger checkpoint table reload: failed={failSweep.FilesFailed}, cpReads={CheckpointReads()}.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            CleanupDir(root);
        }
    }

    // -------------------------------------------------------------------------
    // 4B. CodexSpeedMonitor zero-change resort short-circuit + expiry/change rebuild
    // -------------------------------------------------------------------------
    public static async Task SpeedMonitorZeroChangeShortCircuitAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-speed-");
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        var archive = Directory.CreateDirectory(Path.Combine(root, "archived_sessions")).FullName;
        const string session = "95000000-0000-4000-8000-000000000001";
        var path = Path.Combine(sessions, $"rollout-{session}.jsonl");
        var t0 = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

        try
        {
            var lines = new List<string>
            {
                SpeedLine(t0, "session_meta", new { id = session }, 0)
            };
            for (var i = 0; i < 10; i++)
            {
                var start = t0.AddSeconds(10 + i * 10);
                lines.Add(SpeedLine(start, "event_msg", new { type = "task_started" }, 1 + i * 2));
                lines.Add(SpeedUsage(start.AddSeconds(2), $"resp-{i}", 100 + i, 2 + i * 2));
            }
            // Add a future-dated sample (observed at t0 + 5 minutes) to verify future-window entry triggers rebuild.
            lines.Add(SpeedLine(t0.AddMinutes(5).AddSeconds(-2), "event_msg", new { type = "task_started" }, 100));
            lines.Add(SpeedUsage(t0.AddMinutes(5), "resp-future", 250, 101));
            await File.WriteAllLinesAsync(path, lines);
            File.SetLastWriteTimeUtc(path, t0.AddMinutes(2).UtcDateTime);

            var monitor = new CodexSpeedMonitor(sessions, archive) { ColdFileTiering = true };
            var now = t0.AddMinutes(3);
            await monitor.ScanAsync(now);
            var publishedField = typeof(CodexSpeedMonitor).GetField("_published", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("CodexSpeedMonitor._published field not found.");
            CodexSpeedSample[] GetPublishedArray()
            {
                var tuple = ((CodexSpeedSample[] Samples, bool Indexing))publishedField.GetValue(monitor)!;
                return tuple.Samples;
            }

            var initialSamples = GetPublishedArray();
            Expect(initialSamples.Length == 10, $"Expected 10 initial speed samples, got {initialSamples.Length}.");

            // 5 consecutive 2s zero-change ticks: must reuse the exact same published array without resorting!
            for (var tick = 1; tick <= 5; tick++)
            {
                await monitor.ScanAsync(now.AddSeconds(tick * 2));
                var current = GetPublishedArray();
                Expect(ReferenceEquals(initialSamples, current),
                    $"CodexSpeedMonitor rebuilt and resorted speed samples on unchanged tick #{tick}.");
            }
            Console.WriteLine("[r46-p2] CodexSpeedMonitor reused published sample array across 5 zero-change ticks.");

            // Advancing past future sample timestamp must rebuild and include resp-future.
            var afterFuture = t0.AddMinutes(5).AddSeconds(1);
            await monitor.ScanAsync(afterFuture);
            var withFuture = GetPublishedArray();
            Expect(!ReferenceEquals(initialSamples, withFuture) && withFuture.Length == 11,
                $"Future sample did not enter published array when clock passed its timestamp (count={withFuture.Length}).");

            // Appending a new timed response must rebuild immediately.
            var newStart = afterFuture.AddSeconds(2);
            await File.AppendAllTextAsync(path,
                SpeedLine(newStart, "event_msg", new { type = "task_started" }, 102) + "\n"
                + SpeedUsage(newStart.AddSeconds(2), "resp-live", 300, 103) + "\n");
            File.SetLastWriteTimeUtc(path, newStart.AddSeconds(2).UtcDateTime);
            await monitor.ScanAsync(newStart.AddSeconds(3));
            var afterAppend = GetPublishedArray();
            Expect(afterAppend.Length == 12 && afterAppend[^1].OutputTokens == 300,
                $"Live append was not reflected immediately (count={afterAppend.Length}).");

            // Advancing past 7-day expiry of oldest sample (t0 + 12s) must rebuild and evict it.
            var afterExpiry = t0.AddDays(7).AddSeconds(15);
            await monitor.ScanAsync(afterExpiry);
            var expired = GetPublishedArray();
            Expect(expired.Length < afterAppend.Length && expired[0].ObservedAt >= afterExpiry - TimeSpan.FromDays(7),
                $"Expired 7-day sample remained in published array (count={expired.Length}, earliest={expired[0].ObservedAt:O}).");

            // Stepping clock backward must rebuild accurately.
            await monitor.ScanAsync(t0.AddSeconds(30));
            var rolledBack = GetPublishedArray();
            Expect(rolledBack.All(s => s.ObservedAt <= t0.AddSeconds(30)),
                "Clock rollback left future samples in published array.");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    // -------------------------------------------------------------------------
    // 4C. CodexQuotaHistoryBackfill zero-change source_diagnostics write short-circuit
    // -------------------------------------------------------------------------
    public static async Task QuotaHistoryZeroChangeDiagnosticShortCircuitAsync()
    {
        var root = CreateTempDir("tokenscope-r46-p2-quota-diag-");
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        var database = Path.Combine(root, "spec.db");
        var path = Path.Combine(sessions, "rollout-96000000-0000-4000-8000-000000000001.jsonl");
        var at = DateTimeOffset.UtcNow.AddHours(-2);

        try
        {
            await File.WriteAllTextAsync(path, QuotaLine(at, 20) + "\n" + QuotaLine(at.AddMinutes(1), 35) + "\n");
            var repository = new TelemetryRepository(database);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var options = new HistoryBackfillOptions
            {
                SessionsRoot = sessions,
                Enabled = true,
                OnlyWhenIdle = false,
                MinimumFileAge = TimeSpan.Zero,
                DelayBetweenChunksMilliseconds = 0
            };
            var backfill = new CodexQuotaHistoryBackfill(new CodexEventParser(), repository);

            await using var conn = new SqliteConnection($"Data Source={database};Pooling=False");
            await conn.OpenAsync();
            await using (var setup = conn.CreateCommand())
            {
                setup.CommandText = """
                    CREATE TABLE diag_write_audit (id INTEGER PRIMARY KEY AUTOINCREMENT, op TEXT NOT NULL);
                    CREATE TRIGGER audit_diag_update AFTER UPDATE ON source_diagnostics
                    WHEN NEW.source_id = 'codex-quota-history'
                    BEGIN INSERT INTO diag_write_audit(op) VALUES ('update'); END;
                    CREATE TRIGGER audit_diag_insert AFTER INSERT ON source_diagnostics
                    WHEN NEW.source_id = 'codex-quota-history'
                    BEGIN INSERT INTO diag_write_audit(op) VALUES ('insert'); END;
                    """;
                await setup.ExecuteNonQueryAsync();
            }

            async Task<long> AuditWritesAsync()
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM diag_write_audit;";
                return Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }

            async Task CheckDiagnosticAsync(int restored, long expectedWrites)
            {
                var diagnostic = (await repository.GetDiagnosticsAsync()).Single(d => d.SourceId == "codex-quota-history");
                var writes = await AuditWritesAsync();
                Expect(diagnostic.ParsedEvents == restored
                    && diagnostic.Message.Contains($"restored {restored} actual rate-limit observations in this batch", StringComparison.Ordinal)
                    && writes == expectedWrites,
                    $"Expected restored {restored} after {expectedWrites} writes, got {writes} writes and '{diagnostic.Message}'.");
            }

            var first = await backfill.RunBatchAsync(options, isSystemIdle: true);
            Expect(first.Complete && first.QuotaSamples == 2,
                $"Initial quota backfill failed: complete={first.Complete}, samples={first.QuotaSamples}.");
            await CheckDiagnosticAsync(2, 1);

            // Clear the last nonzero count once, then leave the diagnostic unchanged.
            var idle1 = await backfill.RunBatchAsync(options, isSystemIdle: true);
            await CheckDiagnosticAsync(0, 2);
            var idle2 = await backfill.RunBatchAsync(options, isSystemIdle: true);
            Expect(idle1.Complete && idle2.Complete && idle1.QuotaSamples == 0 && idle2.QuotaSamples == 0,
                "Idle quota backfill batches did unexpected work.");
            await CheckDiagnosticAsync(0, 2);

            // Real append -> MUST update source_diagnostics!
            await File.AppendAllTextAsync(path, QuotaLine(at.AddMinutes(2), 50) + "\n");
            var appended = await backfill.RunBatchAsync(options, isSystemIdle: true);
            Expect(appended.Complete && appended.QuotaSamples == 1, "Real quota append was not restored.");
            await CheckDiagnosticAsync(1, 3);

            // Continuity break -> MUST update source_diagnostics to partial!
            var content = await File.ReadAllTextAsync(path);
            await File.WriteAllTextAsync(path, content.Replace("used_percent\":20", "used_percent\":99", StringComparison.Ordinal));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            var broken = await backfill.RunBatchAsync(options, isSystemIdle: true);
            var diag = (await repository.GetDiagnosticsAsync()).Single(d => d.SourceId == "codex-quota-history");
            Expect(!broken.Complete && broken.SourceFailures > 0 && diag.State == "partial" && await AuditWritesAsync() == 4,
                $"Continuity failure did not update source_diagnostics to partial: state={diag.State}, writes={await AuditWritesAsync()}.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            CleanupDir(root);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IoCounters ioCounters);

    private static long ReadProcessLogicalReadBytes()
    {
        if (OperatingSystem.IsLinux())
        {
            foreach (var line in File.ReadLines("/proc/self/io"))
            {
                if (line.StartsWith("rchar:", StringComparison.Ordinal))
                {
                    return long.Parse(line.AsSpan("rchar:".Length).Trim(), System.Globalization.CultureInfo.InvariantCulture);
                }
            }

            throw new InvalidOperationException("/proc/self/io did not contain rchar.");
        }

        if (OperatingSystem.IsWindows())
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            if (!GetProcessIoCounters(proc.Handle, out var counters))
                throw new InvalidOperationException("GetProcessIoCounters failed.");
            return checked((long)counters.ReadTransferCount);
        }

        throw new PlatformNotSupportedException("Process logical read counter is supported on Linux and Windows.");
    }

    private static byte[] CreateLineContent(int length, int seed)
    {
        var bytes = new byte[length];
        var random = new Random(seed);
        for (var i = 0; i < length; i++) bytes[i] = (byte)('A' + random.Next(26));
        for (var i = 63; i < length - 1; i += 64) bytes[i] = (byte)'\n';
        bytes[^1] = (byte)'\n';
        return bytes;
    }

    private static void AppendBytes(string path, byte[] data)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(0, SeekOrigin.End);
        stream.Write(data);
    }

    private static void RewriteByteInPlace(string path, long offset)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        stream.Position = offset;
        var b = stream.ReadByte();
        Expect(b >= 0, "Cannot read byte to rewrite.");
        var replacement = b is >= 'a' and <= 'z' or >= 'A' and <= 'Z' ? (byte)(b ^ 0x20)
            : b == '1' ? (byte)'2' : (byte)'1';
        stream.Position = offset;
        stream.WriteByte(replacement);
    }

    private static async Task RewriteSameLengthPreserveTimeAsync(
        string path, string oldLine, string newLine, CancellationToken ct)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        var content = await File.ReadAllTextAsync(path, ct);
        var replaced = content.Replace(oldLine, newLine, StringComparison.Ordinal);
        Expect(replaced != content && Encoding.UTF8.GetByteCount(replaced) == Encoding.UTF8.GetByteCount(content),
            "Same-length rewrite fixture invalid.");
        await File.WriteAllTextAsync(path, replaced, ct);
        File.SetLastWriteTimeUtc(path, stamp);
    }

    private static string MetaLine(string sessionId, DateTimeOffset timestamp) =>
        JsonSerializer.Serialize(new
        {
            timestamp,
            type = "session_meta",
            payload = new { id = sessionId, cwd = @"C:\workspace", cli_version = "1.2.3" }
        });

    private static string IgnoredLine(DateTimeOffset timestamp, char ch, int size) =>
        JsonSerializer.Serialize(new
        {
            timestamp,
            type = "response_item",
            payload = new { type = "reasoning", summary = new string(ch, size) }
        });

    private static string TokenLine(DateTimeOffset timestamp, long total, long? last = null)
    {
        var lastVal = last ?? total;
        return JsonSerializer.Serialize(new
        {
            timestamp,
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    last_token_usage = new { input_tokens = lastVal, cached_input_tokens = 0, cache_write_input_tokens = 0, output_tokens = 0, reasoning_output_tokens = 0, total_tokens = lastVal },
                    total_token_usage = new { input_tokens = total, cached_input_tokens = 0, cache_write_input_tokens = 0, output_tokens = 0, reasoning_output_tokens = 0, total_tokens = total },
                    model_context_window = 1000
                },
                rate_limits = new { plan_type = "pro", primary = new { used_percent = 10, window_minutes = 300 } }
            }
        });
    }

    private static string RateLimitMetaLine(string threadId) =>
        "{\"timestamp\":\"2026-12-26T00:00:00.000Z\",\"type\":\"session_meta\",\"payload\":{\"id\":\""
        + threadId + "\",\"session_id\":\"" + threadId + "\",\"cwd\":\"C:\\\\fixture\"}}";

    private static string RateLimitTokenLine(long ordinal, string timestamp, double usedPercent) =>
        "{\"timestamp\":\"" + timestamp + "\",\"type\":\"event_msg\",\"ordinal\":" + ordinal
        + ",\"payload\":{\"type\":\"token_count\",\"info\":null,\"rate_limits\":{\"limit_id\":\"codex\",\"limit_name\":null,\"plan_type\":\"pro\","
        + "\"primary\":{\"used_percent\":" + usedPercent.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + ",\"window_minutes\":10080,\"resets_at\":1797000000},\"secondary\":null,"
        + "\"credits\":{\"has_credits\":true,\"unlimited\":false,\"balance\":\"95.0\"},"
        + "\"individual_limit\":null,\"rate_limit_reached_type\":null,\"spend_control_reached\":null}}}";

    private static string LedgerRollout(string threadId, DateTimeOffset t0, string responseId, long total) =>
        string.Join("\n",
            JsonSerializer.Serialize(new { timestamp = t0.ToString("O"), ordinal = 0, type = "session_meta", payload = new { id = threadId, session_id = threadId, thread_source = "user", model_provider = "openai", originator = "spec" } }),
            JsonSerializer.Serialize(new { timestamp = t0.AddSeconds(1).ToString("O"), ordinal = 1, type = "event_msg", payload = new { type = "thread_settings_applied", thread_id = threadId, thread_settings = new { model = "gpt-5", service_tier = "default" } } }),
            JsonSerializer.Serialize(new { timestamp = t0.AddSeconds(2).ToString("O"), ordinal = 2, type = "turn_context", payload = new { turn_id = "turn-1", model = "gpt-5" } }),
            LedgerResponseRecord(threadId, t0.AddSeconds(3), 3, responseId, total)) + "\n";

    private static string LedgerResponseAppend(string threadId, DateTimeOffset at, string responseId, long total) =>
        LedgerResponseRecord(threadId, at, 4, responseId, total) + "\n";

    private static string LedgerResponseRecord(string threadId, DateTimeOffset at, long ordinal, string responseId, long total) =>
        JsonSerializer.Serialize(new
        {
            timestamp = at.ToString("O"),
            ordinal,
            type = "token_usage_record",
            payload = new
            {
                response_id = responseId,
                thread_id = threadId,
                root_thread_id = threadId,
                turn_id = "turn-1",
                model = "gpt-5",
                usage = new { input_tokens = total, cached_input_tokens = 0, output_tokens = 0, reasoning_output_tokens = 0, total_tokens = total }
            }
        });

    private static string SpeedLine(DateTimeOffset at, string type, object payload, long ordinal) =>
        JsonSerializer.Serialize(new { timestamp = at.ToString("O"), type, payload, ordinal });

    private static string SpeedUsage(DateTimeOffset at, string id, long output, long ordinal) =>
        SpeedLine(at, "token_usage_record", new { response_id = id, usage = new { output_tokens = output } }, ordinal);

    private static string QuotaLine(DateTimeOffset at, double used) =>
        JsonSerializer.Serialize(new
        {
            timestamp = at.ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = (object?)null,
                rate_limits = new
                {
                    limit_id = (string?)null,
                    primary = new { used_percent = used, window_minutes = 10080, resets_at = at.AddDays(2).ToUnixTimeSeconds() },
                    plan_type = "pro"
                }
            }
        });

    private static async Task ExpectThrowsAsync<TException>(Func<Task> action, string message)
        where TException : Exception
    {
        try { await action(); }
        catch (TException) { return; }
        throw new InvalidOperationException(message);
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch { }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

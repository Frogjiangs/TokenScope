using TokenScope.Core.History;
using TokenScope.Core.IO;

internal static class IncrementalVerificationSpecs
{
    private const int BlockBytes = SourceContinuityFingerprint.Version2BlockBytes;
    private const int PrefixLength = 5 * BlockBytes / 2; // 2.5 MiB
    private const int FirstAppendLength = 700 * 1024;
    private const int SecondAppendLength = 1600 * 1024;
    private static readonly TimeSpan FullProofInterval = TimeSpan.FromMinutes(10);

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // Letter bytes with an LF every 64 bytes and at the end, so every append boundary ends in LF
    // and the bytes chosen for in-place rewrites are letters, never line breaks.
    private static byte[] CreateContent(int length, int seed)
    {
        var bytes = new byte[length];
        var random = new Random(seed);
        for (var index = 0; index < length; index++)
        {
            bytes[index] = (byte)('A' + random.Next(26));
        }

        for (var index = 63; index < length - 1; index += 64)
        {
            bytes[index] = (byte)'\n';
        }

        bytes[^1] = (byte)'\n';
        return bytes;
    }

    private static void AppendBytes(string path, byte[] data)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(0, SeekOrigin.End);
        stream.Write(data);
    }

    private static void RewriteByte(string path, long offset)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);
        stream.Position = offset;
        var original = stream.ReadByte();
        Expect(
            original != -1
                && ((original >= 'A' && original <= 'Z')
                    || (original >= 'a' && original <= 'z')),
            "The fixture byte to rewrite must be a letter.");
        stream.Position = offset;
        stream.WriteByte((byte)(original ^ 0x20));
    }

    private static async Task<string> ComputeExpectedProofAsync(
        DirectoryInfo expectedDirectory,
        string name,
        byte[] prefix,
        byte[] appended)
    {
        var combined = new byte[prefix.Length + appended.Length];
        prefix.CopyTo(combined, 0);
        appended.CopyTo(combined, prefix.Length);
        var path = Path.Combine(expectedDirectory.FullName, name);
        File.WriteAllBytes(path, combined);
        return await SourceContinuityFingerprint.ComputeAsync(path, combined.Length);
    }

    private static async Task VerifyPassesAsync(ActivePrefixRead reader, long boundary, string proof)
    {
        var witness = await reader.VerifyAsync(boundary, proof, discard: false, CancellationToken.None);
        witness();
    }

    private static async Task ExpectInvalidDataAsync(
        ActivePrefixRead reader,
        long boundary,
        string proof,
        string message)
    {
        try
        {
            await reader.VerifyAsync(boundary, proof, discard: false, CancellationToken.None);
        }
        catch (InvalidDataException)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    public static async Task WithoutCacheAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var content = CreateContent(PrefixLength, 1);
            File.WriteAllBytes(path, content);
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, content.Length);
            var otherPath = Path.Combine(home.FullName, "other.jsonl");
            var other = CreateContent(PrefixLength, 2);
            File.WriteAllBytes(otherPath, other);
            var wrongProof = await SourceContinuityFingerprint.ComputeAsync(otherPath, other.Length);

            await using (var reader = new ActivePrefixRead(path))
            {
                await VerifyPassesAsync(reader, content.Length, proof);
            }

            await using (var reader = new ActivePrefixRead(path))
            {
                await ExpectInvalidDataAsync(
                    reader,
                    content.Length,
                    wrongProof,
                    "A wrong proof must throw InvalidDataException without a cache.");
            }
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task FirstCheckProvesWholePrefixAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var content = CreateContent(PrefixLength, 1);
            File.WriteAllBytes(path, content);
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, content.Length);
            var cache = new VerifiedPrefixCache(FullProofInterval);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, content.Length, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                $"The first cached check must prove the whole prefix (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task AppendsUseIncrementalProofsAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 1);
            var firstAppend = CreateContent(FirstAppendLength, 2);
            var secondAppend = CreateContent(SecondAppendLength, 3);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var boundary = (long)prefix.Length;
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "The first cached check must prove the whole prefix.");

            AppendBytes(path, firstAppend);
            boundary += firstAppend.Length;
            proof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 1,
                $"The first append must verify incrementally (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");

            AppendBytes(path, secondAppend);
            boundary += secondAppend.Length;
            proof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 2,
                $"The second append must verify incrementally (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task SameBoundaryCheckIsIncrementalAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 1);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var boundary = (long)prefix.Length;
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "The first cached check must prove the whole prefix.");

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 1,
                $"Repeating the same boundary must count as incremental (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task AppendedMismatchIsRejectedAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 1);
            var firstAppend = CreateContent(FirstAppendLength, 2);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, prefix.Length, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "The first cached check must prove the whole prefix.");

            AppendBytes(path, firstAppend);
            var boundary = (long)prefix.Length + firstAppend.Length;
            var expectedProof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);
            RewriteByte(path, (long)prefix.Length + 4096);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await ExpectInvalidDataAsync(
                    reader,
                    boundary,
                    expectedProof,
                    "A changed byte in the appended region must throw InvalidDataException.");
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "A failed check must not record a proof.");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task RewrittenTrailingBlockFallsBackToFullProofAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var expectedDirectory = home.CreateSubdirectory("expected");
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 1);
            var firstAppend = CreateContent(FirstAppendLength, 2);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, prefix.Length, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "The first cached check must prove the whole prefix.");

            // Rewrite inside the trailing partial 1 MiB block that the remembered boundary sits in.
            RewriteByte(path, prefix.Length - 100);
            AppendBytes(path, firstAppend);
            var boundary = (long)prefix.Length + firstAppend.Length;
            var expectedProof = await ComputeExpectedProofAsync(
                expectedDirectory,
                "expected.bin",
                prefix,
                firstAppend);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await ExpectInvalidDataAsync(
                    reader,
                    boundary,
                    expectedProof,
                    "Rewriting the trailing partial block must fall back to the whole-prefix proof and fail.");
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "A failed fallback must not record a proof.");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task EarlyBlockRewriteWaitsForFullProofIntervalAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var clock = TimeSpan.Zero;
            var expectedDirectory = home.CreateSubdirectory("expected");
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 1);
            var firstAppend = CreateContent(FirstAppendLength, 2);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval, () => clock);
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, prefix.Length, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "The first cached check must prove the whole prefix.");

            // Rewrite the first 1 MiB block, which incremental verification does not re-read.
            RewriteByte(path, 4096);
            AppendBytes(path, firstAppend);
            var boundary = (long)prefix.Length + firstAppend.Length;
            var expectedProof = await ComputeExpectedProofAsync(
                expectedDirectory,
                "expected.bin",
                prefix,
                firstAppend);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, expectedProof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 1,
                $"An early-block rewrite must pass incrementally before the full proof is due (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");

            clock += FullProofInterval + TimeSpan.FromSeconds(1);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await ExpectInvalidDataAsync(
                    reader,
                    boundary,
                    expectedProof,
                    "Once the full proof is due the early-block rewrite must throw InvalidDataException.");
            }
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task ElapsedIntervalRepeatsFullProofAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var clock = TimeSpan.Zero;
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 1);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval, () => clock);
            var boundary = (long)prefix.Length;
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "The first cached check must prove the whole prefix.");

            clock += FullProofInterval + TimeSpan.FromSeconds(1);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 2 && cache.IncrementalProofs == 0,
                $"An elapsed interval must repeat the whole-prefix proof (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task BackwardClockIsTreatedAsDueAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var clock = TimeSpan.FromMinutes(5);
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 1);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval, () => clock);
            var boundary = (long)prefix.Length;
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "The first cached check must prove the whole prefix.");

            clock = TimeSpan.FromMinutes(4);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 2 && cache.IncrementalProofs == 0,
                $"A backward clock step must repeat the whole-prefix proof (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task FileIdentityChangeForcesFullProofAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 1);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var boundary = (long)prefix.Length;
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);

            // Keep the first handle open across the delete so the recreated file gets a new identity.
            await using var first = new ActivePrefixRead(path, cache, "history");
            await VerifyPassesAsync(first, boundary, proof);
            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "The first cached check must prove the whole prefix.");

            File.Delete(path);
            File.WriteAllBytes(path, prefix);
            await using (var second = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(second, boundary, proof);
            }

            Expect(
                cache.FullProofs == 2 && cache.IncrementalProofs == 0,
                $"A changed file identity must force a whole-prefix proof (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task BoundaryBehindVerifiedPrefixForcesFullProofAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 1);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, prefix.Length, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "The first cached check must prove the whole prefix.");

            var smallerBoundary = (long)BlockBytes;
            var smallerProof = await SourceContinuityFingerprint.ComputeAsync(path, smallerBoundary);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, smallerBoundary, smallerProof);
            }

            Expect(
                cache.FullProofs == 2 && cache.IncrementalProofs == 0,
                $"A boundary before the remembered offset must force a whole-prefix proof (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task LanesShareVerifiedPrefixAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 1);
            var firstAppend = CreateContent(FirstAppendLength, 2);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var boundary = (long)prefix.Length;
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "The history lane must prove the whole prefix on first use.");

            await using (var reader = new ActivePrefixRead(path, cache, "quota-history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 1,
                $"The quota-history lane must share the history lane's verified prefix for the same file (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");

            AppendBytes(path, firstAppend);
            boundary += firstAppend.Length;
            proof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 2,
                $"The history lane must verify incrementally after the shared proof (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");

            await using (var reader = new ActivePrefixRead(path, cache, "quota-history"))
            {
                await VerifyPassesAsync(reader, boundary, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 3,
                $"The quota-history lane must reuse the shared extended proof (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static async Task FailedCheckForgetsPrefixAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 1);
            var firstAppend = CreateContent(FirstAppendLength, 2);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);

            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, prefix.Length, proof);
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "The first cached check must prove the whole prefix.");

            AppendBytes(path, firstAppend);
            var boundary = (long)prefix.Length + firstAppend.Length;
            var expectedProof = await SourceContinuityFingerprint.ComputeAsync(path, boundary);
            var changedOffset = (long)prefix.Length + 4096;
            RewriteByte(path, changedOffset);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await ExpectInvalidDataAsync(
                    reader,
                    boundary,
                    expectedProof,
                    "A changed byte in the appended region must throw InvalidDataException.");
            }

            Expect(
                cache.FullProofs == 1 && cache.IncrementalProofs == 0,
                "A failed check must not record a proof.");

            // Toggling the letter's case twice restores the content the proof was computed from.
            RewriteByte(path, changedOffset);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, boundary, expectedProof);
            }

            Expect(
                cache.FullProofs == 2 && cache.IncrementalProofs == 0,
                $"A failed check must forget the prefix so the next check proves the whole prefix (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    // Review R1-1: the same boundary is not taken on trust; the bytes before it are read again.
    public static async Task SameBoundaryNoticesRewrittenTrailingBlockAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 21);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, prefix.Length, proof);
            }

            RewriteByte(path, prefix.Length - 100);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await ExpectInvalidDataAsync(reader, prefix.Length, proof,
                    "A rewritten trailing block must fail the check at the same boundary.");
            }
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    // Review R1-1: when the read itself fails on a rewritten trailing block, the source is declared
    // invalid at once; the failure is not mistaken for a transient read error.
    public static async Task ReadFailureAfterRewriteIsInvalidatedAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 22);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, prefix.Length, proof);
            }

            RewriteByte(path, prefix.Length - 100);
            AppendBytes(path, CreateContent(FirstAppendLength, 23));
            var options = new HistoryBackfillOptions { SessionsRoot = home.FullName, Enabled = true }.Normalize();
            var previous = new TokenScope.Core.Domain.SourceContinuityMarker(
                "history", path, prefix.Length, proof, DateTimeOffset.UtcNow);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                try
                {
                    await reader.ReadAsync(prefix.Length, reader.Length, options, previous,
                        discard: false, nonToken: false, CancellationToken.None);
                }
                catch (InvalidDataException)
                {
                    return;
                }
                catch (IOException)
                {
                    throw new InvalidOperationException(
                        "A rewritten trailing block was reported as a read failure instead of invalidating the source.");
                }

                throw new InvalidOperationException("Reading past a rewritten trailing block must not succeed.");
            }
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    // Review R1-2: a boundary on an exact 1 MiB multiple leaves no partial block to re-read; the
    // 64 KB witness before the boundary still notices a rewrite there.
    public static async Task AlignedBoundaryStillHasAWitnessAsync()
    {
        await CheckAlignedWitnessAsync(FirstAppendLength, 1000);
        // The changed byte is just inside the previous witness and outside
        // the new one. A combined read must still check the old-only span.
        await CheckAlignedWitnessAsync(1024, 65530);
    }

    private static async Task CheckAlignedWitnessAsync(int length, int fromEnd)
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var expectedDirectory = home.CreateSubdirectory("expected");
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(2 * BlockBytes, 24);
            var appended = CreateContent(length, 25);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, prefix.Length, proof);
            }

            RewriteByte(path, prefix.Length - fromEnd);
            AppendBytes(path, appended);
            var expectedProof = await ComputeExpectedProofAsync(expectedDirectory, "expected.bin", prefix, appended);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await ExpectInvalidDataAsync(reader, (long)prefix.Length + appended.Length, expectedProof,
                    "A rewrite within 64 KB before an aligned boundary must be noticed at the next check.");
            }
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    // A forced check is always a whole-prefix proof.
    public static async Task ForcedCheckProvesWholePrefixAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-incremental-");
        try
        {
            var path = Path.Combine(home.FullName, "session.jsonl");
            var prefix = CreateContent(PrefixLength, 26);
            File.WriteAllBytes(path, prefix);
            var cache = new VerifiedPrefixCache(FullProofInterval);
            var proof = await SourceContinuityFingerprint.ComputeAsync(path, prefix.Length);
            await using (var reader = new ActivePrefixRead(path, cache, "history"))
            {
                await VerifyPassesAsync(reader, prefix.Length, proof);
                var witness = await reader.VerifyAsync(prefix.Length, proof, discard: false, CancellationToken.None,
                    forceFull: true);
                witness();
            }

            Expect(cache.FullProofs == 2 && cache.IncrementalProofs == 0,
                $"A forced check must be a whole-prefix proof (full={cache.FullProofs}, incremental={cache.IncrementalProofs}).");
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    public static Task CacheEvictsOldestFullProofAsync()
    {
        const int capacity = 512;
        var clock = TimeSpan.Zero;
        var cache = new VerifiedPrefixCache(FullProofInterval, () => clock);
        for (var index = 0; index < capacity; index++)
        {
            clock = TimeSpan.FromMilliseconds(index);
            cache.Record($"key-{index}", "identity", index, $"v2:hash-{index}", fullProof: true);
        }

        clock = TimeSpan.FromMilliseconds(capacity);
        cache.Record("key-extra", "identity", capacity, "v2:hash-extra", fullProof: true);
        Expect(
            cache.FullProofs == capacity + 1,
            $"Every full proof must be counted (full={cache.FullProofs}).");

        Expect(
            !cache.TryGet("key-0", "identity", out _, out _),
            "The oldest full proof must be evicted beyond the cache capacity.");
        for (var index = 1; index <= capacity; index++)
        {
            var key = index < capacity ? $"key-{index}" : "key-extra";
            var expectedFingerprint = index < capacity ? $"v2:hash-{index}" : "v2:hash-extra";
            Expect(
                cache.TryGet(key, "identity", out var offset, out var fingerprint)
                    && offset == index
                    && fingerprint == expectedFingerprint,
                $"Entry {key} must remain cached after eviction.");
        }

        return Task.CompletedTask;
    }
}

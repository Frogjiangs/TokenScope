using System.Text;
using TokenScope.Core.IO;
using ZstdSharp;

internal static class RolloutLineReaderSpecs
{
    public static async Task RunAllAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tokenscope-rollout-reader", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await PlainAndCompressedMatchSharedReaderAsync(directory);
            await OversizedLinesAreReportedAndSkippedAsync(directory);
            await ResumeContinuesAtOffsetAsync(directory);
            await PrefilterSkipsDecodingAsync(directory);
            await LargeCompressedStreamIsReadIncrementallyAsync(directory);
            await TruncatedCompressedStreamFailsLoudlyAsync(directory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task PlainAndCompressedMatchSharedReaderAsync(string directory)
    {
        var content = "{\"a\":1}\r\n\n{\"b\":\"é中\"}\n{\"type\":\"event_msg\"}\n{\"partial\":";
        var plain = Path.Combine(directory, "rollout-a.jsonl");
        await File.WriteAllTextAsync(plain, content, new UTF8Encoding(false));
        var shared = await SharedJsonlReader.ReadCompleteLinesAsync(plain, 0);
        var lines = await ReadAllAsync(plain);
        Expect(lines.Select(static line => line.Text).SequenceEqual(shared.Lines),
            "Plain rollout lines differ from SharedJsonlReader lines.");
        var secondLength = Encoding.UTF8.GetByteCount("{\"b\":\"é中\"}");
        Expect(lines.Select(static line => line.ByteOffset).SequenceEqual(new long[] { 0, 10, 10 + secondLength + 1 })
               && lines[2].ByteOffset + lines[2].ByteLength + 1 == shared.LineEndOffsets[2],
            "Plain rollout byte offsets do not match the file layout / SharedJsonlReader line ends.");
        Expect(lines.Select(static line => line.LineNumber).SequenceEqual(new long[] { 1, 3, 4 }),
            "Physical line numbers must count the empty line.");
        await using (var reader = RolloutLineReader.Open(plain))
        {
            while (await reader.ReadLineAsync() is not null)
            {
            }

            Expect(reader.Offset == shared.NextOffset && reader.IncompleteTailBytes == Encoding.UTF8.GetByteCount("{\"partial\":"),
                "A plain rollout's unterminated tail must stay unread with the resume point at its start.");
        }

        var compressed = Path.Combine(directory, "rollout-a.jsonl.zst");
        // Two concatenated frames, split inside a line, decode as one stream.
        var bytes = Encoding.UTF8.GetBytes(content + "}\n");
        var split = 9;
        await File.WriteAllBytesAsync(compressed, Compress(bytes[..split]).Concat(Compress(bytes[split..])).ToArray());
        var decoded = await ReadAllAsync(compressed);
        Expect(decoded.Select(static line => line.Text).SequenceEqual(shared.Lines.Append("{\"partial\":}")),
            "Multi-frame .jsonl.zst lines differ from the plain lines.");
        Expect(RolloutLineReader.GetLogicalJsonlPath(compressed) == plain, "Logical path must strip only .zst.");

        var unterminated = Path.Combine(directory, "rollout-b.jsonl.zst");
        await File.WriteAllBytesAsync(unterminated, Compress(Encoding.UTF8.GetBytes("{\"x\":1}\n{\"y\":2}")));
        var finalLine = await ReadAllAsync(unterminated);
        Expect(finalLine.Count == 2 && finalLine[1].Text == "{\"y\":2}",
            "A finished .jsonl.zst archive must return its unterminated final line.");
    }

    private static async Task OversizedLinesAreReportedAndSkippedAsync(string directory)
    {
        var huge = "{\"type\":\"compacted\",\"payload\":\"" + new string('x', 5000) + "\"}";
        var content = "{\"n\":1}\n" + huge + "\n{\"n\":2}\n" + huge + "\n{\"n\":3}\n";
        var path = Path.Combine(directory, "rollout-c.jsonl.zst");
        await File.WriteAllBytesAsync(path, Compress(Encoding.UTF8.GetBytes(content)));
        var reported = new List<RolloutOversizedLine>();
        var options = new RolloutReadOptions { MaxLineBytes = 1024, BufferBytes = 4096, OnOversizedLine = reported.Add };
        var lines = await ReadAllAsync(path, options);
        Expect(lines.Select(static line => line.Text).SequenceEqual(new[] { "{\"n\":1}", "{\"n\":2}", "{\"n\":3}" }),
            "Lines after an oversized line must still be returned.");
        Expect(reported.Count == 2
               && reported[0].LineNumber == 2
               && reported[0].ByteOffset == 8
               && reported[0].ByteLength == Encoding.UTF8.GetByteCount(huge)
               && reported[0].RecordType == "compacted"
               && reported[1].LineNumber == 4,
            "Oversized lines must be reported with line number, offset, length and head record type.");

        // Default 16 MiB limit with a 17 MiB line, streamed through small buffers.
        var big = "{\"type\":\"response_item\",\"payload\":\"" + new string('y', 17 * 1024 * 1024) + "\"}";
        var bigPath = Path.Combine(directory, "rollout-d.jsonl.zst");
        await File.WriteAllBytesAsync(bigPath, Compress(Encoding.UTF8.GetBytes("{\"n\":1}\n" + big + "\n{\"n\":2}\n")));
        var bigReported = new List<RolloutOversizedLine>();
        var bigLines = await ReadAllAsync(bigPath, new RolloutReadOptions { OnOversizedLine = bigReported.Add });
        Expect(bigLines.Count == 2 && bigReported.Count == 1 && bigReported[0].RecordType == "response_item"
               && bigReported[0].ByteLength == big.Length,
            "A >16 MiB line must be reported and skipped without losing later lines.");
    }

    private static async Task ResumeContinuesAtOffsetAsync(string directory)
    {
        var content = string.Concat(Enumerable.Range(1, 50).Select(static index => $"{{\"i\":{index}}}\n"));
        var plain = Path.Combine(directory, "rollout-e.jsonl");
        await File.WriteAllTextAsync(plain, content);
        var compressed = plain + ".zst";
        await File.WriteAllBytesAsync(compressed, Compress(Encoding.UTF8.GetBytes(content)));
        foreach (var path in new[] { plain, compressed })
        {
            long offset;
            long lineNumber;
            await using (var first = RolloutLineReader.Open(path))
            {
                for (var index = 0; index < 20; index++)
                {
                    _ = await first.ReadLineAsync();
                }

                offset = first.Offset;
                lineNumber = first.LinesRead;
            }

            var rest = await ReadAllAsync(path, new RolloutReadOptions { StartOffset = offset, StartLineNumber = lineNumber });
            Expect(rest.Count == 30 && rest[0].Text == "{\"i\":21}" && rest[0].LineNumber == 21 && rest[0].ByteOffset == offset,
                $"Resuming {Path.GetExtension(path)} at a line offset must continue with the next line.");
        }
    }

    private static async Task PrefilterSkipsDecodingAsync(string directory)
    {
        var path = Path.Combine(directory, "rollout-f.jsonl");
        await File.WriteAllTextAsync(path, "{\"type\":\"response_item\"}\n{\"payload\":{\"type\":\"token_count\"}}\n{\"x\":1}\n");
        await using var reader = RolloutLineReader.Open(path, new RolloutReadOptions
        {
            Prefilter = static line => line.IndexOf("\"token_count\""u8) >= 0
        });
        var accepted = new List<RolloutLine>();
        while (await reader.ReadLineAsync() is { } line)
        {
            accepted.Add(line);
        }

        Expect(accepted.Count == 1 && accepted[0].LineNumber == 2 && reader.FilteredLines == 2 && reader.LinesRead == 3,
            "Prefiltered lines must be counted but not returned.");
    }

    private static async Task LargeCompressedStreamIsReadIncrementallyAsync(string directory)
    {
        var path = Path.Combine(directory, "rollout-g.jsonl.zst");
        var line = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"pad\":\"" + new string('z', 1000) + "\"}}\n";
        const int count = 40_000; // ~41 MB decoded
        await using (var output = File.Create(path))
        await using (var compressor = new CompressionStream(output, 3))
        {
            var bytes = Encoding.UTF8.GetBytes(line);
            for (var index = 0; index < count; index++)
            {
                await compressor.WriteAsync(bytes);
            }
        }

        long lines = 0;
        await using var reader = RolloutLineReader.Open(path);
        while (await reader.ReadLineAsync() is not null)
        {
            lines++;
        }

        Expect(lines == count && reader.Offset == (long)count * Encoding.UTF8.GetByteCount(line),
            "A large .jsonl.zst must stream every line with exact decoded offsets.");
    }

    private static async Task TruncatedCompressedStreamFailsLoudlyAsync(string directory)
    {
        var path = Path.Combine(directory, "rollout-h.jsonl.zst");
        var compressed = Compress(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 2000).Select(static index => $"{{\"i\":{index},\"r\":\"{Guid.NewGuid()}\"}}\n"))));
        await File.WriteAllBytesAsync(path, compressed[..(compressed.Length / 2)]);
        var failed = false;
        try
        {
            await ReadAllAsync(path);
        }
        catch (Exception exception) when (exception is IOException or ZstdException or EndOfStreamException)
        {
            failed = true;
        }

        Expect(failed, "A truncated .jsonl.zst must fail instead of silently ending early.");
    }

    private static async Task<List<RolloutLine>> ReadAllAsync(string path, RolloutReadOptions? options = null)
    {
        var lines = new List<RolloutLine>();
        await foreach (var line in RolloutLineReader.ReadLinesAsync(path, options))
        {
            lines.Add(line);
        }

        return lines;
    }

    private static byte[] Compress(byte[] data)
    {
        using var compressor = new Compressor(3);
        return compressor.Wrap(data).ToArray();
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}

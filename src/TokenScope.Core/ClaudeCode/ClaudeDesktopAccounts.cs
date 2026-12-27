using TokenScope.Core.Configuration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TokenScope.Core.ClaudeCode;

// Claude Desktop stores Code session metadata separately under account and
// organization IDs. The same transcript may be referenced by both accounts.
internal sealed class ClaudeDesktopAccounts
{
    public const string Unassigned = "unassigned";
    public static string DefaultRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data");
    private readonly Dictionary<Guid, string?> _owners = new();
    private readonly HashSet<Guid> _registeredSessions = [];

    public HashSet<string> Accounts { get; } = new(StringComparer.Ordinal);
    public HashSet<string> CurrentAccounts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, ClaudeDesktopQuotaReading> QuotaByAccount { get; } = new(StringComparer.Ordinal);

    public IEnumerable<(Guid Session, string Account)> RegisteredOwners => _owners
        .Where(entry => entry.Value is not null && _registeredSessions.Contains(entry.Key))
        .Select(entry => (entry.Key, entry.Value!));

    public static async Task<ClaudeDesktopAccounts> ReadAsync(string root, CancellationToken token, FixtureSources? fixture = null)
    {
        var index = new ClaudeDesktopAccounts();
        if ((fixture is not null && !fixture.AllowsSourcePath(root)) || !Directory.Exists(root)) return index;
        var orgOwners = new Dictionary<Guid, string?>();
        var usageFiles = new List<string>();

        try
        {
            foreach (var profile in Directories(root))
            {
                var sessions = Path.Combine(profile, "claude-code-sessions");
                using var config = await ReadJsonAsync(Path.Combine(profile, "config.json"), token, fixture);
                var current = config is not null
                    ? ReadGuid(config.RootElement, "lastKnownAccountUuid") : null;
                if (current is { } active)
                {
                    var key = AccountKey(active);
                    index.Accounts.Add(key);
                    index.CurrentAccounts.Add(key);
                }
                if ((fixture is not null && !fixture.AllowsSourcePath(sessions)) || !Directory.Exists(sessions)) continue;
                usageFiles.Add(Path.Combine(profile, "plan-usage-history.json"));

                foreach (var accountDir in Directories(sessions))
                {
                    if (!Guid.TryParse(Path.GetFileName(accountDir), out var account)) continue;
                    var key = AccountKey(account);
                    index.Accounts.Add(key);
                    foreach (var orgDir in Directories(accountDir))
                    {
                        if (!Guid.TryParse(Path.GetFileName(orgDir), out var org)) continue;
                        foreach (var file in Directory.EnumerateFiles(fixture?.RequireSourcePath(orgDir) ?? orgDir, "*.json"))
                        {
                            token.ThrowIfCancellationRequested();
                            using var entry = await ReadJsonAsync(file, token, fixture);
                            if (entry is null) return new ClaudeDesktopAccounts();

                            var metadata = entry.RootElement;
                            if (ReadGuid(metadata, "cliSessionId") is { } id)
                            {
                                // Scheduler-only metadata is duplicated under
                                // other accounts and does not prove a login.
                                if (!orgOwners.TryAdd(org, key) && orgOwners[org] != key)
                                    orgOwners[org] = null;
                                index._registeredSessions.Add(id);
                                index.Add(id, key);
                            }
                            if (ReadGuid(metadata, "lastAssistantCliSessionId") is { } lastAssistant)
                                index.Add(lastAssistant, key);
                            if (metadata.ValueKind == JsonValueKind.Object
                                && metadata.TryGetProperty("priorCliSessionIds", out var prior)
                                && prior.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var priorId in prior.EnumerateArray())
                                    if (ReadGuid(priorId) is { } previous) index.Add(previous, key);
                            }
                        }
                    }
                }
            }
        }
        catch (IOException) { return new ClaudeDesktopAccounts(); }
        catch (UnauthorizedAccessException) { return new ClaudeDesktopAccounts(); }

        foreach (var path in usageFiles)
            await index.ReadQuotaAsync(path, orgOwners, token, fixture);
        return index;

        IEnumerable<string> Directories(string directory)
        {
            var paths = Directory.EnumerateDirectories(fixture?.RequireSourcePath(directory) ?? directory);
            return fixture is null ? paths : paths.Where(fixture.AllowsSourcePath);
        }
    }

    private async Task ReadQuotaAsync(string path, Dictionary<Guid, string?> owners, CancellationToken token, FixtureSources? fixture)
    {
        try
        {
            using var doc = await ReadJsonAsync(path, token, fixture);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("samples", out var samples)
                || samples.ValueKind != JsonValueKind.Array) return;
            var latest = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds();
            foreach (var sample in samples.EnumerateArray())
            {
                if (ReadGuid(sample, "org") is not { } org
                    || !owners.TryGetValue(org, out var account) || account is null
                    || !sample.TryGetProperty("t", out var time) || time.ValueKind != JsonValueKind.Number
                    || !time.TryGetInt64(out var epoch) || epoch <= 0 || epoch > latest
                    || !sample.TryGetProperty("u", out var usage) || usage.ValueKind != JsonValueKind.Object)
                    continue;
                var when = DateTimeOffset.FromUnixTimeMilliseconds(epoch);
                if (QuotaByAccount.TryGetValue(account, out var previous) && previous.ObservedAt >= when) continue;
                var five = ReadPercent(usage, "fh");
                var seven = ReadPercent(usage, "sd");
                if (five is not null || seven is not null)
                    QuotaByAccount[account] = new(when, five, seven);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static double? ReadPercent(JsonElement usage, string key) =>
        usage.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var percent) && percent is >= 0 and <= 100 ? percent : null;

    private void Add(Guid session, string key)
    {
        if (!_owners.TryAdd(session, key) && _owners[session] != key)
            _owners[session] = null;
    }

    private static string AccountKey(Guid account) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account.ToString("D")))).ToLowerInvariant();

    private static Guid? ReadGuid(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var field)
            ? ReadGuid(field) : null;

    private static Guid? ReadGuid(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) ? id : null;

    private static async Task<JsonDocument?> ReadJsonAsync(string path, CancellationToken token, FixtureSources? fixture)
    {
        try
        {
            await using var stream = new FileStream(fixture?.RequireSourcePath(path) ?? path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
            return await JsonDocument.ParseAsync(stream, cancellationToken: token);
        }
        catch (FileNotFoundException) { return null; }
        catch (JsonException) { return null; }
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>
/// What a browser keeps of the pages belongs to their address, and a page that is open knows only the key it was
/// opened with. A program that takes the place of an earlier one goes on with both.
/// </summary>
internal static partial class KeptAddressSpecs
{
    public static async Task RestartAsync()
    {
        using var root = new Folder();
        Uri first;
        await using (var service = await Service.StartAsync(root))
        {
            first = service.Address;
            root.WriteEndpoint(first.AbsoluteUri);
        }

        for (var start = 2; start <= 3; start++)
        {
            await using var service = await Service.StartAsync(root);
            Check(service.Address == first, $"Start {start} moved the page.");
            Check(await service.StatusAsync(first) == HttpStatusCode.OK, $"Start {start} turned an open page away.");
            Check(await service.StatusAsync(first, "0") == HttpStatusCode.Unauthorized, "Another key opened the ledger.");
            root.WriteEndpoint(service.Address.AbsoluteUri);
        }
    }

    /// <summary>Another program may answer at the last address by now. It must not learn the key of this one.</summary>
    public static async Task TakenAsync()
    {
        using var root = new Folder();
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var key = new string('a', 64);
        root.WriteEndpoint($"http://127.0.0.1:{((IPEndPoint)other.LocalEndpoint).Port}/?view=full#token={key}");
        Uri moved;
        await using (var service = await Service.StartAsync(root))
        {
            moved = service.Address;
            Check(moved.Port != ((IPEndPoint)other.LocalEndpoint).Port && moved.Fragment != "#token=" + key,
                "The service kept the key of an address that is another program's.");
            Check(moved.Port < 49_152, $"Port {moved.Port} can be given to another program before the next start.");
            root.WriteEndpoint(moved.AbsoluteUri);
        }

        await using var next = await Service.StartAsync(root);
        Check(next.Address == moved, "The new address did not last.");
    }

    /// <summary>Windows sets blocks of ports aside for virtual machines, other ones after every start of the PC.</summary>
    public static async Task SetAsideAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var netsh = Process.Start(new ProcessStartInfo("netsh", "interface ipv4 show excludedportrange protocol=tcp")
            { RedirectStandardOutput = true, CreateNoWindow = true })!;
        var text = await netsh.StandardOutput.ReadToEndAsync();
        foreach (Match range in PortRange().Matches(text))
        {
            var port = int.Parse(range.Groups[1].Value);
            try
            {
                using var probe = new TcpListener(IPAddress.Loopback, port);
                probe.Start();
                continue;
            }
            catch (SocketException exception) when (exception.SocketErrorCode != SocketError.AccessDenied)
            {
                continue;
            }
            catch (SocketException)
            {
                // This is one of them.
            }

            using var root = new Folder();
            root.WriteEndpoint($"http://127.0.0.1:{port}/?view=full#token={new string('b', 64)}");
            await using var service = await Service.StartAsync(root);
            Check(service.Address.Port != port, "The service cannot run there.");
            return;
        }

        Console.WriteLine("NOTE no port is set aside on this PC; nothing was checked.");
    }

    /// <summary>A file that is damaged, or names anything but this PC and a key of this program, is not followed.</summary>
    public static async Task ForeignAsync()
    {
        var key = new string('c', 64);
        string?[] files =
        [
            null, "", "{", "[]", "{}", "{\"url\":5}", "{\"url\":\"\"}",
            Endpoint($"https://127.0.0.1:50000/?view=full#token={key}"), Endpoint($"http://192.168.1.5:50000/?view=full#token={key}"),
            Endpoint($"http://localhost:50000/?view=full#token={key}"), Endpoint("http://127.0.0.1:50000/?view=full"),
            Endpoint("http://127.0.0.1:50000/?view=full#token=" + key[1..]), Endpoint("http://127.0.0.1:50000/?view=full#token=" + key[1..] + "/"),
            Endpoint("http://127.0.0.1:50000/?view=full#token=" + key.ToUpperInvariant()),
            // A disk that lost the text, and one that damaged a single byte of the address.
            new string('\0', 200), Endpoint($"http://127.0.0.1:50000/?view=full#token={key}").Replace("view", "vi\u00ffw"),
        ];
        foreach (var file in files)
        {
            using var root = new Folder();
            if (file is not null) File.WriteAllBytes(root.Endpoint, Encoding.Latin1.GetBytes(file));
            await using var service = await Service.StartAsync(root);
            Check(service.Address.Port != 50_000 && !service.Address.Fragment.Contains(key, StringComparison.OrdinalIgnoreCase)
                && KeyOfThisProgram().IsMatch(service.Address.Fragment), "The service followed " + (file ?? "no file") + ".");
        }

        static string Endpoint(string url) => JsonSerializer.Serialize(new { processId = 1, url });
    }

    [GeneratedRegex(@"^\s*(\d{2,5})\s+\d{2,5}\s*\*?\s*$", RegexOptions.Multiline)]
    private static partial Regex PortRange();

    [GeneratedRegex("^#token=[0-9a-f]{64}$")]
    private static partial Regex KeyOfThisProgram();

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Folder : IDisposable
    {
        public Folder()
        {
            Path = Directory.CreateTempSubdirectory("tokenscope-kept-address-").FullName;
            File.WriteAllText(System.IO.Path.Combine(Directory.CreateDirectory(Web).FullName, "index.html"), "<!doctype html><title>x</title>");
        }

        public string Path { get; }
        public string Web => System.IO.Path.Combine(Path, "wwwroot");
        public string Endpoint => System.IO.Path.Combine(Path, "dashboard-endpoint.json");
        public void WriteEndpoint(string url) => File.WriteAllText(Endpoint, JsonSerializer.Serialize(new { processId = 1, startedAt = DateTimeOffset.UtcNow, url }));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                // A database file may still be closing.
            }
        }
    }

    private sealed class Service(CodexCollector collector, LocalDashboardHost host) : IAsyncDisposable
    {
        public Uri Address => host.GetDashboardUri();

        public static async Task<Service> StartAsync(Folder root)
        {
            var sessions = Directory.CreateDirectory(System.IO.Path.Combine(root.Path, "sessions")).FullName;
            var repository = new TelemetryRepository(System.IO.Path.Combine(root.Path, "ledger.db"));
            await repository.InitializeAsync();
            var collector = new CodexCollector(new CodexCollectorOptions
                { SessionsRoot = sessions, CaptureMessageContent = false, EnableFileSystemWatcher = false },
                new TelemetryIngestor(new CodexEventParser(), repository), repository);
            var host = new LocalDashboardHost(repository, collector,
                new SettingsStore(System.IO.Path.Combine(root.Path, "settings.json")), new CodexProcessMonitor(), root.Web,
                otelRuntime: null, otelConfigurationInspector: null,
                sessionTitleIndex: new CodexSessionTitleIndex(repository, System.IO.Path.Combine(root.Path, "session-index.jsonl")),
                sessionTitleMaintenance: null, runHistoryBackfillNow: null, dashboardIdleResourceReleaseDelay: null,
                preferredPort: null, runtimeMetrics: null, maintenanceCoordinator: null,
                officialAccountActivityLoader: null, dashboardSnapshots: null);
            host.ContinueAddress(root.Endpoint);
            await host.StartAsync();
            return new Service(collector, host);
        }

        /// <summary>What a page gets that was opened with this address.</summary>
        public async Task<HttpStatusCode> StatusAsync(Uri page, string more = "")
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(page, "/api/v1/runtime/metrics"));
            request.Headers.Add("X-TokenScope-Token", page.Fragment["#token=".Length..] + more);
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        public async ValueTask DisposeAsync()
        {
            await host.DisposeAsync();
            await collector.DisposeAsync();
        }
    }
}

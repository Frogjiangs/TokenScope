using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>The page is kept by browsers across openings, and must never outlive the program that serves it.</summary>
internal static partial class PageFilesSpecs
{
    private const string Page = """
        <!doctype html><link rel="icon" href="/favicon.svg"><link rel="stylesheet" href="/styles.css?v=1">
        <link rel="modulepreload" href="/variants/v2/index.js"><a href="#top">top</a><a href="/not-a-page-file">x</a>
        <script type="module" src="/app.js?v=shell1"></script>
        """;

    /// <summary>Every file the page names is addressed by this build, may be kept, and is byte-identical.</summary>
    public static async Task AddressesAsync()
    {
        using var root = new Folder();
        WriteBuild(root.Web, "one");
        await using var service = await Service.StartAsync(root, port: null);
        var (page, response) = await service.GetAsync("/");
        Check(NotStored(response), "The page itself may be kept by a browser.");
        var addresses = BuildAddress().Matches(page).Select(static match => match.Value).ToArray();
        Check(addresses.Length == 4 && addresses.Select(static a => a.Split('/')[1]).Distinct().Count() == 1,
            "The page does not name all of its files below one address: " + string.Join(" ", addresses));
        Check(page.Contains("href=\"#top\"") && page.Contains("href=\"/not-a-page-file\""), "A link that is no page file was changed.");
        foreach (var address in addresses)
        {
            var (body, kept) = await service.GetAsync(address);
            var name = address.Split('/', 3)[2].Split('?')[0];
            Check(kept.StatusCode == HttpStatusCode.OK && body == File.ReadAllText(Path.Combine(root.Web, name)),
                address + " is not the file it names.");
            Check(kept.Headers.CacheControl is { NoStore: false, Private: true, MaxAge.TotalDays: >= 365 }
                && kept.Headers.CacheControl.Extensions.Any(static item => item.Name == "immutable"),
                address + " is downloaded again on every open.");
            Check(kept.Headers.Contains("Content-Security-Policy") && kept.Headers.Contains("X-Content-Type-Options"),
                address + " lost its security headers.");
        }

        // A relative import inside a kept module stays below the same address.
        var nested = addresses.Single(static a => a.EndsWith("/variants/v2/index.js", StringComparison.Ordinal));
        var imported = new Uri(new Uri("http://127.0.0.1" + nested), "./part.js").AbsolutePath;
        Check((await service.GetAsync(imported)).Body == "export const part = 'one';", "A relative import left its build.");

        // Release checks and older bookmarks use the plain addresses. They keep their bytes and are never stored.
        foreach (var name in new[] { "index.html", "app.js", "variants/v2/index.js" })
        {
            var (body, plain) = await service.GetAsync("/" + name);
            Check(body == File.ReadAllText(Path.Combine(root.Web, name)) && NotStored(plain), "/" + name + " changed.");
        }
    }

    /// <summary>After an upgrade on the same port, no old address answers and no new file hides behind one.</summary>
    public static async Task UpgradeAsync()
    {
        using var root = new Folder();
        WriteBuild(root.Web, "one");
        string[] before;
        int port;
        await using (var old = await Service.StartAsync(root, FreePort()))
        {
            port = old.Port;
            before = Addresses(await old.GetAsync("/"));
        }

        // Only one nested file changes. Every address has to change with it, or a kept copy of the
        // others would run against a file they were not written for.
        File.WriteAllText(Path.Combine(root.Web, "variants", "v2", "part.js"), "export const part = 'two';");
        await using var upgraded = await Service.StartAsync(root, port);
        Check(upgraded.Port == port, "The upgrade is not at the address a browser would reuse.");
        var after = Addresses(await upgraded.GetAsync("/"));
        Check(before.Length == after.Length && !before.Intersect(after).Any(), "An address outlived its build.");
        foreach (var address in before)
        {
            var (_, gone) = await upgraded.GetAsync(address);
            Check(gone.StatusCode == HttpStatusCode.NotFound && NotStored(gone), "The new program answered " + address);
        }

        Check((await upgraded.GetAsync(Below(after[0]) + "variants/v2/part.js")).Body.Contains("two"), "The new file is missing.");

        // The same files give the same addresses, so a restart alone costs no download.
        await upgraded.DisposeAsync();
        await using var restarted = await Service.StartAsync(root, FreePort());
        Check(Addresses(await restarted.GetAsync("/")).SequenceEqual(after), "A restart alone changed the addresses.");
    }

    /// <summary>Files replaced under a running service belong to the next program, not to this one.</summary>
    public static async Task ReplacedWhileRunningAsync()
    {
        using var root = new Folder();
        WriteBuild(root.Web, "one");
        await using var service = await Service.StartAsync(root, port: null);
        var addresses = Addresses(await service.GetAsync("/"));
        WriteBuild(root.Web, "two");
        Check(Addresses(await service.GetAsync("/")).SequenceEqual(addresses), "The running page moved to files of another build.");
        var app = addresses.Single(static a => a.Contains("/app.js"));
        Check((await service.GetAsync(app)).Body.Contains("one"), "A kept address now answers with another build.");
        Check((await service.GetAsync(Below(app) + "variants/v2/part.js")).Body.Contains("one"), "Two builds were mixed in one page.");
    }

    /// <summary>What the plain file handler keeps to itself has no address below a build either.</summary>
    public static async Task HiddenFilesAsync()
    {
        using var root = new Folder();
        WriteBuild(root.Web, "one");
        var variant = Path.Combine(root.Web, "variants", "v2");
        File.WriteAllText(Path.Combine(variant, ".notes.js"), "private");
        File.WriteAllText(Path.Combine(variant, "hidden.js"), "private");
        File.SetAttributes(Path.Combine(variant, "hidden.js"), FileAttributes.Hidden);
        await using var service = await Service.StartAsync(root, port: null);
        var files = Below(Addresses(await service.GetAsync("/"))[0]);
        foreach (var name in new[] { "variants/v2/.notes.js", "variants/v2/hidden.js" })
        {
            foreach (var address in new[] { "/" + name, files + name })
            {
                Check((await service.GetAsync(address)).Response.StatusCode == HttpStatusCode.NotFound, address + " was answered.");
            }
        }

        Check((await service.GetAsync(files + "variants/v2/part.js")).Response.StatusCode == HttpStatusCode.OK, "A page file is missing.");
    }

    /// <summary>A folder without a page, or an unknown address, is answered as before.</summary>
    public static async Task WithoutPageAsync()
    {
        using var root = new Folder();
        await using var service = await Service.StartAsync(root, port: null);
        Check((await service.GetAsync("/")).Response.StatusCode == HttpStatusCode.NotFound, "A missing page was invented.");
        Check((await service.GetAsync("/health")).Response.StatusCode == HttpStatusCode.OK, "The service depends on its page.");
        Check((await service.GetAsync("/build-0123456789abcdef/app.js")).Response.StatusCode == HttpStatusCode.NotFound, "An unknown build answered.");
    }

    private static void WriteBuild(string web, string build)
    {
        Directory.CreateDirectory(Path.Combine(web, "variants", "v2"));
        File.WriteAllText(Path.Combine(web, "index.html"), Page);
        File.WriteAllText(Path.Combine(web, "favicon.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        File.WriteAllText(Path.Combine(web, "styles.css"), $"/* {build} */");
        File.WriteAllText(Path.Combine(web, "app.js"), $"export const app = '{build}';");
        File.WriteAllText(Path.Combine(web, "variants", "v2", "index.js"), "export * from \"./part.js\";");
        File.WriteAllText(Path.Combine(web, "variants", "v2", "part.js"), $"export const part = '{build}';");
    }

    private static string[] Addresses((string Body, HttpResponseMessage Response) page) =>
        BuildAddress().Matches(page.Body).Select(static match => match.Value).ToArray();
    private static string Below(string address) => string.Join('/', address.Split('/')[..2]) + "/";
    private static bool NotStored(HttpResponseMessage response) =>
        response.Headers.CacheControl is { NoStore: true, Private: true, MaxAge: null };

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [GeneratedRegex("""(?<=")/build-[0-9a-f]{16}/[^"]+""")]
    private static partial Regex BuildAddress();

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Folder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("tokenscope-page-files-").FullName;
        public string Web => Directory.CreateDirectory(System.IO.Path.Combine(Path, "wwwroot")).FullName;

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { /* a scanner may still hold the scratch ledger */ }
        }
    }

    private sealed class Service : IAsyncDisposable
    {
        private readonly CodexCollector _collector;
        private readonly LocalDashboardHost _host;
        private readonly HttpClient _client;
        private bool _stopped;

        private Service(CodexCollector collector, LocalDashboardHost host)
        {
            _collector = collector;
            _host = host;
            _client = new HttpClient { BaseAddress = host.BaseUri };
        }

        public int Port => _host.BaseUri!.Port;

        public static async Task<Service> StartAsync(Folder root, int? port)
        {
            var sessions = Directory.CreateDirectory(Path.Combine(root.Path, "sessions")).FullName;
            var repository = new TelemetryRepository(Path.Combine(root.Path, "ledger.db"));
            await repository.InitializeAsync();
            var collector = new CodexCollector(new CodexCollectorOptions
                { SessionsRoot = sessions, CaptureMessageContent = false, EnableFileSystemWatcher = false },
                new TelemetryIngestor(new CodexEventParser(), repository), repository);
            var host = new LocalDashboardHost(repository, collector,
                new SettingsStore(Path.Combine(root.Path, "settings.json")), new CodexProcessMonitor(), root.Web,
                otelRuntime: null, otelConfigurationInspector: null,
                sessionTitleIndex: new CodexSessionTitleIndex(repository, Path.Combine(root.Path, "session-index.jsonl")),
                sessionTitleMaintenance: null, runHistoryBackfillNow: null, dashboardIdleResourceReleaseDelay: null,
                preferredPort: port, runtimeMetrics: null, maintenanceCoordinator: null,
                officialAccountActivityLoader: null, dashboardSnapshots: null);
            await host.StartAsync();
            return new Service(collector, host);
        }

        public async Task<(string Body, HttpResponseMessage Response)> GetAsync(string address)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var response = await _client.GetAsync(address, limit.Token);
            return (await response.Content.ReadAsStringAsync(limit.Token), response);
        }

        public async ValueTask DisposeAsync()
        {
            if (_stopped) return;
            _stopped = true;
            _client.Dispose();
            await _host.DisposeAsync();
            await _collector.DisposeAsync();
        }
    }
}

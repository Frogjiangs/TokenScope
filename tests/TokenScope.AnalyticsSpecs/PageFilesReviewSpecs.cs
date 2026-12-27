using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>Review of rel/r39: what the kept page addresses give out, how they start and what many requests at once get.</summary>
internal static partial class PageFilesReviewSpecs
{
    /// <summary>No spelling of an address below a build reaches a file outside the page, or any file under another name.</summary>
    public static async Task OutsideAsync()
    {
        await using var service = await Service.StartAsync(static web => { });
        var build = Build(await service.RawAsync("GET", "/"));
        File.WriteAllText(Path.Combine(service.Root, "outside.js"), "outside-secret");
        string[] outside =
        [
            "../outside.js", "../settings.json", "../ledger.db", "..%2foutside.js", "..%2Foutside.js", "%2e%2e/outside.js", "%2e%2e%2foutside.js",
            "..%5coutside.js", "..\\outside.js", "variants/../../outside.js", "variants/%2e%2e/%2e%2e/outside.js", "variants%2f..%2f..%2foutside.js",
            "%252e%252e%252foutside.js", "/outside.js", "//outside.js", "./../outside.js", ".%2e/outside.js", "%c0%ae%c0%ae/outside.js",
            Path.Combine(service.Root, "outside.js").Replace('\\', '/'), "%00../outside.js", "app.js%00.txt", "app.js/", "app.js/.", "app.js%20", "app.js.", "APP.JS",
            "variants\\v2\\index.js", "variants", "variants/", "", "index.html/../../outside.js", "app.js::$DATA", "CON", "app.js?..%2foutside.js&x=/../outside.js",
        ];
        var answered = new List<string>();
        foreach (var name in outside)
        {
            foreach (var start in new[] { build, "/", build.ToUpperInvariant(), "//" + build[1..], build + "/" })
            {
                var answer = await service.RawAsync("GET", start + name);
                if (answer.Contains("outside-secret") || answer.Contains("SQLite format")) throw new InvalidOperationException("Left the page folder: " + start + name);
                if (answer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && answer.Contains("immutable")) answered.Add(start + name);
            }
        }

        // Only the file itself with a query behind it, and a dot segment that the server resolves to that file, may be kept.
        foreach (var address in answered)
        {
            Check(address == build + "app.js?..%2foutside.js&x=/../outside.js" || address == build + "app.js/.", "Kept under a second name: " + address);
        }

        var head = await service.RawAsync("HEAD", build + "app.js");
        Check(head.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && head.TrimEnd().EndsWith("immutable", StringComparison.Ordinal) | !head.Contains("export const"),
            "HEAD sent a body: " + head);
        foreach (var method in new[] { "POST", "PUT", "DELETE", "OPTIONS" })
        {
            Check(!(await service.RawAsync(method, build + "app.js")).Contains("export const"), method + " read a page file.");
        }
    }

    /// <summary>A file that cannot be read while the program starts costs the kept addresses, not the page or the service.</summary>
    public static async Task LockedAsync()
    {
        FileStream? held = null;
        await using var service = await Service.StartAsync(web =>
            held = new FileStream(Path.Combine(web, "variants", "v2", "part.js"), FileMode.Open, FileAccess.Read, FileShare.None));
        try
        {
            var page = await service.RawAsync("GET", "/");
            Check(page.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && page.Contains("src=\"/app.js?v=shell1\""), "No page while a file was held: " + page);
            Check((await service.RawAsync("GET", "/app.js")).Contains("export const app"), "The plain address stopped answering.");
            Check((await service.RawAsync("GET", "/health")).StartsWith("HTTP/1.1 200", StringComparison.Ordinal), "The service depends on its page.");
            Check((await service.RawAsync("GET", "/build-0123456789abcdef/app.js")).StartsWith("HTTP/1.1 404", StringComparison.Ordinal), "An unknown build answered.");
        }
        finally
        {
            held?.Dispose();
        }
    }

    /// <summary>Many browsers at once, some of them leaving in the middle, always get whole files of one build.</summary>
    public static async Task ManyAtOnceAsync()
    {
        var large = string.Concat(Enumerable.Range(0, 60000).Select(static i => $"// line {i}\n"));
        await using var service = await Service.StartAsync(web => File.WriteAllText(Path.Combine(web, "large.js"), large));
        var build = Build(await service.RawAsync("GET", "/"));
        var wrong = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, 400), new ParallelOptions { MaxDegreeOfParallelism = 24 }, async (i, _) =>
        {
            if (i % 5 == 0)
            {
                using var gone = new TcpClient();
                await gone.ConnectAsync(IPAddress.Loopback, service.Port);
                await gone.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET {build}large.js HTTP/1.1\r\nHost: 127.0.0.1:{service.Port}\r\n\r\n"));
                return;
            }

            var answer = await service.RawAsync("GET", i % 3 == 0 ? "/" : build + (i % 3 == 1 ? "large.js" : "app.js"));
            var body = answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
            var whole = i % 3 == 0 ? body.Contains(build + "app.js") : i % 3 == 1 ? body == large : body == "export const app = 'one';";
            if (!whole) Interlocked.Increment(ref wrong);
        });
        Check(wrong == 0, wrong + " answers were not whole.");
        Check((await service.RawAsync("GET", "/health")).StartsWith("HTTP/1.1 200", StringComparison.Ordinal), "The service stopped.");
    }

    private static string Build(string page) => BuildFolder().Match(page) is { Success: true } match ? match.Value
        : throw new InvalidOperationException("The page names no build: " + page);

    [GeneratedRegex("/build-[0-9a-f]{16}/")]
    private static partial Regex BuildFolder();

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Service(string root, CodexCollector collector, LocalDashboardHost host) : IAsyncDisposable
    {
        public string Root => root;
        public int Port => host.BaseUri!.Port;

        public static async Task<Service> StartAsync(Action<string> prepare)
        {
            var root = Directory.CreateTempSubdirectory("tokenscope-page-review-").FullName;
            var web = Directory.CreateDirectory(Path.Combine(root, "wwwroot")).FullName;
            Directory.CreateDirectory(Path.Combine(web, "variants", "v2"));
            File.WriteAllText(Path.Combine(web, "index.html"), "<!doctype html><script type=\"module\" src=\"/app.js?v=shell1\"></script>");
            File.WriteAllText(Path.Combine(web, "app.js"), "export const app = 'one';");
            File.WriteAllText(Path.Combine(web, "variants", "v2", "index.js"), "export * from \"./part.js\";");
            File.WriteAllText(Path.Combine(web, "variants", "v2", "part.js"), "export const part = 'one';");
            prepare(web);
            var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
            var repository = new TelemetryRepository(Path.Combine(root, "ledger.db"));
            await repository.InitializeAsync();
            var collector = new CodexCollector(new CodexCollectorOptions
                { SessionsRoot = sessions, CaptureMessageContent = false, EnableFileSystemWatcher = false },
                new TelemetryIngestor(new CodexEventParser(), repository), repository);
            var host = new LocalDashboardHost(repository, collector,
                new SettingsStore(Path.Combine(root, "settings.json")), new CodexProcessMonitor(), web,
                otelRuntime: null, otelConfigurationInspector: null,
                sessionTitleIndex: new CodexSessionTitleIndex(repository, Path.Combine(root, "session-index.jsonl")),
                sessionTitleMaintenance: null, runHistoryBackfillNow: null, dashboardIdleResourceReleaseDelay: null,
                preferredPort: null, runtimeMetrics: null, maintenanceCoordinator: null,
                officialAccountActivityLoader: null, dashboardSnapshots: null);
            await host.StartAsync();
            return new Service(root, collector, host);
        }

        // The address goes out as written: HttpClient would tidy it up first.
        public async Task<string> RawAsync(string method, string address)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, Port, limit.Token);
            await using var stream = client.GetStream();
            await stream.WriteAsync(Encoding.Latin1.GetBytes(
                $"{method} {address} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), limit.Token);
            using var all = new MemoryStream();
            await stream.CopyToAsync(all, limit.Token);
            return Encoding.UTF8.GetString(all.ToArray());
        }

        public async ValueTask DisposeAsync()
        {
            await host.DisposeAsync();
            await collector.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { /* a scanner may still hold the scratch ledger */ }
        }
    }
}

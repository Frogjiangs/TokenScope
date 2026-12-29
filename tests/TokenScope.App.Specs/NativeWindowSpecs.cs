using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using TokenScope.App.Desktop;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>
/// Responsiveness of the tray panel and the strips. Every window here lives on a private desktop
/// that is never switched to, so nothing appears on the screen of whoever runs the specs.
/// </summary>
internal static partial class NativeWindowSpecs
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static readonly (string Name, Func<Task> Run)[] All =
    [
        ("dashboard background work finishes while the UI thread is busy", HostLoopsLeaveTheUiThreadAsync),
        ("a native window is filled before it is shown", WindowIsFilledBeforeItIsShownAsync),
        ("a native window says what a number is worth", WindowSaysWhatANumberIsWorthAsync),
        ("a native window keeps the reset of an old reading outside", WindowKeepsTheResetOfAnOldReadingAsync),
    ];

    private static Task HostLoopsLeaveTheUiThreadAsync() => OnPrivateDesktop(root =>
    {
        var repository = new TelemetryRepository(Path.Combine(root, "tokenscope.db"));
        repository.InitializeAsync(runAccountingQualityDiagnostic: false).GetAwaiter().GetResult();
        // The calculation starts behind this signal, so it cannot have finished before the UI thread stops.
        var readAhead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(TelemetryRepository).GetProperty("StartupReadAhead", Any)!.SetValue(repository, readAhead.Task);
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 0
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        var host = new LocalDashboardHost(
            repository, collector, settings, new CodexProcessMonitor(sampleHostProcesses: false),
            Path.Combine(AppContext.BaseDirectory, "wwwroot"));
        var app = (TokenScope.App.App)RuntimeHelpers.GetUninitializedObject(typeof(TokenScope.App.App));
        using var lifetime = new CancellationTokenSource();
        Set(app, "_lifetime", lifetime);
        Set(app, "_logGate", new SemaphoreSlim(1, 1));
        Set(app, "_dashboardStartGate", new SemaphoreSlim(1, 1));
        Set(app, "_dashboardHost", host);
        try
        {
            var started = (Task)Call(app, "EnsureDashboardStartedAsync")!;
            Expect(Pump(() => started.IsCompleted, 20_000), "The dashboard host did not start.");
            started.GetAwaiter().GetResult();
            Expect(Get(host, "_cachedQuotaV2") is null, "The calculation did not wait for its start signal.");
            // From here on the dispatcher runs nothing: this is a panel that cannot repaint.
            readAhead.SetResult();
            Expect(Blocked(() => Get(host, "_cachedQuotaV2") is not null, 20_000),
                "The host's minute loop waited for the UI thread, so its steps run there and can hold up every native window.");
        }
        finally
        {
            readAhead.TrySetResult();
            lifetime.Cancel();
            // The base version needs the dispatcher to unwind its loops.
            var stopping = Task.Run(async () => { await host.DisposeAsync(); await collector.DisposeAsync(); });
            Pump(() => stopping.IsCompleted, 20_000);
        }
    });

    private static Task WindowIsFilledBeforeItIsShownAsync() => OnPrivateDesktop(root =>
    {
        var sampler = Sampler(root, () => Look(70));
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        foreach (var window in new NativeTelemetryWindowBase[]
                 {
                     new NativeCompactWindow(sampler, settings, () => { }),
                     new NativeOverlayWindow(sampler, settings, () => { }, balances: true)
                 })
        {
            string? shown = null;
            window.IsVisibleChanged += (_, _) => shown ??= Texts((DependencyObject)window.Content);
            window.ShowWithoutActivation();
            Expect(shown is not null && shown.Contains("70%", StringComparison.Ordinal),
                $"{window.GetType().Name} became visible with placeholders instead of the reading in memory.");
            window.Close();
            Expect(window.ResourcesReleased, "Closing the window did not release it.");
        }
    });

    // An old number, a round that is over and two sources that differ are three things, and none of them is what is left now.
    private static Task WindowSaysWhatANumberIsWorthAsync() => OnPrivateDesktop(root =>
    {
        var now = DateTimeOffset.Now;
        QuotaFigure Of(string id, string provider, string slot, double? left, DateTimeOffset reset, string? hold = null) => new QuotaFigure(id, provider, slot,
            id.EndsWith("5h", StringComparison.Ordinal) ? 300 : 10080, "claude_native", left, now.AddMinutes(-20), now.AddMinutes(hold is null ? -5 : 5), reset, hold).At(now);
        var look = new QuickLookSnapshot(now, now.AddDays(1), [], null, "unavailable")
        {
            Quota =
            [
                Of("openai.5h", "openai", "current", 61, now.AddMinutes(-1)), Of("openai.7d", "openai", "current", 62, now.AddDays(1)),
                Of("claude.personal.5h", "anthropic", "personal", 63, now.AddDays(1), "conflict"), Of("claude.personal.7d.opus", "anthropic", "personal", 64, now.AddDays(1)),
                Of("claude.school.5h", "anthropic", "school", 65, now.AddDays(1), "unconfirmed"), Of("claude.school.7d", "anthropic", "school", 66, now.AddDays(1), "lost"),
            ]
        };
        var window = new NativeCompactWindow(Sampler(root, () => look), new SettingsStore(Path.Combine(root, "settings.json")), () => { });
        window.ShowWithoutActivation();
        var shown = Texts((DependencyObject)window.Content);
        window.Close();
        foreach (var part in new[] { "|已重置|等新读数|", "|来源不一致|上次 63%|" })
            Expect(shown.Contains(part, StringComparison.Ordinal), $"The small window does not say {part}: {shown}");
        Expect(!shown.Contains("64%", StringComparison.Ordinal), "The limit of one model passes for that of the account: " + shown);
    });

    // An old reading still tells when its limit begins anew. That stands outside, and what is wrong with the reading beside its time,
    // in the same three lines: neither window grows, and no line breaks at the smallest width.
    private static Task WindowKeepsTheResetOfAnOldReadingAsync() => OnPrivateDesktop(root =>
    {
        var now = DateTimeOffset.Now;
        DateTimeOffset reset = now.AddDays(3), today = now.AddMinutes(-20), before = now.AddDays(-1);
        static string At(DateTimeOffset value) => value.LocalDateTime.ToString(value.LocalDateTime.Date == DateTime.Today ? "HH:mm" : "MM/dd HH:mm",
            System.Globalization.CultureInfo.InvariantCulture);
        static string Read(DateTimeOffset value) => At(value) + (value.LocalDateTime.Date == DateTime.Today ? " 读数" : "");
        QuickLookSnapshot Of(bool old, DateTimeOffset read, DateTimeOffset? resets)
        {
            QuotaFigure One(string id, string provider, string slot, double left, string? hold = null) => new QuotaFigure(id, provider, slot,
                id.EndsWith("5h", StringComparison.Ordinal) ? 300 : 10080, "claude_native", left, read, old && hold is null ? now.AddMinutes(-5) : now.AddMinutes(5),
                resets, old ? hold : null).At(now);
            return new(now, now.AddDays(1), [], 1_000_000, "complete")
            {
                Quota =
                [
                    One("openai.5h", "openai", "current", 61), One("openai.7d", "openai", "current", 62, "waiting"),
                    One("claude.personal.5h", "anthropic", "personal", 63, "unconfirmed"), One("claude.personal.7d", "anthropic", "personal", 64, "lost"),
                    One("claude.school.5h", "anthropic", "school", 65), One("claude.school.7d", "anthropic", "school", 66, "waiting"),
                ]
            };
        }
        QuickLookSnapshot? look = null;
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        foreach (var make in new Func<NativeTelemetryWindowBase>[]
                 {
                     () => new NativeCompactWindow(Sampler(root, () => look), settings, () => { }),
                     () => new NativeOverlayWindow(Sampler(root, () => look), settings, () => { }, balances: true)
                 })
        {
            (string Text, double Height, string Broken) Draw(QuickLookSnapshot shown)
            {
                look = shown;
                var window = make();
                window.ShowWithoutActivation();
                window.Width = window.MinWidth;
                window.UpdateLayout();
                var panel = Walk((DependencyObject)window.Content).OfType<NativeQuickLookPanel>().Single();
                var broken = Walk(panel).OfType<TextBlock>().Where(static line => line.IsVisible && line.Text.Length > 0
                    && line.ActualHeight > line.FontSize * 2).Select(static line => $"{line.Text} ({line.ActualWidth:F0})");
                var result = (Texts((DependencyObject)window.Content), panel.ActualHeight, string.Join(", ", broken));
                window.Close();
                return result;
            }
            var name = make().GetType().Name;
            var current = Draw(Of(false, today, reset));
            foreach (var read in new[] { today, before })
            {
                var last = Draw(Of(true, read, reset));
                foreach (var (left, why) in new[] { (61, "已过期"), (62, "新数待核"), (63, "账户待核"), (64, "读不到") })
                    Expect(last.Text.Contains($"上次 {left}%|{At(reset)} 重置|{Read(read)}{(Read(read).Contains('/') ? " " : " · ")}{why}|", StringComparison.Ordinal),
                        $"{name} does not say when {left}% begins anew: {last.Text}");
                Expect(last.Broken.Length == 0, $"{name} breaks a line: {last.Broken}");
                Expect(last.Height <= current.Height + 0.5, $"{name} grew from {current.Height} to {last.Height}.");
            }
            // Without a known reset there is nothing to put in its place, and a round that is over only waits.
            Expect(Draw(Of(true, today, null)).Text.Contains($"上次 61%|已过期|{Read(today)}|", StringComparison.Ordinal), name + " lost the reason.");
            var ended = now.AddMinutes(-1);
            var over = Draw(Of(true, today, ended)).Text;
            Expect(over.Contains("已重置|等新读数|", StringComparison.Ordinal) && !over.Contains($"|{At(ended)} 重置|", StringComparison.Ordinal), $"{name} names a reset that is past: {over}");
        }
    });

    private static NativeTelemetrySampler Sampler(string root, Func<QuickLookSnapshot?> look) => new(
        new DashboardSnapshotProvider(new TelemetryRepository(Path.Combine(root, "never-opened.db"))),
        new CodexProcessMonitor(sampleHostProcesses: false), look);

    private static QuickLookSnapshot Look(double remaining)
    {
        var at = new DateTimeOffset(DateTime.Today);
        QuotaFigure Of(string id, string provider, string slot, int minutes, double left) =>
            new QuotaFigure(id, provider, slot, minutes, "codex_jsonl", left, at, at.AddDays(2), at.AddDays(3)).At(at);
        return new(at, at.AddDays(1), [], 1_000_000, "complete")
        {
            Quota = [Of("openai.5h", "openai", "current", 300, remaining), Of("claude.school.7d", "anthropic", "school", 10080, 45.3)]
        };
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject node)
    {
        yield return node;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
        foreach (var item in Walk(child))
        {
            yield return item;
        }
    }

    private static string Texts(DependencyObject node) =>
        "|" + string.Join("|", Walk(node).OfType<TextBlock>().Select(static text => text.Text));

    private static bool Blocked(Func<bool> done, int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (!done())
        {
            if (Environment.TickCount64 > deadline) return false;
            Thread.Sleep(10);
        }
        return true;
    }

    private static bool Pump(Func<bool> done, int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (!done())
        {
            if (Environment.TickCount64 > deadline) return false;
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(5) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
        return true;
    }

    // COM gives the first single-threaded apartment of a process a window of its own, and a thread
    // that owns a window cannot change desktops. This thread takes that role and does nothing else.
    private static readonly Lazy<Thread> MainApartment = new(() =>
    {
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            ready.Set();
            Thread.Sleep(Timeout.Infinite);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return thread;
    });

    private static async Task OnPrivateDesktop(Action<string> spec)
    {
        _ = MainApartment.Value;
        var root = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"tokenscope-native-{Guid.NewGuid():N}")).FullName;
        var finished = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            var desktop = CreateDesktopW("TokenScopeSpecs" + Guid.NewGuid().ToString("N"), 0, 0, 0, 0x10000000, 0);
            try
            {
                Expect(desktop != 0 && SetThreadDesktop(desktop),
                    $"No private desktop is available for this spec (error {Marshal.GetLastWin32Error()}).");
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                spec(root);
                finished.SetResult();
            }
            catch (Exception exception)
            {
                finished.SetException(exception);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
                CloseDesktop(desktop);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            await finished.Task;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            for (var attempt = 0; attempt < 5 && Directory.Exists(root); attempt++)
            {
                try { Directory.Delete(root, recursive: true); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(200);
                }
            }
        }
    }

    private static object? Get(object target, string name) =>
        (target.GetType().GetField(name, Any) ?? throw new MissingFieldException(name)).GetValue(target);

    private static void Set(object target, string name, object value) =>
        (target.GetType().GetField(name, Any) ?? throw new MissingFieldException(name)).SetValue(target, value);

    private static object? Call(object target, string name) =>
        (target.GetType().GetMethod(name, Any, []) ?? throw new MissingMethodException(name)).Invoke(target, null);

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktopW(
        string name, nint device, nint mode, int flags, uint access, nint security);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(nint desktop);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);
}

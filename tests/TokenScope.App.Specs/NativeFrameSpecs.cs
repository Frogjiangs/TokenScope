using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TokenScope.App.Desktop;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Storage;

/// <summary>
/// The edges of the native windows as Windows composes them, system frame included: a picture of the content alone cannot
/// show a white border. The windows are cloaked, so they are composed and nobody sees them, and they are never activated.
/// </summary>
internal static class NativeFrameSpecs
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static readonly (string Name, Func<Task> Run)[] All =
    [
        ("native frame client resize hit-test covers 12 DIP inner corners and edges across DPI scales", () =>
        {
            ClientResizeHitTestCoversInnerCornersAndEdges();
            return Task.CompletedTask;
        }),
        ("a native window has no system border, gap or grip on any side", () => OnUiThread(EdgesAreTheContent)),
        ("a native window is not white where nothing has been drawn yet and keeps what has been drawn", () => OnUiThread(UndrawnPartsAreNotWhite)),
        ("a native window is still resized at every edge and corner", () => OnUiThread(EdgesStillResize)),
        ("a native window shows every text whole at its smallest size", () => OnUiThread(TextsFitTheSmallestSize)),
        ("native small windows expose inner 12 DIP resize hit-test, dark scrollbar, full header drag, and balances strip headroom", () => OnUiThread(SmallWindowPackDDefectsAreFixed)),
    ];

    private static void ClientResizeHitTestCoversInnerCornersAndEdges()
    {
        foreach (var scale in new[] { 1.0, 1.25, 1.5, 2.0 })
        {
            var width = (int)Math.Round(650 * scale);
            var height = (int)Math.Round(156 * scale);
            var inset4 = Math.Max(1, (int)Math.Floor(4 * scale));
            var inset10 = Math.Max(1, (int)Math.Floor(10 * scale));
            var inset20 = Math.Max(1, (int)Math.Ceiling(20 * scale));

            // 12 DIP bottom-right and bottom-left inner corners.
            Expect(NativeWindowFrame.HitClientResizeBorder(width - 1 - inset4, height - 1 - inset4, width, height, scale, scale) == NativeWindowFrame.HitBottomRight,
                $"scale {scale}: bottom-right 4 DIP did not return HTBOTTOMRIGHT.");
            Expect(NativeWindowFrame.HitClientResizeBorder(width - 1 - inset10, height - 1 - inset10, width, height, scale, scale) == NativeWindowFrame.HitBottomRight,
                $"scale {scale}: bottom-right 10 DIP did not return HTBOTTOMRIGHT.");
            Expect(NativeWindowFrame.HitClientResizeBorder(inset10, height - 1 - inset10, width, height, scale, scale) == NativeWindowFrame.HitBottomLeft,
                $"scale {scale}: bottom-left 10 DIP did not return HTBOTTOMLEFT.");

            // Inner bottom, right, and left edges below the top header / close button exclusion zone.
            Expect(NativeWindowFrame.HitClientResizeBorder(width / 2, height - 1 - inset4, width, height, scale, scale) == NativeWindowFrame.HitBottom,
                $"scale {scale}: bottom inner edge did not return HTBOTTOM.");
            Expect(NativeWindowFrame.HitClientResizeBorder(width - 1 - inset4, height - 1 - inset20, width, height, scale, scale) == NativeWindowFrame.HitRight,
                $"scale {scale}: right inner edge below header did not return HTRIGHT.");
            Expect(NativeWindowFrame.HitClientResizeBorder(inset4, height - 1 - inset20, width, height, scale, scale) == NativeWindowFrame.HitLeft,
                $"scale {scale}: left inner edge below header did not return HTLEFT.");

            // Top-right close button / header exclusion zone must never be hijacked by right-edge resize.
            Expect(NativeWindowFrame.HitClientResizeBorder(width - 1 - inset4, inset20, width, height, scale, scale) == 0,
                $"scale {scale}: top-right close button zone unexpectedly returned a resize hit code.");

            // Interior client area and outside-client points return 0 (handled normally / by Windows outer border).
            Expect(NativeWindowFrame.HitClientResizeBorder(width / 2, height / 2, width, height, scale, scale) == 0,
                $"scale {scale}: center client point unexpectedly returned a resize hit code.");
            Expect(NativeWindowFrame.HitClientResizeBorder(-2, height / 2, width, height, scale, scale) == 0,
                $"scale {scale}: negative X outside client unexpectedly handled by inner hit-test.");
            Expect(NativeWindowFrame.HitClientResizeBorder(width + 2, height / 2, width, height, scale, scale) == 0,
                $"scale {scale}: X past client width unexpectedly handled by inner hit-test.");
        }

        // Belt-and-suspenders WPF DIP helper used to prevent DragMove() from stealing corner resize.
        Expect(NativeWindowFrame.IsClientResizeZone(new Point(644, 150), 650, 156),
            "IsClientResizeZone missed bottom-right 12 DIP inner corner.");
        Expect(!NativeWindowFrame.IsClientResizeZone(new Point(644, 24), 650, 156),
            "IsClientResizeZone intruded into top-right close button region.");
        Expect(!NativeWindowFrame.IsClientResizeZone(new Point(325, 78), 650, 156),
            "IsClientResizeZone falsely flagged the window center.");
    }

    private static void SmallWindowPackDDefectsAreFixed(NativeTelemetryWindowBase[] windows)
    {
        foreach (var window in windows)
        {
            if (window is NativeOverlayWindow { ShowsBalances: true } balancesWindow)
            {
                Expect(balancesWindow.MaxHeight >= 240,
                    $"Balances strip MaxHeight was {balancesWindow.MaxHeight}, expected >= 240.");
            }

            if (window is NativeCompactWindow compactWindow)
            {
                var root = (Grid)compactWindow.Content;
                var headerBorder = root.Children.OfType<Border>().FirstOrDefault();
                Expect(headerBorder is not null && headerBorder.Padding == new Thickness(15, 0, 10, 0),
                    "NativeCompactWindow header must be wrapped in a draggable Border with Padding(15, 0, 10, 0) to eliminate edge drag dead zones.");
                var scroll = root.Children.OfType<ScrollViewer>().Single();
                Expect(scroll.Resources[typeof(ScrollBar)] is Style,
                    "NativeCompactWindow ScrollViewer is missing a custom dark ScrollBar style.");
            }

            var handle = ShowCloaked(window);
            Expect(GetClientRect(handle, out var client), "The window has no client rectangle.");
            var origin = new Position();
            Expect(ClientToScreen(handle, ref origin), "ClientToScreen failed.");
            var dpi = VisualTreeHelper.GetDpi(window);
            var cornerInset = Math.Max(2, (int)Math.Floor(6 * dpi.DpiScaleX));
            var brX = origin.X + client.Right - 1 - cornerInset;
            var brY = origin.Y + client.Bottom - 1 - cornerInset;
            var brHit = (int)SendMessageW(handle, 0x0084, 0, (brX & 0xffff) | (brY & 0xffff) << 16);
            Expect(brHit == NativeWindowFrame.HitBottomRight,
                $"{window.Title}: client bottom-right inner 12 DIP answered {brHit} instead of {NativeWindowFrame.HitBottomRight}.");

            var blX = origin.X + cornerInset;
            var blY = origin.Y + client.Bottom - 1 - cornerInset;
            var blHit = (int)SendMessageW(handle, 0x0084, 0, (blX & 0xffff) | (blY & 0xffff) << 16);
            Expect(blHit == NativeWindowFrame.HitBottomLeft,
                $"{window.Title}: client bottom-left inner 12 DIP answered {blHit} instead of {NativeWindowFrame.HitBottomLeft}.");

            // Hide and re-show must repaint the full client surface dark instead of flashing white.
            window.Hide();
            Pump(60);
            window.ShowWithoutActivation();
            _ = DwmFlush();
            var pixels = Picture(handle, out _);
            var white = 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i] > 0xf0 && pixels[i + 1] > 0xf0 && pixels[i + 2] > 0xf0) white++;
            }
            if (white >= pixels.Length / 4 / 100)
                ExpectDisplayOff($"{window.Title}: {white} white pixels flashed after Hide() -> ShowWithoutActivation().");
            window.Close();
        }
    }

    private static void EdgesAreTheContent(NativeTelemetryWindowBase[] windows)
    {
        foreach (var window in windows)
        {
            var handle = ShowCloaked(window);
            foreach (var dark in new[] { 0, 1 })
            foreach (var active in new[] { 1, 0 })
            {
                var name = $"{window.Title} (dark frame {dark}, active {active})";
                var value = dark;
                _ = DwmSetWindowAttribute(handle, 20, ref value, sizeof(int));
                _ = SendMessageW(handle, 0x0086, active, 0); // the frame is painted anew when the window gains or loses the focus
                Pump(60);
                _ = DwmFlush();
                _ = DwmFlush();
                var pixels = Picture(handle, out var bounds);
                ExpectContent(pixels, $"{name}: the picture is empty.");
                Expect(DwmGetWindowAttribute(handle, 9, out var frame, Marshal.SizeOf<Bounds>()) == 0, "Windows did not report the visible frame.");
                int left = frame.Left - bounds.Left, top = frame.Top - bounds.Top;
                int right = frame.Right - bounds.Left - 1, bottom = frame.Bottom - bounds.Top - 1;
                int width = right - left, height = bottom - top;
                // The middle of each side; the corners are round and show what lies behind the window.
                for (var depth = 0; depth < 10; depth++)
                {
                    for (var x = left + width / 5; x < right - width / 5; x++)
                    {
                        ExpectDark(pixels, bounds, x, top + depth, name, "top", depth);
                        ExpectDark(pixels, bounds, x, bottom - depth, name, "bottom", depth);
                    }
                    for (var y = top + height / 5; y < bottom - height / 5; y++)
                    {
                        ExpectDark(pixels, bounds, left + depth, y, name, "left", depth);
                        ExpectDark(pixels, bounds, right - depth, y, name, "right", depth);
                    }
                }
                // The resize grip was a triangle of white dots in this corner.
                for (var y = bottom - 26; y < bottom - 4; y++)
                for (var x = right - 26; x < right - 4; x++)
                {
                    ExpectDark(pixels, bounds, x, y, name, "bottom right corner", right - x);
                }

                var origin = new Position();
                _ = ClientToScreen(handle, ref origin);
                Expect(origin.Y == frame.Top, $"{name}: {origin.Y - frame.Top} rows of system frame lie above the content.");
            }
            window.Close();
        }
    }

    private static void UndrawnPartsAreNotWhite(NativeTelemetryWindowBase[] windows)
    {
        foreach (var window in windows)
        {
            // No message is handled between the change and the picture, so WPF has had no chance to draw.
            var handle = Cloak(window);
            window.ShowWithoutActivation();
            ExpectNoWhite("before its first picture");
            Pump(400);
            _ = ShowWindow(handle(), 7); // minimized and back, neither of which activates it
            Pump(100);
            _ = ShowWindow(handle(), 4);
            Pump(300);
            // What a screenshot does to a window: all of it is to be erased and painted again.
            // Whether a wiped window is caught before WPF fills it again is a matter of chance, so this looks many times.
            for (var i = 0; i < 25; i++)
            {
                Expect(RedrawWindow(handle(), 0, 0, 0x0001 | 0x0004 | 0x0200), "The window could not be invalidated.");
                Pump(15);
                ExpectContent(Picture(handle(), out _), $"{window.Title}: the content was wiped by repaint {i}.");
            }
            Expect(GetWindowRect(handle(), out var small), "The window has no rectangle.");
            Expect(SetWindowPos(handle(), 0, small.Left - 60, small.Top - 24, small.Right - small.Left + 60, small.Bottom - small.Top + 24, 0x0014),
                "The window could not be enlarged.");
            ExpectNoWhite("while it is enlarged");
            window.Close();

            void ExpectNoWhite(string when)
            {
                _ = DwmFlush();
                var pixels = Picture(handle(), out var bounds);
                int width = bounds.Right - bounds.Left, white = 0;
                for (var row = 0; row < 10; row++)
                for (var x = width / 5; x < width * 4 / 5; x++)
                {
                    ExpectDark(pixels, bounds, x, row, $"{window.Title} {when}", "top", row);
                }
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    if (pixels[i] > 0xf0 && pixels[i + 1] > 0xf0 && pixels[i + 2] > 0xf0) white++;
                }
                Expect(white < pixels.Length / 4 / 100, $"{window.Title}: {white} of {pixels.Length / 4} pixels are white {when}.");
            }
        }
    }

    private static void EdgesStillResize(NativeTelemetryWindowBase[] windows)
    {
        foreach (var window in windows)
        {
            var handle = ShowCloaked(window);
            Expect(GetWindowRect(handle, out var r), "The window has no rectangle.");
            int x = (r.Left + r.Right) / 2, y = (r.Top + r.Bottom) / 2;
            foreach (var (edge, answer, px, py) in new[]
                     {
                         ("left", 10, r.Left + 2, y), ("right", 11, r.Right - 3, y), ("top", 12, x, r.Top + 2), ("bottom", 15, x, r.Bottom - 3),
                         ("top left", 13, r.Left + 12, r.Top + 2), ("top right", 14, r.Right - 13, r.Top + 2),
                         ("bottom left", 16, r.Left + 12, r.Bottom - 3), ("bottom right", 17, r.Right - 13, r.Bottom - 3),
                         ("middle", 1, x, y),
                     })
            {
                var hit = (int)SendMessageW(handle, 0x0084, 0, (px & 0xffff) | (py & 0xffff) << 16);
                Expect(hit == answer, $"{window.Title}: the {edge} answers {hit} instead of {answer}.");
            }
            window.Close();
        }
    }

    private static void TextsFitTheSmallestSize(NativeTelemetryWindowBase[] windows)
    {
        foreach (var window in windows)
        {
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            ShowCloaked(window);
            var content = (FrameworkElement)window.Content;
            var boxes = new List<(string Text, Rect Box)>();
            foreach (var text in Visuals(content).OfType<TextBlock>().Where(static t => t.IsVisible && t.Text.Length > 0))
            {
                var whole = new TextBlock
                {
                    Text = text.Text, FontSize = text.FontSize, FontFamily = text.FontFamily, FontWeight = text.FontWeight,
                    TextWrapping = text.TextWrapping
                };
                TextOptions.SetTextFormattingMode(whole, TextFormattingMode.Display);
                VisualTreeHelper.SetRootDpi(whole, VisualTreeHelper.GetDpi(text));
                var room = LayoutInformation.GetLayoutSlot(text).Width - text.Margin.Left - text.Margin.Right;
                whole.Measure(new Size(text.TextWrapping == TextWrapping.Wrap ? Math.Max(0, room) : double.PositiveInfinity, double.PositiveInfinity));
                Expect(whole.DesiredSize.Width <= room + 1 && whole.DesiredSize.Height <= text.ActualHeight + 1,
                    $"{window.Title}: \"{text.Text}\" needs {whole.DesiredSize.Width:0}x{whole.DesiredSize.Height:0} and gets {room:0}x{text.ActualHeight:0}.");
                var box = text.TransformToAncestor(content).TransformBounds(new Rect(text.RenderSize));
                Expect(box.Left >= -1 && box.Right <= content.ActualWidth + 1 && box.Top >= -1 && box.Bottom <= content.ActualHeight + 1,
                    $"{window.Title}: \"{text.Text}\" lies outside the window.");
                foreach (var other in boxes)
                {
                    var shared = Rect.Intersect(box, other.Box);
                    Expect(shared.IsEmpty || shared.Width < 1 || shared.Height < 2, $"{window.Title}: \"{text.Text}\" lies on \"{other.Text}\".");
                }
                boxes.Add((text.Text, box));
            }
            Expect(boxes.Count > 10, $"{window.Title}: only {boxes.Count} texts were found.");
            Expect(Visuals(content).OfType<ScrollViewer>().All(static s => s.ComputedVerticalScrollBarVisibility != Visibility.Visible),
                $"{window.Title}: a part of it has to be scrolled to.");
            window.Close();
        }
    }

    private static NativeTelemetryWindowBase[] Windows(string root)
    {
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        var sampler = new NativeTelemetrySampler(
            new DashboardSnapshotProvider(new TelemetryRepository(Path.Combine(root, "never-opened.db"))),
            new CodexProcessMonitor(sampleHostProcesses: false), Look);
        // An answer from the future is always young enough, so the strip never goes to the database.
        var cache = typeof(NativeTelemetrySampler).GetField("_cache", Any)!.GetValue(sampler)!;
        cache.GetType().GetMethod("Publish", Any)!.Invoke(cache, [Snapshot(), Stopwatch.GetTimestamp() + 3600 * Stopwatch.Frequency]);
        return
        [
            new NativeCompactWindow(sampler, settings, static () => { }),
            new NativeOverlayWindow(sampler, settings, static () => { }, balances: true),
            new NativeOverlayWindow(sampler, settings, static () => { }),
        ];
    }

    private static readonly DateTimeOffset At = new(DateTime.Today.AddHours(3));

    private static QuickLookSnapshot Look() => new(At, At.AddDays(1), [], 123_456_789, "partial")
    {
        Quota =
        [
            new QuotaFigure("openai.5h", "openai", "current", 300, "codex_jsonl", 97.4, At.AddDays(-1), At.AddDays(6), At.AddDays(6), "unconfirmed").At(At),
            new QuotaFigure("openai.7d", "openai", "current", 10080, "codex_app_server_v2", 82.5, At.AddDays(-1), At.AddDays(6), At.AddDays(6)).At(At),
            new QuotaFigure("claude.personal.5h", "anthropic", "personal", 300, "claude_native", 99.95, At.AddDays(-1), At.AddDays(6), At.AddDays(6)).At(At),
            new QuotaFigure("claude.personal.7d", "anthropic", "personal", 10080, "claude_native", 97.4, At.AddDays(-1), At.AddHours(-1), At.AddDays(6)).At(At),
            new QuotaFigure("google.gemini.5h", "google", "gemini", 300, "antigravity", 99.95, At, At.AddDays(6), At.AddDays(6)).At(At),
            new QuotaFigure("google.gemini.7d", "google", "gemini", 10080, "antigravity", 74.2, At.AddDays(-1), At.AddDays(6), At.AddDays(6)).At(At),
        ]
    };

    private static NativeTelemetrySnapshot Snapshot()
    {
        QuotaWindowStatus Window(string name, double used, int minutes, bool stale) => new(
            name, used, minutes, At.AddDays(6), null, QuotaSources.CodexAppServerV2, At, At, stale, stale, false,
            ProvenanceGrade.OfficialLive);
        var primary = Window("primary", 0, 300, false);
        var secondary = Window("secondary", 10, 10080, true);
        return new(At, 0, primary.ResetsAt, ProvenanceGrade.OfficialLive, [primary, secondary], 1_234_567_890, 12, 100,
            new ProjectIdentity("p", "restore-tokenscope", null, "path", "high"), "gpt-6.3-astra-codex", At,
            99.9, 23_456_789_012, 12_345_678_901, 12, 134, 146)
        {
            QuotaAssessment = new([primary, secondary], primary, secondary, primary, [QuotaSources.CodexAppServerV2], 0, true, true, false)
        };
    }

    private static Func<nint> Cloak(Window window)
    {
        window.ShowActivated = false;
        window.Topmost = false;
        nint handle = 0;
        window.SourceInitialized += (_, _) =>
        {
            handle = new WindowInteropHelper(window).Handle;
            var on = 1;
            Expect(DwmSetWindowAttribute(handle, 13, ref on, sizeof(int)) == 0, "Windows did not cloak the window.");
        };
        return () => handle;
    }

    private static nint ShowCloaked(NativeTelemetryWindowBase window)
    {
        var handle = Cloak(window);
        var drawn = false;
        window.ContentRendered += (_, _) => drawn = true;
        window.ShowWithoutActivation();
        for (var i = 0; i < 100 && !drawn; i++) Pump(50);
        Expect(drawn, "The window drew nothing.");
        Pump(100);
        return handle();
    }

    private static IEnumerable<DependencyObject> Visuals(DependencyObject node)
    {
        yield return node;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        foreach (var item in Visuals(VisualTreeHelper.GetChild(node, i)))
        {
            yield return item;
        }
    }

    private static void ExpectDark(byte[] pixels, Bounds window, int x, int y, string name, string side, int depth)
    {
        var at = (y * (window.Right - window.Left) + x) * 4;
        // The lightest line the windows draw themselves is their own border, 25303d.
        Expect(pixels[at] < 90 && pixels[at + 1] < 90 && pixels[at + 2] < 90,
            $"{name}: pixel {depth} from the {side} is #{pixels[at + 2]:x2}{pixels[at + 1]:x2}{pixels[at]:x2}.");
    }

    // WPF hands Windows no content while the display is off. Edges and colours can still be told then, lost content cannot.
    private static void ExpectContent(byte[] pixels, string message)
    {
        if (Lettering(pixels) <= 500) ExpectDisplayOff(message);
    }

    private static void ExpectDisplayOff(string message)
    {
        Expect(DisplayIsOff(), message);
        if (_noted) return;
        _noted = true;
        Console.WriteLine("NOTE the display is off: whether a native window keeps its content was NOT checked. Run this again with the display on.");
    }

    private static bool _noted;

    private static bool DisplayIsOff()
    {
        // Windows answers a new subscriber with the present state: 0 off, 1 on, 2 dimmed.
        var state = -1;
        using var answered = new ManualResetEventSlim();
        DisplayStateChanged callback = (_, _, setting) =>
        {
            state = Marshal.ReadInt32(setting, 20); // behind the setting's name and the length of its value
            answered.Set();
            return 0;
        };
        var subscription = new Subscription { Callback = Marshal.GetFunctionPointerForDelegate(callback) };
        var console = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");
        if (PowerSettingRegisterNotification(ref console, 2, ref subscription, out var registration) != 0) return false;
        _ = answered.Wait(2000);
        _ = PowerSettingUnregisterNotification(registration);
        GC.KeepAlive(callback);
        return state == 0;
    }

    // Pixels as light as text, by their green part: the fourth byte of each is always 255 and says nothing.
    private static int Lettering(byte[] pixels)
    {
        var count = 0;
        for (var i = 1; i < pixels.Length; i += 4)
        {
            if (pixels[i] > 140) count++;
        }
        return count;
    }

    private static byte[] Picture(nint window, out Bounds bounds)
    {
        Expect(GetWindowRect(window, out bounds), "The window has no rectangle.");
        int width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;
        var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        var dc = CreateCompatibleDC(0);
        var bitmap = CreateDIBSection(dc, ref info, 0, out var bits, 0, 0);
        var previous = SelectObject(dc, bitmap);
        try
        {
            Expect(PrintWindow(window, dc, 2), "Windows gave no picture of the window."); // 2: as composed, frame included
            var pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return pixels;
        }
        finally
        {
            _ = SelectObject(dc, previous);
            _ = DeleteObject(bitmap);
            _ = DeleteDC(dc);
        }
    }

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static async Task OnUiThread(Action<NativeTelemetryWindowBase[]> spec)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"tokenscope-frame-{Guid.NewGuid():N}")).FullName;
        var finished = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            // As the program's manifest has it. Without this the picture is a scaled one and its edges are blurred.
            _ = SetThreadDpiAwarenessContext(-4);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            NativeTelemetryWindowBase[] windows = [];
            Exception? failure = null;
            try
            {
                windows = Windows(root);
                spec(windows);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            try
            {
                foreach (var window in windows) window.Close();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
            // Only now: the program ends after its last spec, and would take the windows away from under the clean-up.
            if (failure is null) finished.SetResult();
            else finished.SetException(failure);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            await finished.Task;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Position { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, Bits;
        public int Compression, ImageSize, X, Y, Used, Important, Color;
    }

    private delegate uint DisplayStateChanged(nint context, uint type, nint setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct Subscription { public nint Callback, Context; }

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingRegisterNotification(ref Guid setting, uint flags, ref Subscription recipient, out nint registration);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingUnregisterNotification(nint registration);

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Bounds bounds);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint window, out Bounds bounds);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint window, ref Position point);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint w, nint l);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(nint window, nint part, nint region, uint flags);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint window, nint dc, uint flags);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint item);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint item);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, int attribute, out Bounds value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}

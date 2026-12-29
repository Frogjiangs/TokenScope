using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace TokenScope.App.Desktop;

// Per-monitor-aware Win32 coordinates remain in device pixels even when a
// display is to the left of the primary monitor or has a different scale.
internal static class NativeWindowPlacement
{
    private const int DisplayChanged = 0x007e;
    private const int SettingsChanged = 0x001a;
    private const int DpiChanged = 0x02e0;
    private const uint KeepOrderAndFocus = 0x0004 | 0x0010;

    internal static System.Drawing.Point Position(Rectangle area, Rectangle rect, bool initial)
    {
        var maxX = Math.Max(area.Left, area.Right - rect.Width);
        var maxY = Math.Max(area.Top, area.Bottom - rect.Height);
        return new(Math.Clamp(initial ? maxX - 12 : rect.Left, area.Left, maxX),
            Math.Clamp(initial ? maxY - 12 : rect.Top, area.Top, maxY));
    }

    internal static Rectangle FitToWorkArea(Rectangle area, Rectangle rect, bool initial)
    {
        var bounded = new Rectangle(rect.Left, rect.Top, Math.Min(area.Width, rect.Width),
            Math.Min(area.Height, rect.Height));
        bounded.Location = Position(area, bounded, initial);
        return bounded;
    }

    internal static void Attach(Window window)
    {
        HwndSource? source = null;
        bool queued = false;
        var minWidth = window.MinWidth;
        var minHeight = window.MinHeight;
        void Fit(bool initial)
        {
            queued = false;
            if (source is not { IsDisposed: false } live || window.Opacity <= 0 || !window.IsVisible
                || window.WindowState != WindowState.Normal || !GetWindowRect(live.Handle, out var bounds)) return;
            var rect = Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
            var screen = initial ? Forms.Screen.FromPoint(Forms.Cursor.Position) : Forms.Screen.FromRectangle(rect);
            var area = screen.WorkingArea;
            if (area.Width <= 0 || area.Height <= 0) return;
            var dpi = VisualTreeHelper.GetDpi(window);
            window.MinWidth = Math.Min(minWidth, Math.Floor(area.Width / dpi.DpiScaleX));
            window.MinHeight = Math.Min(minHeight, Math.Floor(area.Height / dpi.DpiScaleY));
            var next = FitToWorkArea(area, rect, initial);
            if (rect != next)
                _ = SetWindowPos(live.Handle, 0, next.X, next.Y, next.Width, next.Height, KeepOrderAndFocus);
        }
        nint Hook(nint handle, int msg, nint w, nint l, ref bool handled)
        {
            if (!queued && msg is DisplayChanged or DpiChanged or SettingsChanged)
            {
                queued = true;
                window.Dispatcher.BeginInvoke(new Action(() => Fit(false)), DispatcherPriority.Loaded);
            }
            return 0;
        }
        window.Loaded += (_, _) =>
        {
            if (source is not null || window.Opacity <= 0) return;
            source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            source?.AddHook(Hook);
            Fit(true);
        };
        window.Closed += (_, _) =>
        {
            if (source is { IsDisposed: false }) source.RemoveHook(Hook);
            source = null;
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Bounds { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    internal static extern bool GetWindowRect(nint handle, out Bounds bounds);

    [DllImport("user32.dll")]
    internal static extern bool SetWindowPos(nint handle, nint after, int x, int y, int width, int height, uint flags);
}

/// <summary>
/// Windows paints the top resize border of a window without a title bar as a strip in the title bar colour, white by
/// default. The content takes that strip over. The other three borders stay with Windows: they are transparent, they are
/// where the window is resized, and a window without any border of its own loses its rounded corners.
/// Windows also shows white wherever WPF has not drawn yet: the whole window for its first frames, and the new part of a
/// window that is being enlarged. Those get the colour of the window.
/// </summary>
internal sealed class NativeWindowFrame
{
    private const int SizeChanged = 0x0005;
    private const int Minimized = 1;
    private const int EraseBackground = 0x0014;
    private const int CalculateClientArea = 0x0083;
    private const int HitTest = 0x0084;
    private const int PaintFrame = 0x0085;
    private const int Activation = 0x0086;
    internal const int HitLeft = 10;
    internal const int HitRight = 11;
    internal const int HitBottom = 15;
    internal const int HitBottomLeft = 16;
    internal const int HitBottomRight = 17;
    private const int Bottom = HitBottom;
    private const int BottomRight = HitBottomRight;
    private const int BottomToTop = 3; // HTTOP, HTTOPLEFT and HTTOPRIGHT are 12 to 14
    private const int BorderColor = 34;
    private const int CaptionColor = 35;
    private const uint NoColor = 0xfffffffe;
    private const uint RecalculateFrameOnly = 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020;
    internal const double InnerCornerDip = 12d;
    internal const double InnerEdgeDip = 6d;
    internal const double TopRightExclusionDip = 58d;
    private static nint _surface; // one brush for the life of the program

    private readonly Window _window;
    private readonly nint _handle;
    private HwndSource? _source;
    // The part, from the top left, that WPF has drawn. Erasing it would blank the readings until WPF draws again.
    private int _drawnWidth, _drawnHeight;
    private bool _needsDrawnSync;
    private bool _syncQueued;

    private NativeWindowFrame(Window window, nint handle)
    {
        _window = window;
        _handle = handle;
    }

    internal static void Attach(Window window, System.Windows.Media.Color surface)
    {
        var color = (uint)(surface.R | surface.G << 8 | surface.B << 16);
        if (_surface == 0) _surface = CreateSolidBrush(color);
        var handle = new WindowInteropHelper(window).Handle;
        var frame = new NativeWindowFrame(window, handle);
        window.ContentRendered += frame.OnContentRendered;
        window.IsVisibleChanged += frame.OnIsVisibleChanged;
        window.Closed += frame.OnClosed;
        frame._source = HwndSource.FromHwnd(handle);
        frame._source?.AddHook(frame.Hook);
        // Windows 11 draws a hairline around a window, in both of its states, and brings the strip back for a frame or two
        // when a window returns from the taskbar. Older versions refuse both settings.
        var none = NoColor;
        _ = DwmSetWindowAttribute(handle, BorderColor, ref none, sizeof(uint));
        _ = DwmSetWindowAttribute(handle, CaptionColor, ref color, sizeof(uint));
        _ = NativeWindowPlacement.SetWindowPos(handle, 0, 0, 0, 0, 0, RecalculateFrameOnly);
    }

    private bool CanResize =>
        _window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;

    private void OnContentRendered(object? sender, EventArgs args)
    {
        _needsDrawnSync = false;
        if (_window.IsVisible && _window.WindowState != WindowState.Minimized
            && GetClientRect(_handle, out var client))
        {
            (_drawnWidth, _drawnHeight) = (client.Right, client.Bottom);
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (!_window.IsVisible)
        {
            ResetDrawnSurface();
        }
        else if (_needsDrawnSync)
        {
            ScheduleDrawnSync();
        }
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        _window.ContentRendered -= OnContentRendered;
        _window.IsVisibleChanged -= OnIsVisibleChanged;
        _window.Closed -= OnClosed;
        if (_source is { IsDisposed: false })
        {
            _source.RemoveHook(Hook);
        }

        _source = null;
    }

    private void ResetDrawnSurface()
    {
        _drawnWidth = 0;
        _drawnHeight = 0;
        _needsDrawnSync = true;
    }

    private void ScheduleDrawnSync()
    {
        if (_syncQueued) return;
        _syncQueued = true;
        _window.Dispatcher.BeginInvoke(new Action(() =>
        {
            _syncQueued = false;
            if (!_window.IsVisible || _window.WindowState == WindowState.Minimized) return;
            _needsDrawnSync = false;
            if (GetClientRect(_handle, out var client))
            {
                (_drawnWidth, _drawnHeight) = (client.Right, client.Bottom);
            }
        }), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Computes inner client-area resize hit codes (12 DIP bottom corners, 6 DIP
    /// bottom/left/right edges, excluding the top-right close/header zone) so frameless
    /// dark windows can be resized intuitively without a visible grip or DragMove() conflict.
    /// </summary>
    internal static int HitClientResizeBorder(
        int clientX,
        int clientY,
        int clientWidth,
        int clientHeight,
        double dpiScaleX = 1d,
        double dpiScaleY = 1d,
        double topRightExclusionDip = TopRightExclusionDip)
    {
        if (clientX < 0 || clientY < 0 || clientX >= clientWidth || clientY >= clientHeight)
        {
            return 0;
        }

        var scaleX = dpiScaleX > 0d && double.IsFinite(dpiScaleX) ? dpiScaleX : 1d;
        var scaleY = dpiScaleY > 0d && double.IsFinite(dpiScaleY) ? dpiScaleY : 1d;
        var cornerX = Math.Max(1, (int)Math.Ceiling(InnerCornerDip * scaleX));
        var cornerY = Math.Max(1, (int)Math.Ceiling(InnerCornerDip * scaleY));
        var edgeX = Math.Max(1, (int)Math.Ceiling(InnerEdgeDip * scaleX));
        var edgeY = Math.Max(1, (int)Math.Ceiling(InnerEdgeDip * scaleY));
        if (clientWidth <= cornerX * 2 || clientHeight <= cornerY * 2)
        {
            return 0;
        }

        var fromLeft = clientX;
        var fromRight = clientWidth - 1 - clientX;
        var fromBottom = clientHeight - 1 - clientY;

        if (fromRight < cornerX && fromBottom < cornerY)
        {
            return HitBottomRight;
        }

        if (fromLeft < cornerX && fromBottom < cornerY)
        {
            return HitBottomLeft;
        }

        if (fromBottom < edgeY)
        {
            return HitBottom;
        }

        var topExclusionY = Math.Max(0, (int)Math.Ceiling(topRightExclusionDip * scaleY));
        if (fromRight < edgeX && clientY >= topExclusionY)
        {
            return HitRight;
        }

        if (fromLeft < edgeX && clientY >= topExclusionY)
        {
            return HitLeft;
        }

        return 0;
    }

    internal static bool IsClientResizeZone(
        System.Windows.Point pointDip,
        double widthDip,
        double heightDip,
        double topRightExclusionDip = TopRightExclusionDip)
    {
        if (!double.IsFinite(pointDip.X) || !double.IsFinite(pointDip.Y)
            || !double.IsFinite(widthDip) || !double.IsFinite(heightDip)
            || widthDip <= 0d || heightDip <= 0d)
        {
            return false;
        }

        return HitClientResizeBorder(
            (int)Math.Floor(pointDip.X),
            (int)Math.Floor(pointDip.Y),
            (int)Math.Round(widthDip),
            (int)Math.Round(heightDip),
            1d,
            1d,
            topRightExclusionDip) != 0;
    }

    private nint Hook(nint handle, int msg, nint w, nint l, ref bool handled)
    {
        switch (msg)
        {
            case SizeChanged when w != Minimized: // which reports a size of nothing, and the picture is still there afterwards
                _drawnWidth = Math.Min(_drawnWidth, (int)(l & 0xffff));
                _drawnHeight = Math.Min(_drawnHeight, (int)(l >> 16 & 0xffff));
                if (_needsDrawnSync && _window.IsVisible)
                {
                    ScheduleDrawnSync();
                }
                return 0;

            case EraseBackground when GetClientRect(handle, out var client):
                var right = client;
                var below = client;
                right.Left = Math.Min(_drawnWidth, client.Right);
                below.Top = Math.Min(_drawnHeight, client.Bottom);
                _ = FillRect(w, ref right, _surface);
                _ = FillRect(w, ref below, _surface);
                if (_drawnWidth > 0) (_drawnWidth, _drawnHeight) = (client.Right, client.Bottom);
                handled = true;
                return 1;

            case PaintFrame:
                // Windows still takes the first rows of the content for its border. The other three have no picture.
                handled = true;
                return 0;

            case Activation:
                handled = true;
                return DefWindowProcW(handle, msg, w, -1); // the change of state without painting the border again

            // A maximized window hangs over the edges of the screen by its borders and keeps all four.
            case CalculateClientArea when !IsZoomed(handle):
                handled = true;
                return KeepTop(handle, msg, w, l);

            case HitTest when !IsZoomed(handle):
                var hit = HitTop(handle, msg, w, l);
                if (hit == 0 && CanResize)
                {
                    hit = HitInnerResize(handle, l);
                }
                handled = hit != 0;
                return hit;

            default:
                return 0;
        }
    }

    private nint HitInnerResize(nint handle, nint l)
    {
        if (!GetClientRect(handle, out var client) || client.Right <= 0 || client.Bottom <= 0)
        {
            return 0;
        }

        var origin = new ClientPoint();
        if (!ClientToScreen(handle, ref origin))
        {
            return 0;
        }

        var screenX = (short)(l & 0xffff);
        var screenY = (short)((l >> 16) & 0xffff);
        var dpi = VisualTreeHelper.GetDpi(_window);
        return HitClientResizeBorder(
            screenX - origin.X,
            screenY - origin.Y,
            client.Right,
            client.Bottom,
            dpi.DpiScaleX,
            dpi.DpiScaleY);
    }

    // Both forms of this message start with the rectangle: the window on the way in, the client area on the way out.
    private static nint KeepTop(nint handle, int msg, nint w, nint l)
    {
        var top = Marshal.PtrToStructure<NativeWindowPlacement.Bounds>(l).Top;
        var result = DefWindowProcW(handle, msg, w, l);
        var client = Marshal.PtrToStructure<NativeWindowPlacement.Bounds>(l);
        client.Top = top;
        Marshal.StructureToPtr(client, l, false);
        return result;
    }

    // The strip still resizes the window. It answers what Windows answers for the same place in the bottom border, which
    // has the right height and corners at every scale.
    private static nint HitTop(nint handle, int msg, nint w, nint l)
    {
        if (!NativeWindowPlacement.GetWindowRect(handle, out var window)) return 0;
        var y = (short)(l >> 16);
        var mirrored = window.Top + window.Bottom - 1 - y;
        if (y >= mirrored) return 0;
        var hit = DefWindowProcW(handle, msg, w, (l & 0xffff) | (nint)(mirrored & 0xffff) << 16);
        return hit is >= Bottom and <= BottomRight ? hit - BottomToTop : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientPoint { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint handle, ref ClientPoint point);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint handle, int msg, nint w, nint l);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(nint handle);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint handle, out NativeWindowPlacement.Bounds bounds);

    [DllImport("user32.dll")]
    private static extern int FillRect(nint dc, ref NativeWindowPlacement.Bounds bounds, nint brush);

    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint color);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint handle, int attribute, ref uint value, int size);
}

using System.Runtime.InteropServices;
using Avalonia;
using SCSKiller.Core.App;

namespace SCSKiller.Ui.Platform;

/// <summary>window.json's bounds through Get/SetWindowPlacement: the restored bounds in workspace pixels, so a maximized or
/// minimized window keeps where it restores to, and bounds on a monitor that's gone are moved onto one by Windows.</summary>
static class WindowPlacement
{
    /// <summary>Puts the hidden window at <paramref name="saved"/>'s restored bounds without showing it. Returns its client
    /// size in DIPs, for Avalonia to show it at that size. Null: Windows refused.</summary>
    public static (double Width, double Height)? Restore(nint hwnd, WindowBounds saved)
    {
        var wp = new Placement
        {
            Length = Marshal.SizeOf<Placement>(), ShowCmd = SwHide,
            Normal = new(saved.Left, saved.Top, saved.Left + saved.Width, saved.Top + saved.Height),
        };
        var dpi = GetDpiForWindow(hwnd);
        if (!SetWindowPlacement(hwnd, ref wp)) return null;
        // moved onto a monitor of another scale: WM_DPICHANGED resized it on the way. It is there now, so the bounds stick.
        if (GetDpiForWindow(hwnd) != dpi) SetWindowPlacement(hwnd, ref wp);
        return ClientSize(hwnd);
    }

    /// <summary>Shrinks the hidden window to <paramref name="area"/> where it is larger. <paramref name="first"/>: the client
    /// size in pixels it will show at, for a window without a saved placement, which also moves inside. A saved one stays as it
    /// is where it fits or lies on more than one of <paramref name="areas"/>. The client area is what counts: the frame around
    /// it is the invisible resize border. Returns its new client size in DIPs, null: left as it is.</summary>
    public static (double Width, double Height)? Fit(nint hwnd, PixelRect area, IEnumerable<PixelRect> areas, (double Width, double Height)? first)
    {
        // a window not placed yet still has the standard title bar's frame
        SetWindowPos(hwnd, 0, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        var at = new NativePoint();
        if (!GetWindowRect(hwnd, out var frame) || !GetClientRect(hwnd, out var client) || !ClientToScreen(hwnd, ref at)) return null;
        var (width, height) = first is { } f ? ((int)f.Width, (int)f.Height) : (client.Right, client.Bottom);
        if (first == null && areas.Count(a => a.Intersects(new(at.X, at.Y, width, height))) > 1) return null;
        var inside = first != null || width > area.Width || height > area.Height;
        var (x, fitWidth) = Along(at.X, width, area.X, area.Width, inside);
        var (y, fitHeight) = Along(at.Y, height, area.Y, area.Height, inside);
        if ((x, y, fitWidth, fitHeight) == (at.X, at.Y, width, height)) return null;
        return SetWindowPos(hwnd, 0, frame.Left + x - at.X, frame.Top + y - at.Y, frame.Right - frame.Left - client.Right + fitWidth,
            frame.Bottom - frame.Top - client.Bottom + fitHeight, SwpNoZOrder | SwpNoActivate) ? ClientSize(hwnd) : null;
    }

    /// <summary><see cref="Fit"/> along one axis. One that fits stays where it is unless <paramref name="inside"/>.</summary>
    static (int At, int Length) Along(int at, int length, int from, int area, bool inside) =>
        length > area ? (from, area) : (inside ? Math.Clamp(at, from, from + area - length) : at, length);

    static (double Width, double Height) ClientSize(nint hwnd)
    {
        GetClientRect(hwnd, out var client);
        double scale = GetDpiForWindow(hwnd) / 96.0;
        // half a pixel more: Avalonia truncates DIPs × scale back to pixels, and a pixel less would resize the window
        return ((client.Right + 0.5) / scale, (client.Bottom + 0.5) / scale);
    }

    /// <summary>The restored bounds, also while maximized or minimized, and whether it shows maximized. Null: no placement.</summary>
    public static WindowBounds? Read(nint hwnd)
    {
        var wp = new Placement { Length = Marshal.SizeOf<Placement>() };
        if (!GetWindowPlacement(hwnd, ref wp)) return null;
        var r = wp.Normal;
        return new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, WindowBounds.WasMaximized(wp.ShowCmd, wp.Flags));
    }

    const int SwHide = 0;
    const uint SwpNoSize = 0x1, SwpNoMove = 0x2, SwpNoZOrder = 0x4, SwpNoActivate = 0x10, SwpFrameChanged = 0x20;

    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(nint hwnd, ref NativePoint point);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowPlacement(nint hwnd, ref Placement wp);
    [DllImport("user32.dll")] static extern bool SetWindowPlacement(nint hwnd, ref Placement wp);

    [StructLayout(LayoutKind.Sequential)] record struct NativePoint(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] record struct NativeRect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)] struct Placement { public int Length, Flags, ShowCmd; public NativePoint Min, Max; public NativeRect Normal; }
}

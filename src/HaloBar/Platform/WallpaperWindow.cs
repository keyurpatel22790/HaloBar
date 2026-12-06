using System.Runtime.InteropServices;
using SkiaSharp;
using static HaloBar.Platform.Native;

namespace HaloBar.Platform;

/// <summary>
/// Finds the desktop's wallpaper layer so a window can be drawn as live wallpaper — behind the icons.
/// On Windows 11 24H2+ the desktop is "raised": Progman carries a layered icon window
/// (SHELLDLL_DefView) with Explorer's wallpaper WorkerW as a child beneath it. Per Microsoft's
/// guidance, a live-wallpaper window must be a WS_EX_LAYERED child of Progman, z-ordered under the
/// icons and above WorkerW. Older builds keep WorkerW as a sibling after the icon host.
/// </summary>
internal static class DesktopLayer
{
    public static IntPtr Progman { get; private set; }
    public static IntPtr Worker { get; private set; }
    public static IntPtr ShellView { get; private set; }
    /// <summary>The virtual screen's top-left, to turn screen coordinates into layer-relative ones.</summary>
    public static (int X, int Y) Origin { get; private set; }

    private static WndEnumProc? _enum;

    public static void Ensure()
    {
        Origin = (GetSystemMetrics(76 /* SM_XVIRTUALSCREEN */), GetSystemMetrics(77 /* SM_YVIRTUALSCREEN */));
        var ok = Progman != IntPtr.Zero && IsWindow(Progman) && Worker != IntPtr.Zero && IsWindow(Worker) && ShellView != IntPtr.Zero && IsWindow(ShellView);
        if (ok) return;
        Progman = FindWindowW("Progman", null);
        if (Progman == IntPtr.Zero) return;
        // One poke spawns the wallpaper WorkerW (a second would remove the fresh one).
        SendMessageTimeoutW(Progman, 0x052C, (IntPtr)0xD, (IntPtr)0x1, 0, 1000, out _);

        // The icons: a child of Progman on 24H2, or found by enumerating on older builds.
        ShellView = FindWindowExW(Progman, IntPtr.Zero, "SHELLDLL_DefView", null);

        // The wallpaper WorkerW: the full-screen one (skip Explorer's tiny helper WorkerWs). 24H2 keeps
        // it as a child of Progman; older builds as the sibling after the icon host.
        var cx = GetSystemMetrics(78 /* SM_CXVIRTUALSCREEN */);
        var worker = IntPtr.Zero;
        for (var w = FindWindowExW(Progman, IntPtr.Zero, "WorkerW", null); w != IntPtr.Zero; w = FindWindowExW(Progman, w, "WorkerW", null))
        {
            GetWindowRect(w, out var r);
            if (r.Right - r.Left >= cx / 2) { worker = w; break; }
        }
        if (worker == IntPtr.Zero)
        {
            IntPtr found = IntPtr.Zero;
            _enum = (top, _) =>
            {
                if (FindWindowExW(top, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                {
                    if (ShellView == IntPtr.Zero) ShellView = FindWindowExW(top, IntPtr.Zero, "SHELLDLL_DefView", null);
                    found = FindWindowExW(IntPtr.Zero, top, "WorkerW", null);
                }
                return true;
            };
            EnumWindows(_enum, IntPtr.Zero);
            worker = found;
        }
        Worker = worker;
        Log.Write($"Wallpaper: Progman 0x{Progman.ToInt64():X}, DefView {(ShellView != IntPtr.Zero ? "0x" + ShellView.ToInt64().ToString("X") : "none")}, WorkerW {(worker != IntPtr.Zero ? "0x" + worker.ToInt64().ToString("X") : "none")}");
    }

    /// <summary>
    /// Makes <paramref name="hwnd"/> a child of Progman, z-ordered just under the icons and above the
    /// wallpaper WorkerW — the arrangement that composites behind icons on the raised desktop. Used by
    /// both the blit wallpaper and the WebView2 one.
    /// </summary>
    public static void AttachBehindIcons(IntPtr hwnd, SKRectI bounds)
    {
        Ensure();
        if (Progman == IntPtr.Zero) return;
        var style = (long)GetWindowLongPtrW(hwnd, -16 /* GWL_STYLE */);
        style = (style & ~unchecked((long)0x80000000) /* ~WS_POPUP */) | 0x40000000 /* WS_CHILD */;
        SetWindowLongPtrW(hwnd, -16, new IntPtr(style));
        SetParent(hwnd, Progman);
        var below = ShellView != IntPtr.Zero ? ShellView : new IntPtr(1 /* HWND_BOTTOM */);
        SetWindowPos(hwnd, below, bounds.Left - Origin.X, bounds.Top - Origin.Y, bounds.Width, bounds.Height, 0x10 | 0x40 /* NOACTIVATE|SHOWWINDOW */);
        if (Worker != IntPtr.Zero) SetWindowPos(Worker, hwnd, 0, 0, 0, 0, 0x2 | 0x1 | 0x10 /* NOMOVE|NOSIZE|NOACTIVATE */);
    }

    public static void KeepBehindIcons(IntPtr hwnd)
    {
        Ensure();
        if (Worker != IntPtr.Zero) SetWindowPos(hwnd, ShellView != IntPtr.Zero ? ShellView : new IntPtr(1), 0, 0, 0, 0, 0x2 | 0x1 | 0x10);
        if (Worker != IntPtr.Zero) SetWindowPos(Worker, hwnd, 0, 0, 0, 0, 0x2 | 0x1 | 0x10);
    }

    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string? cls, string? name);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WndEnumProc proc, IntPtr param);
    private delegate bool WndEnumProc(IntPtr hwnd, IntPtr param);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
}

/// <summary>
/// A WS_EX_LAYERED window (constant alpha 255) covering one monitor, made a child of Progman and
/// z-ordered just under the icons and above the wallpaper WorkerW — the only arrangement DWM
/// composites behind the icons on the raised desktop. Frames are Skia bitmaps blitted with GDI; the
/// z-order is re-asserted in case Explorer rebuilds the desktop.
/// </summary>
internal sealed class WallpaperWindow : NativeWindow
{
    public SKRectI Bounds { get; }

    public WallpaperWindow(SKRectI bounds) : base("HaloBar.Wallpaper", WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, WS_POPUP)
    {
        Bounds = bounds;
        // Opaque constant alpha: this is what lets "blt" presents to the window show on the raised desktop.
        SetLayeredWindowAttributes(Handle, 0, 255, LWA_ALPHA);
    }

    /// <summary>Makes the window a child of Progman, z-ordered under the icons and above WorkerW.</summary>
    public void AttachToDesktop()
    {
        DesktopLayer.Ensure();
        if (DesktopLayer.Progman == IntPtr.Zero) return;
        // Become a child window, then adopt Progman as the parent.
        var style = (long)GetWindowLongPtrW(Handle, GWL_STYLE);
        style = (style & ~WS_POPUP_L) | WS_CHILD;
        SetWindowLongPtrW(Handle, GWL_STYLE, new IntPtr(style));
        SetParent(Handle, DesktopLayer.Progman);
        Place();
    }

    private void Place()
    {
        var (ox, oy) = DesktopLayer.Origin;
        // Insert just below the icons…
        var below = DesktopLayer.ShellView != IntPtr.Zero ? DesktopLayer.ShellView : new IntPtr(1 /* HWND_BOTTOM */);
        SetWindowPos(Handle, below, Bounds.Left - ox, Bounds.Top - oy, Bounds.Width, Bounds.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        // …and push the wallpaper WorkerW below us, so the static wallpaper no longer covers us.
        if (DesktopLayer.Worker != IntPtr.Zero)
            SetWindowPos(DesktopLayer.Worker, Handle, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>Re-asserts the z-order in case Explorer rebuilt the desktop.</summary>
    public void KeepBehindIcons()
    {
        DesktopLayer.Ensure();
        Place();
    }

    /// <summary>Blits a full top-down BGRA frame (window-sized) to the window with GDI.</summary>
    public unsafe void Blit(SKBitmap frame)
    {
        var dc = GetDC(Handle);
        if (dc == IntPtr.Zero) return;
        try
        {
            var header = new BITMAPINFOHEADER
            {
                Size = sizeof(BITMAPINFOHEADER), Width = frame.Width, Height = -frame.Height,
                Planes = 1, BitCount = 32, Compression = 0,
            };
            StretchDIBits(dc, 0, 0, Bounds.Width, Bounds.Height, 0, 0, frame.Width, frame.Height,
                frame.GetPixels(), ref header, 0 /* DIB_RGB_COLORS */, 0x00CC0020 /* SRCCOPY */);
        }
        finally { ReleaseDC(Handle, dc); }
    }

    protected override IntPtr? OnMessage(uint msg, IntPtr wParam, IntPtr lParam) => null;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    private const int GWL_STYLE = -16;
    private const long WS_CHILD = 0x40000000, WS_POPUP_L = unchecked((long)0x80000000);
    private const uint SWP_NOMOVE = 0x2, SWP_NOSIZE = 0x1, SWP_SHOWWINDOW = 0x40;

    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("gdi32.dll")] private static extern int StretchDIBits(IntPtr dc, int xDst, int yDst, int wDst, int hDst,
        int xSrc, int ySrc, int wSrc, int hSrc, IntPtr bits, ref BITMAPINFOHEADER info, uint usage, uint rop);
}

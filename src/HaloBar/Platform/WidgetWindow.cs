using System.Runtime.InteropServices;
using static HaloBar.Platform.Native;

namespace HaloBar.Platform;

/// <summary>
/// A small window on the desktop that one widget is drawn into (pixels come from a
/// DirectComposition visual, like the island's). It stays at the bottom of the window stack,
/// never takes focus unless a text box in it is being typed into, and can be dragged anywhere.
/// </summary>
internal sealed class WidgetWindow : NativeWindow
{
    private const int ExStyle = WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP;
    private const int DragThreshold = 4;
    private bool _typing, _pressed, _dragging, _blocked;
    private POINT _pressAt;
    private RECT _startRect;

    /// <summary>A click (not a drag), in window pixels.</summary>
    public event Action<int, int>? Clicked;
    /// <summary>The window was dragged to a new top-left, in screen pixels.</summary>
    public event Action<int, int>? Moved;
    public event Action? RightClicked;
    /// <summary>A drag was tried while the widget is locked in place.</summary>
    public event Action? DragBlocked;
    /// <summary>Whether the widget is locked in place (asked when a drag starts).</summary>
    public Func<bool>? IsLocked;
    public event Action<char>? CharTyped;
    public event Action<int>? KeyPressed;
    public event Action? FocusLost;
    public event Action? DpiChanged;

    public WidgetWindow() : base("HaloBar.Widget", ExStyle, WS_POPUP)
    {
        // A layered window stays invisible until it has an alpha; the real alpha comes from the swap chain.
        SetLayeredWindowAttributes(Handle, 0, 255, LWA_ALPHA);
    }

    public float Scale => GetDpiForWindow(Handle) / 96f;

    public void Place(int x, int y, int width, int height) =>
        SetWindowPos(Handle, HWND_BOTTOM, x, y, width, height, SWP_NOACTIVATE | SWP_SHOWWINDOW);

    /// <summary>
    /// Click-through: when on, the window ignores the mouse (WS_EX_TRANSPARENT) so every click falls through
    /// to the desktop beneath — icons and the desktop right-click menu work right under the widget. Off again,
    /// the widget takes the mouse back (drag, buttons). It's already layered, so transparent = click-through.
    /// </summary>
    public void SetClickThrough(bool on)
    {
        var style = (long)GetWindowLongPtrW(Handle, GWL_EXSTYLE);
        var next = on ? style | WS_EX_TRANSPARENT : style & ~(long)WS_EX_TRANSPARENT;
        if (next == style) return;
        SetWindowLongPtrW(Handle, GWL_EXSTYLE, new IntPtr(next));
        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | 0x20u /* SWP_FRAMECHANGED */);
    }

    public RECT Rect
    {
        get
        {
            GetWindowRect(Handle, out var r);
            return r;
        }
    }

    /// <summary>
    /// Other windows hide all of it (checked at the middle and near each corner), so drawing it
    /// would be wasted. It's drawn again as soon as any of it shows.
    /// </summary>
    public bool Covered
    {
        get
        {
            var r = Rect;
            const int inset = 6;
            POINT[] points =
            [
                new() { X = (r.Left + r.Right) / 2, Y = (r.Top + r.Bottom) / 2 },
                new() { X = r.Left + inset, Y = r.Top + inset }, new() { X = r.Right - inset, Y = r.Top + inset },
                new() { X = r.Left + inset, Y = r.Bottom - inset }, new() { X = r.Right - inset, Y = r.Bottom - inset },
            ];
            // Covered only when a genuine other app's window sits over every sample point. What does NOT
            // count: the desktop shell (icon host, list view, Progman, a WorkerW); HaloBar's own windows;
            // and the live wallpaper, which runs in a WebView2 child process of HaloBar (its Chromium window
            // is a separate, unparented top-level window that sits high in the HWND z-order yet is composited
            // behind everything). This matters most for a click-through widget: it's WS_EX_TRANSPARENT, so
            // WindowFromPoint looks straight past it to whatever is beneath — the shell or the wallpaper —
            // which must never be mistaken for something covering it, or it would stop redrawing for good.
            foreach (var p in points)
                if (!PointBlocked(p)) return false;
            return true;
        }
    }

    /// <summary>Whether a genuine other app's window (not us, our children, or the desktop shell) is over this point.</summary>
    private bool PointBlocked(POINT p)
    {
        var top = WindowFromPoint(p);
        if (top == IntPtr.Zero || top == Handle) return false;
        if (ClassOf(top) is "SHELLDLL_DefView" or "SysListView32" or "Progman" or "WorkerW") return false; // the desktop
        if (ClassOf(GetAncestor(top, 2 /* GA_ROOT */)).StartsWith("HaloBar.", StringComparison.Ordinal)) return false; // our own windows
        GetWindowThreadProcessId(top, out var pid);
        if (OwnProcessTree.IsOursOrWebView(pid)) return false; // us, our children, or any WebView2 (the live wallpaper)
        return true;
    }

    private static string ClassOf(IntPtr h)
    {
        var name = new char[64];
        var length = GetClassNameW(h, name, name.Length);
        return new string(name, 0, Math.Max(0, length));
    }

    /// <summary>Pointer position relative to the window, in pixels, or null when it's elsewhere.</summary>
    public (int X, int Y)? Cursor
    {
        get
        {
            GetCursorPos(out var p);
            var r = Rect;
            return WindowFromPoint(p) == Handle ? (p.X - r.Left, p.Y - r.Top) : null;
        }
    }

    /// <summary>
    /// The desktop window the widgets sit right above: the highest visible desktop layer (Progman, or
    /// a WorkerW) covering the main screen. Normally that's the bottom of the stack, so widgets stay
    /// under every app; "Show desktop" (Win+D) raises it over the apps, and the widgets rise with it.
    /// Nothing is ever made always-on-top, so a widget can't end up floating over an app.
    /// </summary>
    public static IntPtr DesktopAnchor()
    {
        var screenW = GetSystemMetrics(0);
        var screenH = GetSystemMetrics(1);
        var name = new char[32];
        for (var h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDNEXT))
        {
            if (!IsWindowVisible(h)) continue;
            var length = GetClassNameW(h, name, name.Length);
            var cls = new string(name, 0, Math.Max(0, length));
            if (cls is not ("Progman" or "WorkerW")) continue;
            GetWindowRect(h, out var r);
            if (r.Right - r.Left >= screenW && r.Bottom - r.Top >= screenH) return h;
        }
        return FindWindowW("Progman", null);
    }

    private static IntPtr _anchor;

    /// <summary>Puts the widget right above the desktop layer (with the other widgets), if it isn't already.</summary>
    public void Settle(IntPtr anchor)
    {
        if (AlwaysOnTop || anchor == IntPtr.Zero) return;
        _anchor = anchor;
        // A lift from an older HaloBar (always on top) is undone first.
        if (((long)GetWindowLongPtrW(Handle, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0)
            SetWindowPos(Handle, new IntPtr(-2) /* HWND_NOTOPMOST */, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        // Already in the run of widgets straight above the desktop: leave the stack alone.
        var name = new char[32];
        for (var h = GetWindow(anchor, GW_HWNDPREV); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDPREV))
        {
            if (h == Handle) return;
            var length = GetClassNameW(h, name, name.Length);
            if (new string(name, 0, Math.Max(0, length)) != "HaloBar.Widget") break;
        }
        SetWindowPos(Handle, InsertAbove(anchor), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    /// <summary>The "insert after" that lands a window directly above <paramref name="anchor"/>.</summary>
    private static IntPtr InsertAbove(IntPtr anchor)
    {
        var above = GetWindow(anchor, GW_HWNDPREV);
        // Nothing above, or only always-on-top windows (the taskbar): the top of the ordinary windows.
        if (above == IntPtr.Zero || ((long)GetWindowLongPtrW(above, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0) return IntPtr.Zero /* HWND_TOP */;
        return above;
    }

    /// <summary>Stays above other windows (the chat overlay) instead of on the desktop.</summary>
    public bool AlwaysOnTop { get; init; }

    /// <summary>Puts an always-on-top window back above other topmost windows.</summary>
    public void KeepOnTop() => SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

    public void BeginTyping()
    {
        if (_typing) return;
        _typing = true;
        var style = (long)GetWindowLongPtrW(Handle, GWL_EXSTYLE) & ~WS_EX_NOACTIVATE;
        SetWindowLongPtrW(Handle, GWL_EXSTYLE, new IntPtr(style));
        SetForegroundWindow(Handle);
        SetFocus(Handle);
    }

    public void EndTyping()
    {
        if (!_typing) return;
        _typing = false;
        var style = (long)GetWindowLongPtrW(Handle, GWL_EXSTYLE) | WS_EX_NOACTIVATE;
        SetWindowLongPtrW(Handle, GWL_EXSTYLE, new IntPtr(style));
    }

    protected override IntPtr? OnMessage(uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_WINDOWPOSCHANGING when !AlwaysOnTop:
                // Whatever else changes, stay under every app window, just above the desktop layer.
                // Not HWND_BOTTOM: that is under the desktop too, and a widget that was clicked or
                // typed into (Windows restacks it then) would vanish behind it.
                var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                var desktop = _anchor != IntPtr.Zero && IsWindow(_anchor) ? _anchor : DesktopAnchor();
                var above = desktop == IntPtr.Zero ? IntPtr.Zero : GetWindow(desktop, GW_HWNDPREV);
                if (above == Handle || (pos.flags & SWP_NOZORDER) != 0 && IsWidgetRunAbove(desktop)) pos.flags |= SWP_NOZORDER; // already right above it
                else
                {
                    pos.hwndInsertAfter = desktop != IntPtr.Zero ? InsertAbove(desktop) : HWND_BOTTOM;
                    pos.flags &= ~SWP_NOZORDER;
                }
                Marshal.StructureToPtr(pos, lParam, false);
                return IntPtr.Zero;
            case WM_MOUSEACTIVATE:
                return new IntPtr(_typing ? MA_ACTIVATE : MA_NOACTIVATE);
            case WM_LBUTTONDOWN:
                _pressed = true;
                _dragging = false;
                _blocked = false;
                _pressAt = ScreenPoint(lParam);
                _startRect = Rect;
                SetCapture(Handle);
                return IntPtr.Zero;
            case WM_MOUSEMOVE when _pressed:
                var now = ScreenPoint(lParam);
                if (!_dragging && !_blocked && Math.Abs(now.X - _pressAt.X) + Math.Abs(now.Y - _pressAt.Y) > DragThreshold)
                {
                    // Locked: the press stays a press, and the widget says why it won't move.
                    if (IsLocked?.Invoke() == true)
                    {
                        _blocked = true;
                        DragBlocked?.Invoke();
                    }
                    else _dragging = true;
                }
                // Only the position: sending it to the bottom here dropped it behind the desktop
                // while the desktop was in front (widgets are lifted above it then).
                if (_dragging)
                {
                    // Hold onto the mouse: a desktop-layer, no-activate window can have its capture yanked
                    // (e.g. another window grabbing the pointer). Re-assert it so the drag keeps tracking.
                    if (GetCapture() != Handle) SetCapture(Handle);
                    SetWindowPos(Handle, IntPtr.Zero, _startRect.Left + now.X - _pressAt.X, _startRect.Top + now.Y - _pressAt.Y, 0, 0,
                        SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER);
                }
                return IntPtr.Zero;
            case WM_CAPTURECHANGED:
                // Capture was taken away mid-drag. Commit where the widget is now so the move still saves,
                // instead of silently freezing and reverting to the old spot on the next restart.
                if (_dragging) { var cr = Rect; Moved?.Invoke(cr.Left, cr.Top); }
                _pressed = false;
                _dragging = false;
                _blocked = false;
                return IntPtr.Zero;
            case WM_LBUTTONUP:
                if (!_pressed) return IntPtr.Zero;
                // Clear the drag state BEFORE releasing capture: ReleaseCapture posts WM_CAPTURECHANGED back
                // to us, and we only want that handler to act on an *unexpected* capture loss, not this one.
                var wasDragging = _dragging;
                var wasBlocked = _blocked;
                _pressed = false;
                _dragging = false;
                _blocked = false;
                if (wasDragging)
                {
                    var r = Rect;
                    Moved?.Invoke(r.Left, r.Top);
                }
                else if (!wasBlocked) Clicked?.Invoke(LoWord(lParam), HiWord(lParam));
                ReleaseCapture();
                return IntPtr.Zero;
            case WM_RBUTTONUP:
                RightClicked?.Invoke();
                return IntPtr.Zero;
            case WM_CHAR:
                CharTyped?.Invoke((char)(long)wParam);
                return IntPtr.Zero;
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
                KeyPressed?.Invoke((int)(long)wParam);
                return IntPtr.Zero;
            case WM_KILLFOCUS:
                if (_typing) FocusLost?.Invoke();
                return IntPtr.Zero;
            case WM_SETCURSOR:
                SetCursor(LoadCursorW(IntPtr.Zero, IDC_HAND));
                return new IntPtr(1);
            case WM_DPICHANGED:
                DpiChanged?.Invoke();
                return IntPtr.Zero;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd, hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    private const uint WM_WINDOWPOSCHANGING = 0x46, SWP_NOZORDER = 0x4;
    private static readonly IntPtr HWND_BOTTOM = new(1);

    /// <summary>The pointer in screen pixels, from a mouse message (its position is relative to this window).</summary>
    private POINT ScreenPoint(IntPtr lParam)
    {
        var p = new POINT { X = LoWord(lParam), Y = HiWord(lParam) };
        ClientToScreen(Handle, ref p);
        return p;
    }

    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref POINT p);
    [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    private const uint GW_HWNDNEXT = 2;

    /// <summary>This widget is in the run of widgets directly above the desktop layer.</summary>
    private bool IsWidgetRunAbove(IntPtr desktop)
    {
        var name = new char[32];
        for (var h = GetWindow(desktop, GW_HWNDPREV); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDPREV))
        {
            if (h == Handle) return true;
            var length = GetClassNameW(h, name, name.Length);
            if (new string(name, 0, Math.Max(0, length)) != "HaloBar.Widget") return false;
        }
        return false;
    }
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr GetCapture();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string? className, string? windowName);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    private const uint GW_HWNDPREV = 3;
}

/// <summary>
/// Which processes a desktop widget must treat as "not a covering window": HaloBar itself, processes it
/// spawned, and every WebView2 host process (msedgewebview2.exe). The live web wallpaper runs in WebView2,
/// and its Chromium window is a separate top-level window composited behind everything — yet it sits high
/// in the HWND z-order and, because WebView2 keeps its browser process alive across HaloBar restarts, it
/// isn't even a child of the current HaloBar. So a widget (especially a click-through one, which is
/// transparent to WindowFromPoint) would mistake the wallpaper for an app covering it and stop redrawing.
/// Treating any WebView2 process as ours fixes that; the only cost is that a widget hidden behind some
/// other app's embedded web view keeps drawing — harmless, and rare.
/// The set is rebuilt at most about twice a second from a process snapshot — cheap at this cadence.
/// </summary>
internal static class OwnProcessTree
{
    public static readonly uint SelfPid = (uint)Environment.ProcessId;
    private static readonly object Sync = new();
    private static HashSet<uint> _ignore = [];
    private static long _builtAt;

    /// <summary>Whether <paramref name="pid"/> is HaloBar, a process it spawned, or a WebView2 host (the wallpaper).</summary>
    public static bool IsOursOrWebView(uint pid)
    {
        if (pid == 0) return false;
        if (pid == SelfPid) return true;
        lock (Sync)
        {
            if (_builtAt == 0 || Environment.TickCount64 - _builtAt > 2000) Rebuild();
            return _ignore.Contains(pid);
        }
    }

    private static void Rebuild()
    {
        _builtAt = Environment.TickCount64;
        var set = new HashSet<uint>();
        try
        {
            var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == new IntPtr(-1)) { _ignore = set; return; }
            try
            {
                var parent = new Dictionary<uint, uint>();
                var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
                if (Process32FirstW(snap, ref entry))
                    do
                    {
                        parent[entry.th32ProcessID] = entry.th32ParentProcessID;
                        // Any embedded web view: the live wallpaper is one, and it may not be parented to us.
                        if (string.Equals(entry.szExeFile, "msedgewebview2.exe", StringComparison.OrdinalIgnoreCase))
                            set.Add(entry.th32ProcessID);
                    }
                    while (Process32NextW(snap, ref entry));
                // Also everything whose chain of parents reaches HaloBar (the web drawer, any child tools).
                foreach (var pid in parent.Keys)
                {
                    var p = pid;
                    for (var guard = 0; guard < 64 && p != 0; guard++)
                    {
                        if (!parent.TryGetValue(p, out var par) || par == p) break;
                        if (par == SelfPid) { set.Add(pid); break; }
                        p = par;
                    }
                }
            }
            finally { CloseHandle(snap); }
        }
        catch { /* best effort: an empty set just risks the wallpaper briefly reading as a covering window */ }
        _ignore = set;
    }

    private const uint TH32CS_SNAPPROCESS = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32 entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32 entry);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
}

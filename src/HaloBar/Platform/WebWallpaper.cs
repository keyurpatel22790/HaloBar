using Microsoft.Web.WebView2.Core;
using SkiaSharp;
using static HaloBar.Platform.Native;

namespace HaloBar.Platform;

/// <summary>
/// A web live wallpaper: a WebView2 filling a window on the desktop's wallpaper layer, showing an
/// HTML/CSS/JS page (a folder's index.html, Lively-style). WebView2 composites its own GPU surface,
/// so this is a plain window (not the blit one). Created and driven on the window thread.
/// </summary>
internal sealed class WebWallpaper : NativeWindow, IDisposable
{
    private readonly SKRectI _bounds;
    private readonly Action<Action> _post;
    private readonly bool _interactive;
    private readonly string? _thumbKey;
    private volatile bool _thumbDone;
    private CoreWebView2Controller? _view;
    private CoreWebView2Environment? _env;
    private bool _disposed;

    // Offline asset cache: web wallpapers (Lively ports especially) often load scripts/textures from a CDN.
    // When that CDN dies the page goes black in a fresh WebView, even though Lively still shows it — because
    // Lively cached the bytes while the CDN was alive. We mirror that: serve any remote request from a local
    // cache keyed by the exact URL, and cache every remote response we do fetch, so a wallpaper keeps working
    // offline once seen. Lets dead-CDN wallpapers render unmodified. Folder: AppData\HaloBar\WebAssetCache.
    private readonly string _assetCache = System.IO.Path.Combine(AppPaths.Folder, "WebAssetCache");
    private const long MaxCachedAsset = 24 * 1024 * 1024;

    // Mouse forwarding (interactive wallpapers): a thread polls the cursor and PostMessages WM_MOUSE* to the
    // WebView2's Chromium input child, the way Lively forwards raw input. See StartForwarding.
    private Thread? _input;
    private volatile IntPtr _inputChild;
    private volatile bool _inputStop;
    private volatile bool _paused;
    private bool _lDown;
    private bool _readyPauseDone;
    // While paused: the last live frame, painted on the host window so a suspended wallpaper looks frozen
    // in place instead of going black.
    private System.Drawing.Bitmap? _frozen;

    // NOT layered: WebView2 paints through a DirectComposition visual that a WS_EX_LAYERED window never
    // composites, so a layered host shows nothing but black. A plain child of Progman (what Lively uses for
    // its web player) composites behind the icons fine. The blit wallpaper still needs layered; this one must not.
    public WebWallpaper(string indexHtml, SKRectI bounds, Action<Action> post, bool interactive = true, string? thumbKey = null) : base("HaloBar.WebWallpaper", WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, WS_POPUP)
    {
        _bounds = bounds;
        _post = post;
        _interactive = interactive;
        _thumbKey = thumbKey;
        ShowWindow(Handle, 4 /* SW_SHOWNOACTIVATE */);
        DesktopLayer.AttachBehindIcons(Handle, bounds);
        // Keep re-asserting our place just under the desktop icons. WebView2 creates its Chromium child
        // windows only after this first attach, and Explorer re-orders the desktop on refresh / resolution
        // changes; without this the webview drifts above the icon host (SHELLDLL_DefView) and swallows the
        // desktop's own mouse — notably right-click, so the desktop context menu stops appearing.
        SetTimer(Handle, ZOrderTimerId, 750, IntPtr.Zero);
        try
        {
            var options = new CoreWebView2EnvironmentOptions
            {
                // Let videos/animations play without a click (like a wallpaper), and keep the page's own
                // media off the hardware media keys so it never steals play/pause from the island's player.
                AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required --disable-features=HardwareMediaKeyHandling",
            };
            CoreWebView2Environment.CreateAsync(null, System.IO.Path.Combine(AppPaths.Folder, "WebViewWall"), options)
                .ContinueWith(t => _post(() => { if (t.IsCompletedSuccessfully && !_disposed) Ready(t.Result, indexHtml); else if (t.Exception != null) Log.Write($"Web wallpaper env: {t.Exception.Message}"); }));
        }
        catch (Exception ex) { Log.Write($"Web wallpaper: {ex.Message}"); }
    }

    private void Ready(CoreWebView2Environment env, string indexHtml)
    {
        _env = env;
        env.CreateCoreWebView2ControllerAsync(Handle).ContinueWith(made => _post(() =>
        {
            if (_disposed) { if (made.IsCompletedSuccessfully) made.Result.Close(); return; }
            if (!made.IsCompletedSuccessfully) { Log.Write("Web wallpaper: controller failed"); return; }
            _view = made.Result;
            _view.Bounds = new System.Drawing.Rectangle(0, 0, _bounds.Width, _bounds.Height);
            _view.DefaultBackgroundColor = System.Drawing.Color.Black;
            var web = _view.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.IsZoomControlEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            try
            {
                // Offline asset cache (see field note). Register before navigating so the very first requests —
                // the page's own scripts and textures — are served from cache when the CDN is gone.
                try
                {
                    System.IO.Directory.CreateDirectory(_assetCache);
                    web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                    web.WebResourceRequested += OnAssetRequested;
                    web.WebResourceResponseReceived += OnAssetResponse;
                }
                catch (Exception ex) { Log.Write($"Web wallpaper cache init: {ex.Message}"); }
                string uri;
                if (indexHtml.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    uri = indexHtml;
                else
                {
                    // Serve the wallpaper's folder over a private https host, the way Lively does, instead of
                    // file://. The page then runs as a secure context, so absolute paths ("/app.js"), ES modules
                    // and fetch() — all blocked under file:// — work. The host is a hash of the folder so each
                    // wallpaper gets its own origin.
                    var folder = System.IO.Path.GetDirectoryName(indexHtml)!;
                    var host = StableHost(folder);
                    web.SetVirtualHostNameToFolderMapping(host, folder, CoreWebView2HostResourceAccessKind.Allow);
                    uri = $"https://{host}/{System.IO.Path.GetFileName(indexHtml)}";
                }
                web.Navigate(uri);
                _view.IsVisible = true;
                Log.Write($"Web wallpaper: showing {indexHtml}{(_interactive ? " (interactive)" : "")}");
                // Interactive wallpapers (trails, particles, hover effects) want the cursor. Start forwarding
                // once the page's Chromium window exists, which is only after the first navigation completes.
                // Also, once the page has had a moment to paint, snapshot it for the gallery's preview thumbnail.
                web.NavigationCompleted += (_, _) =>
                {
                    if (_interactive) StartForwarding();
                    ScheduleThumbCapture();
                    // Honor a pause requested before the controller existed (app started with the wallpaper
                    // already paused): apply it once. Wait ~1.5 s first so WebGL/canvas pages render a real
                    // frame to freeze on, instead of capturing the still-black page right after load.
                    if (_paused && !_readyPauseDone)
                    {
                        _readyPauseDone = true;
                        new Thread(() => { Thread.Sleep(1500); _post(() => { if (_paused && !_disposed) ApplyPause(true); }); })
                        { IsBackground = true, Name = "HaloBar wallpaper start-pause" }.Start();
                    }
                };
            }
            catch (Exception ex) { Log.Write($"Web wallpaper navigate: {ex.Message}"); }
        }));
    }

    // ───────────────────────────── mouse forwarding ─────────────────────────────

    private const uint WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205;
    private const int MK_LBUTTON = 0x1, MK_RBUTTON = 0x2;
    private const int VK_LBUTTON = 0x01, VK_RBUTTON = 0x02;

    /// <summary>
    /// Forwards the desktop cursor to the wallpaper, so interactive web wallpapers respond — the way Lively
    /// does, but driven by a poll instead of raw input: a background thread PostMessages WM_MOUSE* straight to
    /// the WebView2's Chromium input child (its own window never sees desktop mouse messages otherwise). Only
    /// while the desktop itself is in front, so it never steals input from a focused app or game.
    /// </summary>
    private void StartForwarding()
    {
        if (_input != null || _inputStop) return;
        _input = new Thread(() =>
        {
            while (!_inputStop && !_disposed)
            {
                Thread.Sleep(12); // ~80 Hz, smooth enough for trails without burning a core
                try
                {
                    if (_inputChild == IntPtr.Zero) { _inputChild = FindInputChild(); if (_inputChild == IntPtr.Zero) continue; }
                    // Paused: the wallpaper must stop reacting to the cursor.
                    if (_paused) { ReleaseButtons(); continue; }
                    if (!DesktopInFront()) { ReleaseButtons(); continue; }
                    GetCursorPos(out var p);
                    if (p.X < _bounds.Left || p.X >= _bounds.Right || p.Y < _bounds.Top || p.Y >= _bounds.Bottom) { ReleaseButtons(); continue; }
                    // Don't forward input that lands on one of HaloBar's own windows (a desktop widget, the
                    // island, a panel). The user is interacting with that, not the wallpaper — and forwarding a
                    // click to the webview makes Chromium grab the mouse, stealing a widget's drag capture
                    // mid-drag so the widget freezes and never saves where it was dropped.
                    if (CursorOverOwnWindow(p)) { ReleaseButtons(); continue; }
                    int x = p.X - _bounds.Left, y = p.Y - _bounds.Top;
                    var lParam = (IntPtr)((y << 16) | (x & 0xFFFF));
                    // Only the left button and movement are forwarded. The RIGHT button is left entirely to the
                    // desktop: right-click on the wallpaper must raise Windows' own desktop context menu, and
                    // posting a WM_RBUTTONDOWN to the webview makes Chromium grab the mouse, stealing the click
                    // from the desktop icon host (SHELLDLL_DefView) so the menu never appears.
                    var buttons = _lDown ? MK_LBUTTON : 0;
                    PostMessageW(_inputChild, WM_MOUSEMOVE, (IntPtr)buttons, lParam);
                    Button(VK_LBUTTON, ref _lDown, WM_LBUTTONDOWN, WM_LBUTTONUP, MK_LBUTTON, lParam);
                }
                catch { /* the view may be tearing down; the next tick re-finds the child */ _inputChild = IntPtr.Zero; }
            }
        })
        { IsBackground = true, Name = "HaloBar wallpaper input", Priority = ThreadPriority.BelowNormal };
        _input.Start();
    }

    /// <summary>True when the cursor is over one of HaloBar's own top-level windows (class "HaloBar.*").</summary>
    private static bool CursorOverOwnWindow(POINT p)
    {
        var h = WindowFromPoint(p);
        if (h == IntPtr.Zero) return false;
        h = GetAncestor(h, 2 /* GA_ROOT */);
        var buf = new char[48];
        var n = GetClassNameW(h, buf, buf.Length);
        return new string(buf, 0, Math.Max(0, n)).StartsWith("HaloBar.", StringComparison.Ordinal);
    }

    /// <summary>
    /// Pause/resume the web wallpaper. On pause we capture the current frame, paint it on the host window,
    /// then hide and SUSPEND the WebView2 — that stops it compositing and running requestAnimationFrame /
    /// WebGL, so the GPU is released (the whole point: a paused wallpaper must not keep the GPU busy while a
    /// game runs). The painted frame keeps it looking frozen in place rather than going black. Resume
    /// un-suspends and shows the live view again. Interaction is already off whenever _paused.
    /// </summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
        _post(() => ApplyPause(paused));
    }

    /// <summary>Applies the pause/resume on the window thread. No-ops until the controller exists; the first
    /// NavigationCompleted re-applies a pause requested before then, so a wallpaper started paused still freezes.</summary>
    private void ApplyPause(bool paused)
    {
        if (_disposed || _view is not { } view || view.CoreWebView2 is not { } web) return;
        try
        {
            if (paused)
            {
                var frame = CaptureFrame();
                if (frame != null) { _frozen?.Dispose(); _frozen = frame; }
                view.IsVisible = false;   // stop compositing (GPU) and mark the page hidden
                // Ask WebView2 to trim its footprint while backgrounded — releases caches and some memory.
                try { web.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low; } catch { }
                PaintFrozen();            // show the last frame so it looks frozen, not black
                // Suspend frees the renderer's CPU/GPU entirely. Best-effort: it is declined while a
                // download/connection is active, but IsVisible=false already stopped the heavy work.
                web.TrySuspendAsync().ContinueWith(t =>
                {
                    if (t.IsFaulted) _post(() => Log.Write($"Web wallpaper suspend: {t.Exception?.GetBaseException().Message}"));
                });
                Log.Write("Web wallpaper: paused (hidden + suspended, GPU released)");
            }
            else
            {
                try { web.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal; } catch { }
                web.Resume();
                view.IsVisible = true;    // live view composites back over the frozen frame
                _frozen?.Dispose(); _frozen = null;
                Log.Write("Web wallpaper: resumed");
            }
        }
        catch (Exception ex) { Log.Write($"Web wallpaper pause: {ex.Message}"); }
    }

    /// <summary>Grab the wallpaper's current pixels (its DirectComposition content) into a bitmap, for a freeze frame.</summary>
    private System.Drawing.Bitmap? CaptureFrame()
    {
        try
        {
            int w = _bounds.Width, h = _bounds.Height;
            if (w < 2 || h < 2) return null;
            var bmp = new System.Drawing.Bitmap(w, h);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            var hdc = g.GetHdc();
            PrintWindow(Handle, hdc, PW_RENDERFULLCONTENT);
            g.ReleaseHdc(hdc);
            return bmp;
        }
        catch { return null; }
    }

    /// <summary>Blit the frozen frame onto the host window (shown once the live view is hidden on pause).</summary>
    private void PaintFrozen()
    {
        var bmp = _frozen;
        if (bmp == null) return;
        var hdc = GetDC(Handle);
        if (hdc == IntPtr.Zero) return;
        try { using var g = System.Drawing.Graphics.FromHdc(hdc); g.DrawImageUnscaled(bmp, 0, 0); }
        catch { }
        finally { ReleaseDC(Handle, hdc); }
    }

    private void Button(int vk, ref bool was, uint down, uint up, int mask, IntPtr lParam)
    {
        var now = (GetAsyncKeyState(vk) & 0x8000) != 0;
        if (now == was) return;
        PostMessageW(_inputChild, now ? down : up, (IntPtr)(now ? mask : 0), lParam);
        was = now;
    }

    private void ReleaseButtons()
    {
        if (_lDown) { PostMessageW(_inputChild, WM_LBUTTONUP, IntPtr.Zero, IntPtr.Zero); _lDown = false; }
    }

    /// <summary>True when the desktop (not some app) is in front, so forwarding never interrupts a focused window.</summary>
    private static bool DesktopInFront()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return true;
        var buf = new char[32];
        var n = GetClassNameW(fg, buf, buf.Length);
        var cls = new string(buf, 0, Math.Max(0, n));
        return cls is "Progman" or "WorkerW";
    }

    /// <summary>The WebView2's Chromium input window (Lively's input target), found among this window's children.</summary>
    private IntPtr FindInputChild()
    {
        IntPtr widget1 = IntPtr.Zero, widget0 = IntPtr.Zero, d3d = IntPtr.Zero;
        EnumChildWindows(Handle, (hwnd, _) =>
        {
            var buf = new char[48];
            var n = GetClassNameW(hwnd, buf, buf.Length);
            var cls = new string(buf, 0, Math.Max(0, n));
            if (cls == "Chrome_WidgetWin_1") widget1 = hwnd;
            else if (cls == "Chrome_WidgetWin_0") widget0 = hwnd;
            else if (cls == "Intermediate D3D Window") d3d = hwnd;
            return true;
        }, IntPtr.Zero);
        return widget1 != IntPtr.Zero ? widget1 : widget0 != IntPtr.Zero ? widget0 : d3d;
    }

    /// <summary>A stable per-folder host name (hash of the folder, like Lively's), so each wallpaper gets its own https origin.</summary>
    private static string StableHost(string folder)
    {
        var hash = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(folder));
        return Convert.ToHexString(hash).ToLowerInvariant() + ".localhost";
    }

    // ───────────────────────────── offline asset cache ─────────────────────────────

    /// <summary>A cache file path for a URL (sha1 of the exact request URL), or null for URLs we never cache.</summary>
    private string? AssetKeyPath(string url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        // Never touch the wallpaper's own folder (served from the virtual host) — only true remote assets.
        if (url.Contains(".localhost/", StringComparison.OrdinalIgnoreCase)) return null;
        var key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        return System.IO.Path.Combine(_assetCache, key);
    }

    /// <summary>Serve a remote request from the local cache when we have it, so a dead CDN still renders.</summary>
    private void OnAssetRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            var path = AssetKeyPath(e.Request.Uri);
            if (path == null || !System.IO.File.Exists(path) || _env == null) return;
            var body = System.IO.File.ReadAllBytes(path);
            var typeFile = path + ".type";
            var ct = System.IO.File.Exists(typeFile) ? System.IO.File.ReadAllText(typeFile).Trim() : "application/octet-stream";
            var headers = $"Content-Type: {ct}\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: max-age=31536000";
            e.Response = _env.CreateWebResourceResponse(new System.IO.MemoryStream(body), 200, "OK", headers);
        }
        catch (Exception ex) { Log.Write($"Web wallpaper asset serve: {ex.Message}"); }
    }

    /// <summary>Cache any remote asset the page actually fetches, so it keeps working if the CDN later dies.</summary>
    private async void OnAssetResponse(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        try
        {
            if (e.Response.StatusCode != 200) return;
            var path = AssetKeyPath(e.Request.Uri);
            if (path == null || System.IO.File.Exists(path)) return;
            string? ct = null;
            try { ct = e.Response.Headers.GetHeader("Content-Type"); } catch { }
            var stream = await e.Response.GetContentAsync();
            if (stream == null) return;
            using var ms = new System.IO.MemoryStream();
            await stream.CopyToAsync(ms);
            if (ms.Length == 0 || ms.Length > MaxCachedAsset) return;
            var tmp = path + ".tmp";
            await System.IO.File.WriteAllBytesAsync(tmp, ms.ToArray());
            if (!string.IsNullOrEmpty(ct)) System.IO.File.WriteAllText(path + ".type", ct);
            System.IO.File.Move(tmp, path, true);
        }
        catch { /* content not retainable (streamed/blocked); skip caching this one */ }
    }

    // ───────────────────────────── preview thumbnail ─────────────────────────────

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    private const uint PW_RENDERFULLCONTENT = 2; // captures the WebView2 DirectComposition content

    /// <summary>The cached preview-thumbnail path for a web wallpaper (keyed by the folder the user picked).</summary>
    public static string ThumbFor(string wallpaperPath)
    {
        var norm = (wallpaperPath ?? "").TrimEnd('\\', '/');
        var key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(norm))).ToLowerInvariant();
        return System.IO.Path.Combine(AppPaths.Folder, "WebThumbs", key + ".jpg");
    }

    /// <summary>
    /// A moment after the page paints, grab a picture of the live wallpaper and cache it (640×360 JPEG), so the
    /// Live Wallpaper gallery can show the real thing instead of a generic symbol — the way Lively captures a
    /// preview when a wallpaper is added. Runs once per instance, off the window thread.
    /// </summary>
    private void ScheduleThumbCapture()
    {
        if (string.IsNullOrEmpty(_thumbKey) || _thumbDone) return;
        _thumbDone = true;
        new Thread(() =>
        {
            try
            {
                Thread.Sleep(3600); // let scripts/WebGL render a frame or two first
                if (_disposed) return;
                int w = _bounds.Width, h = _bounds.Height;
                if (w < 2 || h < 2) return;
                var path = ThumbFor(_thumbKey!);
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                using var full = new System.Drawing.Bitmap(w, h);
                using (var g = System.Drawing.Graphics.FromImage(full))
                {
                    var hdc = g.GetHdc();
                    PrintWindow(Handle, hdc, PW_RENDERFULLCONTENT);
                    g.ReleaseHdc(hdc);
                }
                using var small = new System.Drawing.Bitmap(640, 360);
                using (var g2 = System.Drawing.Graphics.FromImage(small))
                {
                    g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g2.DrawImage(full, 0, 0, 640, 360);
                }
                var tmp = path + ".tmp";
                small.Save(tmp, System.Drawing.Imaging.ImageFormat.Jpeg);
                System.IO.File.Move(tmp, path, true);
                Log.Write($"Web wallpaper: preview thumbnail saved for {_thumbKey}");
            }
            catch (Exception ex) { Log.Write($"Web wallpaper thumb capture: {ex.Message}"); }
        })
        { IsBackground = true, Name = "HaloBar wallpaper thumb", Priority = ThreadPriority.BelowNormal }.Start();
    }

    public void KeepBehindIcons() => DesktopLayer.KeepBehindIcons(Handle);

    private const uint WM_TIMER = 0x0113;
    private static readonly UIntPtr ZOrderTimerId = (UIntPtr)1;

    protected override IntPtr? OnMessage(uint msg, IntPtr wParam, IntPtr lParam)
    {
        // Re-assert z-order under the icons (see the SetTimer note in the constructor). A pure reorder, so
        // it never moves/resizes/activates the window and doesn't flicker; keeps the desktop right-click alive.
        if (msg == WM_TIMER && wParam == (IntPtr)1 && !_disposed)
        {
            DesktopLayer.KeepBehindIcons(Handle);
            if (_paused) PaintFrozen(); // keep the freeze frame up if Explorer repainted the desktop
            return IntPtr.Zero;
        }
        return null;
    }

    public override void Dispose()
    {
        _disposed = true;
        _inputStop = true;
        try { KillTimer(Handle, ZOrderTimerId); } catch { }
        _input?.Join(200);
        try { _view?.Close(); } catch { }
        _view = null;
        _frozen?.Dispose(); _frozen = null;
        base.Dispose();
    }
}

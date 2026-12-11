using HaloBar.Platform;
using HaloBar.Rendering;
using HaloBar.Services;
using HaloBar.UI.Tiles;
using SkiaSharp;

namespace HaloBar.UI;

/// <summary>
/// One Home tile pinned to the desktop: its own window, drawn with the same tile code as on the
/// island, on a card in the island's colours. Drag it anywhere; right-click to make it wide or
/// narrow or take it off. Window thread only.
/// </summary>
internal sealed class DesktopWidget : IDisposable
{
    public const float NarrowWidth = 140, WideWidth = 290, TileHeight = 140; // DIPs

    private readonly Hub _hub;
    private GraphicsDevice _gfx;
    private readonly Tile _tile;
    private readonly Ui _ui;
    private TextField? _focused;
    private CompositionSurface _surface;
    /// <summary>Windows' own blur of what's behind the card (Windows does the work, so many widgets cost nothing).</summary>
    private AcrylicBackdrop? _backdrop;
    private (int X, int Y)? _lastCursor;
    private bool _failed;
    private long _lockHintUntil;

    /// <summary>A small padlock in the top-right corner: shown briefly when a locked widget is dragged.</summary>
    private static void DrawLockHint(SKCanvas canvas, SKRect card)
    {
        var size = 26f;
        var c = new SKPoint(card.Right - size / 2 - 6, card.Top + size / 2 + 6);
        using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 170) };
        canvas.DrawCircle(c, size / 2, paint);
        paint.Color = SKColors.White;
        canvas.DrawRoundRect(new SKRect(c.X - 6, c.Y - 1, c.X + 6, c.Y + 7), 2, 2, paint);
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = 2;
        canvas.DrawArc(new SKRect(c.X - 4, c.Y - 7, c.X + 4, c.Y + 1), 180, 180, false, paint);
        canvas.DrawLine(c.X - 4, c.Y - 3, c.X - 4, c.Y - 1, paint);
        canvas.DrawLine(c.X + 4, c.Y - 3, c.X + 4, c.Y - 1, paint);
    }

    /// <summary>Width choices for a skin that can be made wider (a visualizer): fit the screen, wider, narrower, its own.</summary>
    private List<TrayMenuItem> WidthItems()
    {
        if (_tile is not UI.Skins.SkinTile skin || !skin.Stretchy) return [];
        var screen = ScreenOf();
        var scale = Window.Scale * Zoom;
        var screenDip = screen != null ? screen.Bounds.Width / scale : 1600;
        var now = Place.SkinWidth > 0 ? Place.SkinWidth : skin.CurrentWidth;
        void Set(double dip, int? left = null)
        {
            Place.SkinWidth = Math.Clamp(dip, 120, screenDip);
            skin.WidthDip = Place.SkinWidth;
            if (left is { } x) Place.X = x;
            _hub.Settings.Save();
            _smallerSince = 1; // a width chosen on purpose: shrink at once, no waiting
            Dirty = true;
        }
        return
        [
            new("Fit screen width", () =>
            {
                // Edge to edge, with a little room at each side.
                var margin = 24;
                Set((screen!.Bounds.Width - margin * 2 * scale) / scale, screen.Bounds.Left + (int)(margin * scale));
            }, Enabled: screen != null),
            new("Wider", () => Set(now * 1.25)),
            new("Narrower", () => Set(now / 1.25)),
            new("Default width", () =>
            {
                Place.SkinWidth = 0;
                skin.WidthDip = null;
                _hub.Settings.Save();
                _smallerSince = 1;
                Dirty = true;
            }, Enabled: Place.SkinWidth > 0),
            TrayMenuItem.Separator,
        ];
    }

    /// <summary>The screen the widget is on.</summary>
    private MonitorInfo? ScreenOf() => HaloBar.Platform.Monitors.All().FirstOrDefault(m =>
        Place.X >= m.Bounds.Left && Place.X < m.Bounds.Right && Place.Y >= m.Bounds.Top && Place.Y < m.Bounds.Bottom);

    /// <summary>Locks (or unlocks) every widget on the desktop in place.</summary>
    public static void LockAll(AppSettings settings, bool locked)
    {
        foreach (var place in settings.DesktopWidgets) place.Locked = locked;
        settings.Save();
    }

    public DesktopWidgetPlace Place { get; }
    public WidgetWindow Window { get; } = new();
    public double LastFrame { get; set; } = double.NegativeInfinity;

    public DesktopWidget(Hub hub, GraphicsDevice gfx, Tile tile, DesktopWidgetPlace place)
    {
        _hub = hub;
        _gfx = gfx;
        _tile = tile;
        Place = place;
        _ui = new Ui(hub.Theme, Focus, () => _focused);
        Window.Place(place.X, place.Y, WinW, WinH);
        (_placedW, _placedH) = (WinW, WinH);
        _clickThrough = place.ClickThrough;
        Window.SetClickThrough(_clickThrough);
        _surface = new CompositionSurface(gfx, Window.Handle, WinW, WinH);
        // Built-in tiles and skins that opt into Blur get Windows' acrylic; a plain skin stays fully transparent.
        _backdrop = _tile.Backdrop ? AcrylicBackdrop.Create(Window.Handle) : null;

        Window.Clicked += (x, y) =>
        {
            var typing = _focused;
            // Drawn at DPI × the widget's own zoom, so undo both to land on the right spot.
            var hit = _ui.Click(new SKPoint(x / (Window.Scale * Zoom), y / (Window.Scale * Zoom)));
            // A click that didn't land on this text box ends typing into it.
            if (typing != null && _focused == typing && !hit) EndTyping();
            Dirty = true;
        };
        Window.IsLocked = () => Place.Locked;
        Window.DragBlocked += () =>
        {
            _lockHintUntil = Environment.TickCount64 + 1400;
            Dirty = true;
        };
        Window.Moved += (x, y) =>
        {
            (Place.X, Place.Y) = (x, y);
            _hub.Settings.Save();
        };
        if (_tile is UI.Skins.SkinTile sized && Place.SkinWidth > 0) sized.WidthDip = Place.SkinWidth;
        Window.RightClicked += () => TrayIcon.Popup(Window.Handle,
        [
            .. WidthItems(),
            // Built-in tiles come in two widths; skins have their own size (visualizers: the width items above).
            .. (_tile.Fixed == null
                ? new List<TrayMenuItem>
                {
                    new(Place.Wide ? "Make narrow" : "Make wide", () =>
                    {
                        Place.Wide = !Place.Wide;
                        Resize();
                        _hub.Settings.Save();
                    }),
                }
                : []),
            new("Bigger", () => Rescale(0.15f)),
            new("Smaller", () => Rescale(-0.15f)),
            TrayMenuItem.Separator,
            new("More see-through", () => Fade(-0.15f)),
            new("Less see-through", () => Fade(0.15f)),
            TrayMenuItem.Separator,
            new("Lock position", () =>
            {
                Place.Locked = !Place.Locked;
                _hub.Settings.Save();
            }, Checked: Place.Locked),
            new("Lock all widgets", () => LockAll(_hub.Settings, !_hub.Settings.DesktopWidgets.All(p => p.Locked)),
                Checked: _hub.Settings.DesktopWidgets.All(p => p.Locked)),
            // Let the desktop (icons, right-click menu) be used right under the widget. Once on, the widget
            // stops taking the mouse — turn it back off from the Widgets window's "On desktop" page.
            new("Click through", () =>
            {
                Place.ClickThrough = !Place.ClickThrough;
                _clickThrough = Place.ClickThrough;
                Window.SetClickThrough(Place.ClickThrough);
                _hub.Settings.Save();
            }, Checked: Place.ClickThrough),
            TrayMenuItem.Separator,
            new("Widgets…", () => _hub.OpenSettings("widgets:On desktop")),
            new("Remove from desktop", () =>
            {
                _hub.Settings.DesktopWidgets.Remove(Place);
                _hub.Settings.Save();
            }),
        ]);
        Window.CharTyped += c =>
        {
            if (_focused == null || char.IsControl(c) || _focused.CaptureKey != null) return;
            _focused.Insert(c.ToString());
            Dirty = true;
        };
        Window.KeyPressed += Key;
        Window.FocusLost += EndTyping;
        Window.DpiChanged += Resize;
    }

    public string TileId => _tile.Id;
    /// <summary>The last frame drawn.</summary>
    /// <summary>The last frame drawn after <see cref="CaptureNextFrame"/> (for snapshots).</summary>
    public SKBitmap? Picture => _surface.Captured;
    public void CaptureNextFrame() => _surface.CaptureNext = true;
    private float Width => _tile.Fixed?.Width ?? (Place.Wide ? WideWidth : NarrowWidth);
    private float Height => _tile.Fixed?.Height ?? TileHeight;
    private int Pixels(float dip) => (int)Math.Ceiling(dip * Window.Scale);
    /// <summary>The widget's size multiplier (clamped), for free-ish resize.</summary>
    private float Zoom => Math.Clamp(Place.Scale, 0.7f, 1.8f);
    /// <summary>Window pixel size, including DPI and the per-widget zoom.</summary>
    private int WinW => WindowPixels(Width * Zoom);
    private int WinH => WindowPixels(Height * Zoom);

    /// <summary>DIPs to window pixels, kept to a size a window and its swap chain can have.</summary>
    private int WindowPixels(double dip) => double.IsFinite(dip) ? (int)Math.Clamp(Math.Ceiling(dip * Window.Scale), 16, 8192) : 16;

    /// <summary>Something changed that the widget should show now rather than at its next tick.</summary>
    public bool Dirty { get; set; } = true;

    /// <summary>Whether a frame is due: the tile's own pace, typing, or the pointer moving over it.</summary>
    public bool Due(double now)
    {
        var cursor = Window.Cursor;
        if (cursor != _lastCursor)
        {
            _lastCursor = cursor;
            Dirty = true;
        }
        // The lock badge's time is up: draw once more without it.
        if (_lockHintUntil != 0 && Environment.TickCount64 >= _lockHintUntil)
        {
            _lockHintUntil = 0;
            Dirty = true;
        }
        if (_tile.Fresh)
        {
            _tile.Fresh = false;
            Dirty = true;
        }
        var interval = _focused != null ? Math.Min(_tile.FrameInterval, 0.25) : _tile.FrameInterval;
        // A few milliseconds early is on time: the loop's wake-ups aren't exact, and waiting for the
        // next one would halve a 30 fps skin's frame rate.
        return Dirty || now - LastFrame >= interval - 0.004;
    }

    /// <summary>A widget that animates continuously (a visualizer): drawn even while the island animates.</summary>
    public bool Realtime => _tile.FrameInterval <= 0.05;

    /// <summary>Seconds until this widget's next frame is due (for the main loop's wait).</summary>
    public double TimeToNext(double now)
    {
        var interval = _focused != null ? Math.Min(_tile.FrameInterval, 0.25) : _tile.FrameInterval;
        return interval - (now - LastFrame);
    }

    /// <summary>
    /// Hidden behind windows, so not drawn: look again in a tenth of a second (or at its own pace,
    /// if that's sooner). Left due, it kept the main loop waking every millisecond to look.
    /// </summary>
    public void Behind(double now)
    {
        var interval = _focused != null ? Math.Min(_tile.FrameInterval, 0.25) : _tile.FrameInterval;
        LastFrame = now - interval + Math.Min(interval, 0.1);
    }

    private int _placedW, _placedH;
    private long _smallerSince;
    private bool _clickThrough;

    /// <summary>Applies the widget's click-through setting to its window when it changed (toggled from the
    /// right-click menu or the Widgets window). Cheap no-op when already in sync; called each SyncWidgets tick.</summary>
    public void SyncClickThrough()
    {
        if (_clickThrough == Place.ClickThrough) return;
        _clickThrough = Place.ClickThrough;
        Window.SetClickThrough(_clickThrough);
    }

    public void Resize() => Resize(WinW, WinH);

    /// <summary>Resizes the window to <paramref name="w"/>×<paramref name="h"/> pixels (a growing skin gets some headroom).</summary>
    private void Resize(int w, int h)
    {
        w = Math.Clamp(w, 16, 8192);
        h = Math.Clamp(h, 16, 8192);
        (_placedW, _placedH) = (w, h);
        KeepOnScreen(w, h);
        try
        {
            _surface.Resize(w, h);
            Window.Place(Place.X, Place.Y, w, h);
        }
        catch (Exception ex)
        {
            // The window keeps its old size; HaloBar goes on.
            Log.Write($"Desktop widget {_tile.Id} couldn't resize to {w}x{h}: {ex.Message}");
            Window.Place(Place.X, Place.Y, _surface.Width, _surface.Height);
        }
        Dirty = true;
    }

    /// <summary>
    /// A widget that grew past its screen's edge (a skin placed while small, then sized by its
    /// content) slides back so all of it shows; the new spot is saved.
    /// </summary>
    private void KeepOnScreen(int width, int height)
    {
        var monitors = HaloBar.Platform.Monitors.All();
        var screen = monitors.FirstOrDefault(m => Place.X >= m.Bounds.Left && Place.X < m.Bounds.Right && Place.Y >= m.Bounds.Top && Place.Y < m.Bounds.Bottom);
        if (screen == null) return;
        var b = screen.Bounds;
        var x = Math.Max(b.Left, Math.Min(Place.X, b.Right - width));
        var y = Math.Max(b.Top, Math.Min(Place.Y, b.Bottom - height));
        if (x == Place.X && y == Place.Y) return;
        (Place.X, Place.Y) = (x, y);
        _hub.Settings.Save();
    }

    /// <summary>Steps the size multiplier (Bigger/Smaller) and resizes the window.</summary>
    private void Rescale(float by)
    {
        Place.Scale = Math.Clamp(MathF.Round((Zoom + by) * 100) / 100, 0.7f, 1.8f);
        Resize();
        _hub.Settings.Save();
    }

    /// <summary>Steps the per-widget opacity (more/less see-through).</summary>
    private void Fade(float by)
    {
        Place.Opacity = Math.Clamp(MathF.Round((Math.Clamp(Place.Opacity, 0.3f, 1f) + by) * 100) / 100, 0.3f, 1f);
        Dirty = true;
        _hub.Settings.Save();
    }

    public void ReplaceSurface(GraphicsDevice gfx)
    {
        _gfx = gfx;
        _surface.Dispose();
        _surface = new CompositionSurface(_gfx, Window.Handle, WinW, WinH);
        Dirty = true;
    }

    /// <summary>Draws and presents one frame. Returns false when the GPU device was lost.</summary>
    public bool Render(double now)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        // Skins can change size (one that grows with its text): follow it, growing at once but only
        // shrinking for a clear change, so a skin whose size wobbles every frame (a visualizer's
        // wave) doesn't rebuild its window every frame. A failed resize never takes HaloBar down.
        if (WinW > _placedW || WinH > _placedH || WinW < _placedW - 48 || WinH < _placedH - 48)
        {
            // Growing: a little more than asked, so a skin that keeps growing (a wave's dips and
            // peaks) fits from the next frame instead of being cut off a frame behind.
            // Shrinking waits until the skin has stayed smaller for a few seconds: a wave that is calm
            // for a moment must not lose the room its next dip needs.
            var growing = WinW > _placedW || WinH > _placedH;
            var shrinkNow = !growing && (_smallerSince != 0 && Environment.TickCount64 - _smallerSince > 4000);
            if (!growing && _smallerSince == 0) _smallerSince = Environment.TickCount64;
            int Pick(int want, int placed) => want > placed ? want + want / 6 + 8 : want < placed - 48 && shrinkNow ? want : placed;
            if (growing || shrinkNow)
            {
                _smallerSince = 0;
                try { Resize(Pick(WinW, _placedW), Pick(WinH, _placedH)); }
            catch (Exception ex)
            {
                if (!_failed) Log.Write($"Desktop widget {_tile.Id} couldn't resize to {WinW}x{WinH}: {ex.Message}");
                _failed = true;
                (_placedW, _placedH) = (WinW, WinH);
            }
            }
        }
        else _smallerSince = 0;
        // Nothing the skin shows has changed since the last frame (a visualizer during silence, a
        // step that brought the same numbers): keep that frame on screen rather than draw it again.
        if (!Dirty && _lockHintUntil == 0 && !_failed && WinW <= _placedW && WinH <= _placedH && _tile.Unchanged())
        {
            LastFrame = now;
            return true;
        }
        var canvas = _surface.BeginFrame();
        canvas.RestoreToCount(1);
        canvas.ResetMatrix();
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(Window.Scale * Zoom);
        var theme = _hub.Theme;
        var card = new SKRect(0, 0, Width, Height);
        var cursor = _lastCursor is { } c ? new SKPoint(c.X / (Window.Scale * Zoom), c.Y / (Window.Scale * Zoom)) : (SKPoint?)null;
        _ui.Begin(canvas, cursor);
        try
        {
            // The island's own colour, a touch see-through, with a hairline edge so it reads on any wallpaper.
            // Glass: Windows' blur behind (the backdrop), a tint of the island's colour over it so
            // text reads, light catching the top edge, and a rim that fades down the sides.
            const float radius = 20;
            _backdrop?.Update(true, 0, 0, WinW, WinH, (_tile.Card ? radius : 0) * Window.Scale * Zoom);
            // Per-widget transparency: everything the widget draws composites at this opacity.
            if (Place.Opacity < 0.999f)
                canvas.SaveLayer(new SKPaint { Color = SKColors.White.WithAlpha((byte)(Math.Clamp(Place.Opacity, 0.3f, 1f) * 255)) });
            // Built-in tiles sit on the island's glass card; a skin paints its own look, so skip it.
            if (_tile.Card)
            {
                var light = theme.DarkText && !theme.Surface.IsLight;
                var tint = light ? new SKColor(0xF4, 0xF4, 0xF7) : theme.Background;
                using (var fill = new SKPaint { IsAntialias = true })
                {
                    fill.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, card.Height),
                        [tint.WithAlpha((byte)(_backdrop != null ? 150 : 236)), tint.WithAlpha((byte)(_backdrop != null ? 190 : 236))], SKShaderTileMode.Clamp);
                    canvas.DrawRoundRect(card, radius, radius, fill);
                    // A soft sheen across the top third.
                    fill.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, card.Height * 0.4f),
                        [SKColors.White.WithAlpha(light ? (byte)50 : (byte)22), SKColors.White.WithAlpha(0)], SKShaderTileMode.Clamp);
                    canvas.DrawRoundRect(card, radius, radius, fill);
                }
                using (var rim = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f })
                {
                    rim.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, card.Height),
                        [SKColors.White.WithAlpha(110), SKColors.White.WithAlpha(18), SKColors.White.WithAlpha(40)], [0, 0.55f, 1], SKShaderTileMode.Clamp);
                    canvas.DrawRoundRect(Ui.Inflate(card, -0.6f), radius, radius, rim);
                }
            }
            canvas.Save();
            // A card is clipped to its rounded shape; a skin may use the whole window (it can be
            // a little bigger than the skin's last size).
            var clip = _tile.Card ? card : new SKRect(0, 0, _surface.Width / (Window.Scale * Zoom), _surface.Height / (Window.Scale * Zoom));
            canvas.ClipRoundRect(new SKRoundRect(clip, _tile.Card ? radius : 0), SKClipOperation.Intersect, true);
            _tile.Draw(_ui, card);
            canvas.Restore();
            if (Environment.TickCount64 < _lockHintUntil) DrawLockHint(canvas, card);
            _failed = false;
        }
        catch (Exception ex)
        {
            if (!_failed) Log.Write($"Desktop widget {_tile.Id} failed to draw: {ex}");
            _failed = true;
        }
        canvas.RestoreToCount(1);
        canvas.Flush();
        LastFrame = now;
        Dirty = false;
        var drawn = timer.Elapsed.TotalMilliseconds;
        var ok = _surface.Present();
        Timings.Note(_tile.Id, drawn, timer.Elapsed.TotalMilliseconds - drawn);
        return ok;
    }

    /// <summary>Where widget frames spend their time, for the performance line in the log.</summary>
    public static class Timings
    {
        private static readonly Dictionary<string, (double Draw, double Present, int Count)> Totals = [];
        public static void Note(string id, double draw, double present)
        {
            var t = Totals.GetValueOrDefault(id);
            Totals[id] = (t.Draw + draw, t.Present + present, t.Count + 1);
        }
        /// <summary>"drawing 3.1, to the GPU 0.4; slowest: stats 9.0, month 6.2" and starts over.</summary>
        public static string Take()
        {
            if (Totals.Count == 0) return "";
            var n = Totals.Values.Sum(t => t.Count);
            var text = $"widgets: drawing {Totals.Values.Sum(t => t.Draw) / n:0.0}, to the GPU {Totals.Values.Sum(t => t.Present) / n:0.0}; slowest: " +
                       string.Join(", ", Totals.OrderByDescending(t => t.Value.Draw / t.Value.Count).Take(4).Select(t => $"{t.Key} {t.Value.Draw / t.Value.Count:0.0}"));
            Totals.Clear();
            return text;
        }
    }

    // ───────────────────────────── typing ─────────────────────────────

    private void Focus(TextField field)
    {
        _focused = field;
        field.Caret = field.Text.Length;
        Window.BeginTyping();
        Dirty = true;
    }

    private void EndTyping()
    {
        if (_focused == null) return;
        var field = _focused;
        _focused = null;
        Window.EndTyping();
        field.Ended?.Invoke();
        Dirty = true;
    }

    private void Key(int vk)
    {
        if (_focused == null) return;
        if (_focused.CaptureKey is { } capture)
        {
            if (capture(vk)) EndTyping();
        }
        else if (vk == 0x0D) // Enter
        {
            var field = _focused;
            EndTyping();
            field.Submit(field.Text);
        }
        else if (vk == 0x1B) EndTyping(); // Esc
        else _focused.Key(vk);
        Dirty = true;
    }


    public void Dispose()
    {
        _backdrop?.Dispose();
        _surface.Dispose();
        Window.Dispose();
    }
}

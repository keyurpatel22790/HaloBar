using HaloBar.Platform;
using SkiaSharp;

namespace HaloBar.UI;

/// <summary>
/// The Live Wallpaper window: the Settings window's glass frame with a wallpaper gallery as its pages,
/// the counterpart to the Widgets window. "Library" shows the built-in Aurora and every wallpaper the
/// user has picked, each a card with a preview and a Set button, plus an on/off switch; "Add your own"
/// has a card for each kind (video, image, GIF, web page, slideshow) that opens the file/folder picker.
/// </summary>
internal sealed partial class SettingsWindow
{
    private readonly bool _wallpaperMode;

    private sealed record WallPage(string Name, string? Heading, string Kind);

    /// <summary>One wallpaper in the gallery (or a "pick" card that opens the picker).</summary>
    private sealed record WallCard(string Source, string Path, string Title, string Info, Action<SKRect> Preview, bool Pick = false);

    private readonly Dictionary<string, SKImage?> _wallThumbs = new();

    /// <summary>The "paste a direct video link" box on the Add page; created on first draw, Enter or "Use" sets it.</summary>
    private TextField? _wallpaperUrl;

    private List<WallPage> WallpaperPages() => [new("Library", "LIVE WALLPAPER", "library"), new("Add your own", "MORE", "add")];
    private string? WallpaperHeading(int i) => WallpaperPages().ElementAtOrDefault(i)?.Heading;

    // ───────────────────────────── page ─────────────────────────────

    private void DrawWallpaper(SKRect r)
    {
        var pages = WallpaperPages();
        var page = pages[Math.Clamp(_page, 0, pages.Count - 1)];
        _ui.Text(page.Name, r.Left + 32, 48, r.Width - 64, 22, Theme.Weight.Bold);

        var view = new SKRect(r.Left, 70, r.Right, r.Bottom);
        _viewHeight = view.Height;
        _ui.Canvas.Save();
        _ui.Canvas.ClipRect(view);
        _ui.HitClip = view;
        var top = view.Top + 12 - (float)_scroll.Value;
        var y = top;
        var width = Math.Min(r.Width - 64, 980);
        var left = r.Left + 32;

        y = page.Kind == "library" ? DrawWallpaperLibrary(left, y, width, view) : DrawWallpaperAdd(left, y, width, view);

        _contentHeight = y - top + 24;
        _ui.HitClip = null;
        _ui.Canvas.Restore();
        var max = Math.Max(0, _contentHeight - _viewHeight);
        if (_scroll.Target > max) _scroll.Target = max;
    }

    private float DrawWallpaperLibrary(float left, float y, float width, SKRect view)
    {
        var theme = _hub.Theme;
        var s = _hub.Settings;
        var on = s.LiveWallpaper;

        var pane = new SKRect(left, y, left + width, y + 72);
        Pane(pane, 14, raised: false);
        _ui.Text("Live wallpaper", left + 18, y + 30, width - 120, 13.5f, Theme.Weight.SemiBold);
        _ui.Text(on ? "Showing " + WallpaperName(s.WallpaperSource, s.WallpaperPath) + " behind your icons."
                    : "Off. Pick one below to bring your desktop to life.",
            left + 18, y + 51, width - 120, 11.5f, Theme.Weight.Regular, theme.Dim);
        _ui.Switch(pane.Right - 52, pane.MidY, on, () =>
        {
            s.LiveWallpaper = !s.LiveWallpaper;
            s.Save();
            _applyLayout();
            Dirty = true;
        });
        y += 72 + 12;

        // Interactive wallpapers (trails, particles, hover) respond to the mouse when the desktop is in front.
        var opt = new SKRect(left, y, left + width, y + 56);
        Pane(opt, 14, raised: false);
        _ui.Text("Mouse interaction", left + 18, y + 24, width - 120, 13f, Theme.Weight.SemiBold);
        _ui.Text("Web wallpapers that follow the cursor react to it, only while the desktop is in front.",
            left + 18, y + 42, width - 120, 11f, Theme.Weight.Regular, theme.Dim);
        _ui.Switch(opt.Right - 52, opt.MidY, s.WallpaperInteractive, () =>
        {
            s.WallpaperInteractive = !s.WallpaperInteractive;
            s.Save();
            _applyLayout();
            Dirty = true;
        });
        y += 56 + 18;

        var cards = new List<WallCard>
        {
            new("aurora", "", "Aurora", "Built-in soft gradients that drift. No file needed.", PreviewAurora),
        };
        foreach (var entry in s.WallpaperRecents) // a reference snapshot: AddRecent swaps the list, never mutates it
        {
            var (src, path) = SplitRecent(entry);
            if (src == "aurora" || path.Length == 0) continue;
            cards.Add(new WallCard(src, path, WallpaperName(src, path), WallpaperKind(src), box => PreviewWallpaper(box, src, path)));
        }
        return DrawWallpaperCards(cards, left, y, width, view);
    }

    private float DrawWallpaperAdd(float left, float y, float width, SKRect view)
    {
        y = DrawHeader("Use your own video, image, GIF, web page or a folder of images.",
            "What you pick turns on right away and joins the Library so you can switch back any time.", left, y, width);

        // Direct video link: paste a .mp4/.webm/.mov URL and it streams straight in as the wallpaper.
        _wallpaperUrl ??= new TextField("Paste a direct video link (.mp4, .webm, .mov)", UseWallpaperUrl);
        _ui.Text("OR PASTE A VIDEO LINK", left, y + 10, width, 10.5f, Theme.Weight.SemiBold, _hub.Theme.Dim);
        y += 24;
        var useW = _ui.Measure("Use", 12) + 22;
        var fieldRect = new SKRect(left, y, left + width - useW - 12, y + 32);
        _ui.Field(_wallpaperUrl, fieldRect, 12.5f);
        _ui.Chip(fieldRect.Right + 12, fieldRect.MidY, "Use", () => UseWallpaperUrl(_wallpaperUrl.Text), accent: true);
        y = fieldRect.Bottom + 20;

        // Lively-style: just pick a file or a folder — HaloBar works out the kind for you.
        var cards = new List<WallCard>
        {
            Pick("file", "Choose a file", "A video, GIF or image — HaloBar picks the right kind for you."),
            Pick("folder", "Choose a folder", "A web wallpaper folder (index.html), or a folder of images for a slideshow."),
        };
        return DrawWallpaperCards(cards, left, y, width, view);
    }

    private static WallCard Pick(string source, string title, string info) => new(source, "", title, info, box => { }, Pick: true);

    // ───────────────────────────── cards ─────────────────────────────

    private float DrawWallpaperCards(List<WallCard> cards, float left, float y, float width, SKRect view)
    {
        var cols = Math.Max(1, (int)((width + CardGap) / (CardWidth + CardGap)));
        var cw = (width - CardGap * (cols - 1)) / cols;
        for (var i = 0; i < cards.Count; i++)
        {
            var col = i % cols;
            var row = i / cols;
            var rect = new SKRect(left + col * (cw + CardGap), y + row * (CardHeight + CardGap),
                left + col * (cw + CardGap) + cw, y + row * (CardHeight + CardGap) + CardHeight);
            if (rect.Bottom < view.Top || rect.Top > view.Bottom) continue;
            DrawWallpaperCard(cards[i], rect);
        }
        var rows = (cards.Count + cols - 1) / cols;
        return y + rows * (CardHeight + CardGap);
    }

    private void DrawWallpaperCard(WallCard card, SKRect r)
    {
        var theme = _hub.Theme;
        var s = _hub.Settings;
        var showing = !card.Pick && s.LiveWallpaper
            && s.WallpaperSource.Equals(card.Source, StringComparison.OrdinalIgnoreCase)
            && (card.Source == "aurora" || s.WallpaperPath.Equals(card.Path, StringComparison.OrdinalIgnoreCase));

        // The wallpaper that's on snapshots itself a few seconds after it loads; keep repainting until that
        // preview lands so a just-added web/video wallpaper fills in on its own, without reopening the window.
        if (showing && card.Source is "web" or "video" && WallpaperThumb(card.Source, card.Path) is null)
            Dirty = true;

        Pane(r, 16, raised: false);
        if (_ui.Hovering(r)) _ui.Fill(Ui.Inflate(r, -1), 15, theme.Overlay(10));
        var preview = new SKRect(r.Left + 10, r.Top + 10, r.Right - 10, r.Top + 150);
        Wallpaper(preview, 10);
        _ui.Canvas.Save();
        _ui.Canvas.ClipRoundRect(new SKRoundRect(preview, 10), SKClipOperation.Intersect, true);
        if (card.Pick) PreviewPick(preview, card.Source);
        else card.Preview(preview);
        _ui.Canvas.Restore();
        _ui.Hit(preview, () => { });

        // The one that's on gets an accent frame and a check, so it stands out in the grid (Lively-style).
        if (showing)
        {
            using (var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, Color = theme.Accent })
                _ui.Canvas.DrawRoundRect(new SKRoundRect(Ui.Inflate(r, -1.5f), 15), ring);
            var cx = preview.Right - 18;
            var cy = preview.Top + 18;
            using (var disc = new SKPaint { IsAntialias = true, Color = theme.Accent })
                _ui.Canvas.DrawCircle(cx, cy, 11, disc);
            using var tick = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f, Color = SKColors.White, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
            using var path = new SKPath();
            path.MoveTo(cx - 4.5f, cy);
            path.LineTo(cx - 1.2f, cy + 3.4f);
            path.LineTo(cx + 5f, cy - 3.6f);
            _ui.Canvas.DrawPath(path, tick);
        }

        var w = r.Width - 28;
        _ui.Text((card.Pick ? "Add" : WallpaperKind(card.Source)).ToUpper(System.Globalization.CultureInfo.CurrentCulture),
            r.Left + 14, preview.Bottom + 20, w, 9.5f, Theme.Weight.SemiBold, theme.Accent);
        _ui.Text(card.Title, r.Left + 14, preview.Bottom + 40, w, 14, Theme.Weight.SemiBold);
        if (card.Info.Length > 0) _ui.Wrapped(card.Info, r.Left + 14, preview.Bottom + 50, w, 2, 11, theme.Dim);

        if (card.Pick)
        {
            const string choose = "Choose…";
            _ui.Chip(r.Right - 14 - (_ui.Measure(choose, 12) + 22), r.Bottom - 22, choose, () => PickWallpaper(card.Source), false, 12, accent: true);
            return;
        }
        var set = showing ? "Showing  ✓" : "Set wallpaper";
        _ui.Chip(r.Right - 14 - (_ui.Measure(set, 12) + 22), r.Bottom - 22, set, () => SetWallpaper(card.Source, card.Path), showing, 12, accent: !showing);
        if (card.Source != "aurora")
            _ui.Chip(r.Left + 14, r.Bottom - 22, "Remove", () => RemoveRecent(card.Source, card.Path), false, 12);
    }

    // ───────────────────────────── previews ─────────────────────────────

    /// <summary>Aurora: a soft gradient with a few blurred blobs, like the built-in wallpaper.</summary>
    private void PreviewAurora(SKRect box)
    {
        var c = _ui.Canvas;
        var a1 = _hub.Theme.Accent;
        var a2 = new SKColor(0xFF, 0x8A, 0xBE);
        (SKColor Colour, float Fx, float Fy, float Fr)[] blobs =
            [(a1, 0.3f, 0.35f, 0.5f), (a2, 0.72f, 0.3f, 0.42f), (new SKColor(0x7C, 0x8C, 0xFF), 0.55f, 0.75f, 0.46f)];
        foreach (var (colour, fx, fy, fr) in blobs)
            using (var paint = new SKPaint
                   {
                       IsAntialias = true, Color = colour.WithAlpha(150),
                       MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, box.Width * 0.12f),
                   })
                c.DrawCircle(box.Left + box.Width * fx, box.Top + box.Height * fy, box.Height * fr, paint);
    }

    /// <summary>
    /// A recent wallpaper's own preview: the picture for images/GIFs, the first slide for a slideshow, and —
    /// the point of this — the wallpaper's shipped thumbnail (thumbnail.jpg / preview.gif, as named in
    /// LivelyInfo.json) for web and video wallpapers, so each one is recognisable at a glance like in Lively.
    /// Falls back to a drawn symbol only when no picture exists.
    /// </summary>
    private void PreviewWallpaper(SKRect box, string source, string path)
    {
        if (WallpaperThumb(source, path) is { } img)
        {
            var k = Math.Max(box.Width / img.Width, box.Height / img.Height);
            var dw = img.Width * k;
            var dh = img.Height * k;
            _ui.Canvas.DrawImage(img, new SKRect(box.MidX - dw / 2, box.MidY - dh / 2, box.MidX + dw / 2, box.MidY + dh / 2),
                new SKSamplingOptions(SKFilterMode.Linear));
        }
        else Glyph(box, source);
    }

    /// <summary>The best still picture to show for a wallpaper, or null when there is none to show.</summary>
    private SKImage? WallpaperThumb(string source, string path) => source switch
    {
        "image" or "gif" => Thumb(path),
        "slideshow" => FirstImageIn(path) is { } first ? Thumb(first) : null,
        // A web wallpaper's folder usually carries a Lively thumbnail/preview, or HaloBar's own capture.
        "web" => ResolveFolderThumb(path) is { } t ? Thumb(t) : null,
        // A video has no bundled thumbnail, so only the still HaloBar grabs while it plays — never a stray
        // image that happens to sit next to the file.
        "video" => WebWallpaper.ThumbFor(path) is { } vt && File.Exists(vt) ? Thumb(vt) : null,
        _ => null,
    };

    private void PreviewPick(SKRect box, string source)
    {
        PreviewAurora(box);
        using (var dim = new SKPaint { Color = SKColors.Black.WithAlpha(90) })
            _ui.Canvas.DrawRect(box, dim);
        Glyph(box, source, plus: true);
    }

    /// <summary>A centred symbol standing in for a wallpaper kind with no picture to show.</summary>
    private void Glyph(SKRect box, string source, bool plus = false)
    {
        var c = _ui.Canvas;
        var cx = box.MidX;
        var cy = box.MidY;
        var s = box.Height * 0.2f;
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.4f, Color = SKColors.White.WithAlpha(230), StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        using var fill = new SKPaint { IsAntialias = true, Color = SKColors.White.WithAlpha(230) };
        switch (source)
        {
            case "file":
                // A document with a folded corner and a couple of text lines.
                using (var doc = new SKPath())
                {
                    doc.MoveTo(cx - s * 0.7f, cy - s);
                    doc.LineTo(cx + s * 0.3f, cy - s);
                    doc.LineTo(cx + s * 0.7f, cy - s * 0.6f);
                    doc.LineTo(cx + s * 0.7f, cy + s);
                    doc.LineTo(cx - s * 0.7f, cy + s);
                    doc.Close();
                    c.DrawPath(doc, stroke);
                }
                c.DrawLine(cx - s * 0.35f, cy - s * 0.1f, cx + s * 0.4f, cy - s * 0.1f, stroke);
                c.DrawLine(cx - s * 0.35f, cy + s * 0.35f, cx + s * 0.4f, cy + s * 0.35f, stroke);
                break;
            case "folder":
                using (var fdr = new SKPath())
                {
                    fdr.MoveTo(cx - s, cy - s * 0.5f);
                    fdr.LineTo(cx - s * 0.2f, cy - s * 0.5f);
                    fdr.LineTo(cx, cy - s * 0.85f);
                    fdr.LineTo(cx + s, cy - s * 0.85f);
                    fdr.LineTo(cx + s, cy + s * 0.7f);
                    fdr.LineTo(cx - s, cy + s * 0.7f);
                    fdr.Close();
                    c.DrawPath(fdr, stroke);
                }
                break;
            case "video":
                c.DrawRoundRect(new SKRect(cx - s, cy - s * 0.7f, cx + s, cy + s * 0.7f), 4, 4, stroke);
                using (var tri = new SKPath())
                {
                    tri.MoveTo(cx - s * 0.3f, cy - s * 0.4f);
                    tri.LineTo(cx - s * 0.3f, cy + s * 0.4f);
                    tri.LineTo(cx + s * 0.45f, cy);
                    tri.Close();
                    c.DrawPath(tri, fill);
                }
                break;
            case "web":
                c.DrawCircle(cx, cy, s, stroke);
                c.DrawOval(new SKRect(cx - s * 0.5f, cy - s, cx + s * 0.5f, cy + s), stroke);
                c.DrawLine(cx - s, cy, cx + s, cy, stroke);
                break;
            case "slideshow":
                c.DrawRoundRect(new SKRect(cx - s * 0.7f, cy - s * 0.9f, cx + s * 1.1f, cy + s * 0.5f), 4, 4, stroke);
                c.DrawRoundRect(new SKRect(cx - s * 1.1f, cy - s * 0.5f, cx + s * 0.7f, cy + s * 0.9f), 4, 4, fill);
                break;
            default: // image
                c.DrawRoundRect(new SKRect(cx - s, cy - s * 0.8f, cx + s, cy + s * 0.8f), 4, 4, stroke);
                c.DrawCircle(cx - s * 0.4f, cy - s * 0.3f, s * 0.2f, fill);
                using (var hill = new SKPath())
                {
                    hill.MoveTo(cx - s, cy + s * 0.8f);
                    hill.LineTo(cx - s * 0.2f, cy);
                    hill.LineTo(cx + s * 0.3f, cy + s * 0.4f);
                    hill.LineTo(cx + s * 0.6f, cy);
                    hill.LineTo(cx + s, cy + s * 0.8f);
                    c.DrawPath(hill, stroke);
                }
                break;
        }
        if (plus)
            using (var big = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 3, Color = _hub.Theme.Accent, StrokeCap = SKStrokeCap.Round })
            {
                var p = box.Height * 0.16f;
                var px = box.Right - p - 14;
                var py = box.Bottom - p - 14;
                c.DrawLine(px - p / 2, py, px + p / 2, py, big);
                c.DrawLine(px, py - p / 2, px, py + p / 2, big);
            }
    }

    private SKImage? Thumb(string path)
    {
        if (_wallThumbs.TryGetValue(path, out var cached)) return cached;
        SKImage? img = null;
        try { if (File.Exists(path)) img = SKImage.FromEncodedData(path); }
        catch (Exception ex) { Log.Write($"Wallpaper window: thumbnail of {path} failed: {ex.Message}"); }
        _wallThumbs[path] = img;
        return img;
    }

    private readonly Dictionary<string, string?> _wallThumbPaths = new();

    /// <summary>
    /// The path of a folder's own preview picture — a Lively thumbnail/preview, or one HaloBar captured — or null.
    /// Only a hit is cached: a miss is re-checked each time, so a preview that is still being captured (a web
    /// wallpaper snapshots itself a few seconds after it loads) appears as soon as it lands, without a restart.
    /// </summary>
    private string? ResolveFolderThumb(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_wallThumbPaths.TryGetValue(path, out var cached)) return cached;
        string? found = null;
        try
        {
            var dir = Directory.Exists(path) ? path : File.Exists(path) ? Path.GetDirectoryName(path) : null;
            if (dir != null)
                foreach (var cand in ThumbCandidates(dir))
                    if (!string.IsNullOrEmpty(cand) && File.Exists(cand)) { found = cand; break; }
        }
        catch (Exception ex) { Log.Write($"Wallpaper window: thumb lookup in {path} failed: {ex.Message}"); }
        if (found != null) _wallThumbPaths[path] = found;
        return found;
    }

    private static readonly string[] ThumbNames = ["thumbnail.jpg", "thumbnail.png", "thumb.jpg", "thumb.png", "preview.gif", "preview.jpg", "preview.png"];

    /// <summary>Candidate preview files for a wallpaper folder, best first: what LivelyInfo.json names, then common names, then any image.</summary>
    private static IEnumerable<string> ThumbCandidates(string dir)
    {
        // What the wallpaper itself declares (Lively convention).
        var info = Path.Combine(dir, "LivelyInfo.json");
        if (File.Exists(info))
        {
            string? thumb = null, preview = null;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(info));
                if (doc.RootElement.TryGetProperty("Thumbnail", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String) thumb = t.GetString();
                if (doc.RootElement.TryGetProperty("Preview", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String) preview = p.GetString();
            }
            catch { /* malformed info: fall through to the common names */ }
            if (!string.IsNullOrEmpty(thumb)) yield return Path.Combine(dir, thumb);
            if (!string.IsNullOrEmpty(preview)) yield return Path.Combine(dir, preview);
        }
        foreach (var name in ThumbNames) yield return Path.Combine(dir, name);
        // A preview HaloBar captured from the live wallpaper (for wallpapers that ship none, like CodePen ports).
        yield return WebWallpaper.ThumbFor(dir);
        // Last resort: any picture sitting in the folder root.
        if (FirstImageIn(dir) is { } any) yield return any;
    }

    private static readonly string[] ImageExts = [".jpg", ".jpeg", ".png", ".bmp", ".webp", ".gif"];

    private static string? FirstImageIn(string folder)
    {
        try
        {
            return Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder).FirstOrDefault(f => ImageExts.Contains(Path.GetExtension(f).ToLowerInvariant()))
                : null;
        }
        catch { return null; }
    }

    // ───────────────────────────── apply ─────────────────────────────

    private void SetWallpaper(string source, string path)
    {
        var s = _hub.Settings;
        s.LiveWallpaper = true;
        s.WallpaperSource = source;
        s.WallpaperPath = path;
        if (source != "aurora") AddRecent(source, path);
        s.Save();
        _applyLayout();
        Dirty = true;
    }

    /// <summary>Set a live video wallpaper from a direct http(s) URL (Media Foundation streams it). Ignores blanks and non-URLs.</summary>
    private void UseWallpaperUrl(string raw)
    {
        var url = raw.Trim();
        if (url.Length == 0) return;
        // Needs a real http(s) link; leave the text in place so the user can fix a typo.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            return;
        _wallpaperUrl?.Clear();
        if (_focused == _wallpaperUrl) EndTyping();
        SetWallpaper("video", url);
    }

    private void PickWallpaper(string source)
    {
        var s = _hub.Settings;
        if (source is "folder" or "web" or "slideshow")
            FolderPicker.Pick("Choose a wallpaper folder (a web wallpaper's index.html, or images for a slideshow)",
                s.WallpaperPath, folder =>
                {
                    // index.html → a Lively-style web wallpaper; otherwise a folder of images → slideshow.
                    var kind = File.Exists(Path.Combine(folder, "index.html")) ? "web" : "slideshow";
                    SetWallpaper(kind, folder);
                });
        else
            FolderPicker.PickFile("Choose a video, GIF or image", file =>
            {
                var ext = Path.GetExtension(file).ToLowerInvariant();
                var kind = ext == ".gif" ? "gif"
                    : ext is ".mp4" or ".mkv" or ".webm" or ".mov" or ".avi" or ".m4v" ? "video" : "image";
                SetWallpaper(kind, file);
            });
    }

    /// <summary>
    /// Adds "source|path" to the Library the first time it's used. Re-selecting a wallpaper that's already
    /// there leaves the order untouched — the gallery keeps its places instead of jumping the chosen one to
    /// the top. New ones go to the front, capped. Swaps the list by reference so the drawing thread never
    /// sees it half-changed.
    /// </summary>
    private void AddRecent(string source, string path)
    {
        var entry = source + "|" + path;
        var list = _hub.Settings.WallpaperRecents;
        if (list.Any(e => e.Equals(entry, StringComparison.OrdinalIgnoreCase))) return; // already there — keep its place
        var next = new List<string> { entry };
        next.AddRange(list);
        while (next.Count > 10) next.RemoveAt(next.Count - 1);
        _hub.Settings.WallpaperRecents = next;
    }

    private void RemoveRecent(string source, string path)
    {
        var entry = source + "|" + path;
        _hub.Settings.WallpaperRecents = _hub.Settings.WallpaperRecents.Where(e => !e.Equals(entry, StringComparison.OrdinalIgnoreCase)).ToList();
        _hub.Settings.Save();
        Dirty = true;
    }

    private static (string Source, string Path) SplitRecent(string entry)
    {
        var i = entry.IndexOf('|');
        return i < 0 ? (entry, "") : (entry[..i], entry[(i + 1)..]);
    }

    private static string WallpaperKind(string source) => source switch
    {
        "aurora" => "Built-in", "video" => "Video", "gif" => "GIF", "image" => "Image",
        "web" => "Web page", "slideshow" => "Slideshow", _ => "Wallpaper",
    };

    private static string WallpaperName(string source, string path)
    {
        if (source == "aurora") return "Aurora";
        if (path.Length == 0) return WallpaperKind(source);
        // A streamed video link: show its file name and host rather than a messy raw URL.
        if (path.StartsWith("http", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(path, UriKind.Absolute, out var u))
        {
            var file = Path.GetFileName(u.AbsolutePath.TrimEnd('/'));
            return file.Length > 0 ? $"{file} · {u.Host}" : $"Video link · {u.Host}";
        }
        return Path.GetFileName(path.TrimEnd('\\', '/'));
    }
}

using HaloBar.UI.Skins;
using HaloBar.UI.Skins.Engine;
using HaloBar.UI.Panels;
using HaloBar.UI.Tiles;
using SkiaSharp;

namespace HaloBar.UI;

/// <summary>
/// The Widgets window: the Settings window's glass frame with the widget gallery as its pages, and
/// the one place both the island's Home tiles and the desktop widgets are managed. "On island" orders
/// the Home tiles; "On desktop" lists what's pinned (lock or remove each); then one page per suite (Aurora, Mono,
/// Studio, your own), each widget a card with a live preview, the suite it belongs to, what it shows
/// and an Add/Remove button; then imported skin packs, HaloBar's built-in tiles, and how to make
/// your own suite.
/// </summary>
internal sealed partial class SettingsWindow
{
    private readonly bool _widgetMode;

    private sealed record WidgetPage(string Name, string? Heading, string Kind, string Key);

    /// <summary>One widget in the gallery: the id it's pinned with, its names, and how to draw its preview.</summary>
    private sealed record Card(string Id, string Title, string Group, string Info, Action<SKRect> Preview, bool IsTile = false);

    private List<WidgetPage> _widgetPages = [];
    private long _widgetPagesAt = -10_000;
    private List<Tile>? _tiles;

    private IReadOnlyList<string> PageNames => _wallpaperMode ? WallpaperPages().Select(p => p.Name).ToList()
        : _widgetMode ? WidgetPages().Select(p => p.Name).ToList() : Pages.Select(p => p.Page).ToList();

    private string? WidgetHeading(int i) => WidgetPages().ElementAtOrDefault(i)?.Heading;

    private List<WidgetPage> WidgetPages()
    {
        if (Environment.TickCount64 - _widgetPagesAt < 2000) return _widgetPages;
        _widgetPagesAt = Environment.TickCount64;
        var names = SkinLibrary.Names().ToList();
        var pages = new List<WidgetPage> { new("On island", "WHERE THEY ARE", "island", ""), new("On desktop", null, "desktop", "") };
        // Every suite, HaloBar's own and imported alike, in one alphabetical list.
        var suites = Suites(names, RmLibrary.Suite).Select(n => (Name: n, Key: RmLibrary.Suite + n))
            .Concat(Suites(names, RmLibrary.Imported).Select(n => (Name: n, Key: RmLibrary.Imported + n)))
            .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        for (var i = 0; i < suites.Count; i++) pages.Add(new(suites[i].Name, i == 0 ? "SUITES" : null, "suite", suites[i].Key));
        pages.Add(new("HaloBar tiles", "MORE", "tiles", ""));
        if (names.Any(n => !RmLibrary.Handles(n))) pages.Add(new("My skins", null, "mine", ""));
        pages.Add(new("Make your own", null, "make", ""));
        _widgetPages = pages;
        return pages;
    }

    private static IEnumerable<string> Suites(List<string> names, string prefix) =>
        names.Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(n => n[prefix.Length..].Split('\\')[0]).Distinct(StringComparer.OrdinalIgnoreCase);

    // ───────────────────────────── cards ─────────────────────────────

    private List<Card> SkinCards(string prefixedSuite)
    {
        var group = prefixedSuite[3..];
        return SkinLibrary.Names()
            .Where(n => n.StartsWith(prefixedSuite + "\\", StringComparison.OrdinalIgnoreCase))
            .Select(n => SkinCard(n, group)).OfType<Card>().ToList();
    }

    private Card? SkinCard(string name, string group)
    {
        var label = SkinLibrary.Label(name);
        var title = label.StartsWith(group + " · ", StringComparison.OrdinalIgnoreCase) ? label[(group.Length + 3)..] : label;
        var info = SkinLibrary.Load(name) is RmSkin rm ? rm.Information : "";
        return new Card("skin:" + name, title, group, info, box => PreviewSkin(box, name));
    }

    private List<Card> MyCards() =>
        SkinLibrary.Names().Where(n => !RmLibrary.Handles(n))
            .Select(n => new Card("skin:" + n, n, "My skins", "A skin file in the Skins folder.", box => PreviewSkin(box, n))).ToList();

    private List<Card> TileCards()
    {
        _tiles ??= TileCatalogue.Create(_hub);
        return _tiles.Select(t => new Card(t.Id, t.Name, "HaloBar tile", "Built into HaloBar. Goes on the island's Home page, the desktop, or both.", box => PreviewTile(box, t), IsTile: true)).ToList();
    }

    private List<Card> AllCards()
    {
        var cards = new List<Card>();
        foreach (var page in WidgetPages())
        {
            if (page.Kind is "suite" or "imported") cards.AddRange(SkinCards(page.Key));
            else if (page.Kind == "mine") cards.AddRange(MyCards());
            else if (page.Kind == "tiles") cards.AddRange(TileCards());
        }
        return cards;
    }

    private bool IsPinned(string id) => _hub.Settings.DesktopWidgets.Any(p => p.Tile.Equals(id, StringComparison.OrdinalIgnoreCase));

    private void TogglePin(string id)
    {
        var places = _hub.Settings.DesktopWidgets;
        if (places.FirstOrDefault(p => p.Tile.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } place) places.Remove(place);
        else places.Add(new DesktopWidgetPlace { Tile = id });
        _hub.Settings.Save();
        Dirty = true;
    }

    // ───────────────────────────── previews ─────────────────────────────

    private static readonly SKColor Wall1 = new(38, 52, 92), Wall2 = new(84, 52, 96);

    /// <summary>A wallpaper-like backdrop, so white skins read in the preview as they would on a desktop.</summary>
    private void Wallpaper(SKRect box, float radius)
    {
        using var paint = new SKPaint { IsAntialias = true };
        paint.Shader = SKShader.CreateLinearGradient(new SKPoint(box.Left, box.Top), new SKPoint(box.Right, box.Bottom), [Wall1, Wall2], SKShaderTileMode.Clamp);
        _ui.Canvas.DrawRoundRect(box, radius, radius, paint);
    }

    private void PreviewSkin(SKRect box, string name)
    {
        if (SkinLibrary.Load(name) is not { } skin) return;
        try
        {
            skin.Update(_hub);
            if (skin is RmSkin rm) rm.Layout();
            var w = Math.Max(1, skin.Width);
            var h = Math.Max(1, skin.Height);
            var k = Math.Min(Math.Min((box.Width - 20) / w, (box.Height - 20) / h), 1f);
            var c = _ui.Canvas;
            c.Save();
            c.ClipRoundRect(new SKRoundRect(box, 10), SKClipOperation.Intersect, true);
            c.Translate(box.MidX - w * k / 2, box.MidY - h * k / 2);
            c.Scale(k);
            if (skin is RmSkin r) r.DrawPreview(c);
            else
            {
                if (skin.Card) _ui.Fill(new SKRect(0, 0, w, h), 20, _hub.Theme.Background.WithAlpha(220));
                skin.Draw(_ui, new SKRect(0, 0, w, h));
            }
            c.Restore();
        }
        catch (Exception ex) { Log.Write($"Widgets window: preview of {name} failed: {ex.Message}"); }
    }

    private void PreviewTile(SKRect box, Tile tile, bool wide = false)
    {
        var theme = _hub.Theme;
        var keep = theme.TextOverride;
        try
        {
            var size = tile.Fixed ?? new SKSize(wide ? DesktopWidget.WideWidth : DesktopWidget.NarrowWidth, DesktopWidget.TileHeight);
            var k = Math.Min(Math.Min((box.Width - 20) / size.Width, (box.Height - 20) / size.Height), 1f);
            var c = _ui.Canvas;
            c.Save();
            c.ClipRoundRect(new SKRoundRect(box, 10), SKClipOperation.Intersect, true);
            c.Translate(box.MidX - size.Width * k / 2, box.MidY - size.Height * k / 2);
            c.Scale(k);
            var card = new SKRect(0, 0, size.Width, size.Height);
            // The tile on the island's own card colours, as it looks on the desktop.
            theme.TextOverride = null;
            if (tile.Card) _ui.Fill(card, 20, theme.Background.WithAlpha(236));
            c.ClipRoundRect(new SKRoundRect(card, tile.Card ? 20 : 0), SKClipOperation.Intersect, true);
            tile.Draw(_ui, card);
            c.Restore();
        }
        catch (Exception ex) { Log.Write($"Widgets window: preview of {tile.Id} failed: {ex.Message}"); }
        finally { theme.TextOverride = keep; }
    }

    // ───────────────────────────── pages ─────────────────────────────

    private void DrawWidgets(SKRect r)
    {
        var theme = _hub.Theme;
        var pages = WidgetPages();
        var page = pages[Math.Clamp(_page, 0, pages.Count - 1)];
        var query = _search.Text.Trim();
        _ui.Text(query.Length > 0 ? $"Results for “{query}”" : page.Name, r.Left + 32, 48, r.Width - 64, 22, Theme.Weight.Bold);

        var view = new SKRect(r.Left, 70, r.Right, r.Bottom);
        _viewHeight = view.Height;
        _ui.Canvas.Save();
        _ui.Canvas.ClipRect(view);
        _ui.HitClip = view;
        var top = view.Top + 12 - (float)_scroll.Value;
        var y = top;
        var width = Math.Min(r.Width - 64, 980);
        var left = r.Left + 32;

        if (query.Length > 0)
        {
            var found = AllCards().Where(c => c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                                             || c.Group.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                                             || c.Info.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
            if (found.Count == 0) _ui.Text("Nothing matches. Try another word.", left, y + 20, width, 13, Theme.Weight.Regular, theme.Dim);
            else y = DrawCards(found, left, y, width, view);
        }
        else switch (page.Kind)
        {
            case "island": y = DrawIsland(left, y, width); break;
            case "desktop": y = DrawPinned(left, y, width); break;
            case "suite":
            {
                var suite = page.Key[3..];
                var own = page.Key.StartsWith(RmLibrary.Suite, StringComparison.OrdinalIgnoreCase);
                var cards = SkinCards(page.Key);
                var author = own ? RmLibrary.SuiteInfo(suite, "Author") : cards.Select(c => SkinLibrary.Load(c.Id[5..]) as RmSkin).FirstOrDefault(k => k?.Author.Length > 0)?.Author;
                var description = own ? RmLibrary.SuiteInfo(suite, "Description") : null;
                var detail = $"{(author is { Length: > 0 } ? "By " + author + "  ·  " : "")}{cards.Count} widget{(cards.Count == 1 ? "" : "s")}  ·  every widget here belongs to the {suite} suite";
                y = own
                    ? DrawHeader(description ?? "A HaloBar suite.", detail, left, y, width,
                        ("Share as file", () => { if (RmLibrary.Export(suite) is { } file) _hub.Open(Path.GetDirectoryName(file)!); }),
                        ("Open folder", () => _hub.Open(Path.Combine(RmLibrary.SuitesRoot, suite))))
                    // Someone else's work: no sharing it on from here.
                    : DrawHeader($"The {suite} suite, installed from a skin package.", detail, left, y, width,
                        ("Open folder", () => _hub.Open(Path.Combine(RmLibrary.Root, suite))));
                y = DrawCards(cards, left, y, width, view);
                break;
            }
            case "mine":
                y = DrawHeader("Simple skins you wrote as single files in the Skins folder.", "For shapes, gradients and actions, make a suite (see Make your own).",
                    left, y, width, ("Open folder", () => _hub.Open(SkinLibrary.Folder)));
                y = DrawCards(MyCards(), left, y, width, view);
                break;
            case "tiles":
                y = DrawHeader("HaloBar's own tiles: put each on the island's Home page, the desktop, or both.",
                    "Make one wide, or change the island's order, on the On island and On desktop pages.", left, y, width);
                y = DrawCards(TileCards(), left, y, width, view);
                break;
            case "make":
                y = DrawMake(left, y, width);
                break;
        }

        _contentHeight = y - top + 24;
        _ui.HitClip = null;
        _ui.Canvas.Restore();
        var max = Math.Max(0, _contentHeight - _viewHeight);
        if (_scroll.Target > max) _scroll.Target = max;
    }

    /// <summary>A page's introduction on a pane, with its buttons on the right.</summary>
    private float DrawHeader(string text, string detail, float left, float y, float width, params (string Label, Action Click)[] buttons)
    {
        var theme = _hub.Theme;
        var pane = new SKRect(left, y, left + width, y + 72);
        Pane(pane, 14, raised: false);
        var buttonsWidth = buttons.Sum(b => _ui.Measure(b.Label, 12) + 30);
        _ui.Text(text, left + 18, y + 30, width - 40 - buttonsWidth, 13.5f, Theme.Weight.SemiBold);
        _ui.Text(detail, left + 18, y + 51, width - 40 - buttonsWidth, 11.5f, Theme.Weight.Regular, theme.Dim);
        var x = pane.Right - 16;
        foreach (var (label, click) in buttons.Reverse())
        {
            x -= _ui.Measure(label, 12) + 22;
            var action = click;
            _ui.Chip(x, pane.MidY, label, () => { action(); Dirty = true; }, false, 12);
            x -= 8;
        }
        return y + 72 + 18;
    }

    private const float CardWidth = 250, CardHeight = 262, CardGap = 16;

    private float DrawCards(List<Card> cards, float left, float y, float width, SKRect view)
    {
        if (cards.Count == 0)
        {
            _ui.Text("Nothing here yet.", left + 4, y + 20, width, 13, Theme.Weight.Regular, _hub.Theme.Dim);
            return y + 40;
        }
        var cols = Math.Max(1, (int)((width + CardGap) / (CardWidth + CardGap)));
        var cw = (width - CardGap * (cols - 1)) / cols;
        for (var i = 0; i < cards.Count; i++)
        {
            var col = i % cols;
            var row = i / cols;
            var rect = new SKRect(left + col * (cw + CardGap), y + row * (CardHeight + CardGap), left + col * (cw + CardGap) + cw, y + row * (CardHeight + CardGap) + CardHeight);
            if (rect.Bottom < view.Top || rect.Top > view.Bottom) continue; // off screen: not drawn
            DrawCard(cards[i], rect);
        }
        var rows = (cards.Count + cols - 1) / cols;
        return y + rows * (CardHeight + CardGap);
    }

    private void DrawCard(Card card, SKRect r)
    {
        var theme = _hub.Theme;
        var on = IsPinned(card.Id);
        Pane(r, 16, raised: false);
        if (_ui.Hovering(r)) _ui.Fill(Ui.Inflate(r, -1), 15, theme.Overlay(10));
        var preview = new SKRect(r.Left + 10, r.Top + 10, r.Right - 10, r.Top + 150);
        Wallpaper(preview, 10);
        card.Preview(preview);
        _ui.Hit(preview, () => { }); // the preview isn't live: clicks on it do nothing
        var w = r.Width - 28;
        _ui.Text(card.Group.ToUpper(System.Globalization.CultureInfo.CurrentCulture), r.Left + 14, preview.Bottom + 20, w, 9.5f, Theme.Weight.SemiBold, theme.Accent);
        _ui.Text(card.Title, r.Left + 14, preview.Bottom + 40, w, 14, Theme.Weight.SemiBold);
        if (card.Info.Length > 0) _ui.Wrapped(card.Info, r.Left + 14, preview.Bottom + 50, w, 2, 11, theme.Dim);
        var id = card.Id;
        if (card.IsTile)
        {
            // A tile can go on the island's Home page, the desktop, or both.
            var onIsland = _hub.Settings.HomeTiles.Contains(id);
            var desk = on ? "Desktop  ✓" : "+ Desktop";
            var isle = onIsland ? "Island  ✓" : "+ Island";
            var x = r.Right - 14 - (_ui.Measure(desk, 12) + 22);
            _ui.Chip(x, r.Bottom - 22, desk, () => TogglePin(id), on, 12, accent: !on);
            _ui.Chip(x - 8 - (_ui.Measure(isle, 12) + 22), r.Bottom - 22, isle, () => ToggleIsland(id), onIsland, 12, accent: !onIsland);
            return;
        }
        var label = on ? "On desktop  ✓" : "Add to desktop";
        _ui.Chip(r.Right - 14 - (_ui.Measure(label, 12) + 22), r.Bottom - 22, label, () => TogglePin(id), on, 12, accent: !on);
    }

    /// <summary>Adds a tile to the end of the island's Home page (at its usual width), or takes it off.</summary>
    private void ToggleIsland(string id)
    {
        var s = _hub.Settings;
        if (s.HomeTiles.Remove(id)) s.HomeWide.Remove(id);
        else
        {
            s.HomeTiles.Add(id);
            _tiles ??= TileCatalogue.Create(_hub);
            if (_tiles.FirstOrDefault(t => t.Id == id)?.WideByDefault == true && !s.HomeWide.Contains(id)) s.HomeWide.Add(id);
        }
        s.Save();
        Dirty = true;
    }

    /// <summary>
    /// The island's Home page: its tiles in order (four slots to a page, a wide tile takes two), each
    /// with arrows to move it, a Wide switch and Remove; then the options those tiles use.
    /// </summary>
    private float DrawIsland(float left, float y, float width)
    {
        var theme = _hub.Theme;
        var s = _hub.Settings;
        _tiles ??= TileCatalogue.Create(_hub);
        var tilesPage = WidgetPages().FindIndex(p => p.Kind == "tiles");
        y = DrawHeader("The tiles on the island's Home page, in order. Four slots to a page; a wide tile takes two.",
            "Add tiles from HaloBar tiles. The arrows change the order.", left, y, width,
            ("Add tiles", () => { if (tilesPage >= 0) ShowPage(tilesPage); }));

        var ids = s.HomeTiles.Where(id => _tiles.Any(t => t.Id == id)).ToList();
        if (ids.Count == 0)
        {
            _ui.Text("No tiles on the island yet.", left + 4, y + 20, width, 13, Theme.Weight.Regular, theme.Dim);
            y += 50;
        }
        else
        {
            const float rowH = 92;
            var list = new SKRect(left, y, left + width, y + ids.Count * rowH);
            Pane(list, 14, raised: false);
            int page = 1, slot = 0;
            for (var i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                var tile = _tiles.First(t => t.Id == id);
                var wide = s.HomeWide.Contains(id);
                var span = wide ? 2 : 1;
                if (slot + span > 4) { page++; slot = 0; }
                slot += span;
                var row = new SKRect(left, y, left + width, y + rowH);
                if (i > 0) _ui.Fill(new SKRect(left + 16, y, left + width - 16, y + 1), 0, theme.Overlay(14));
                var thumb = new SKRect(left + 12, y + 10, left + 152, y + rowH - 10);
                Wallpaper(thumb, 8);
                PreviewTile(thumb, tile, wide);
                _ui.Hit(thumb, () => { });
                _ui.Text($"PAGE {page}", thumb.Right + 18, y + 32, 200, 9.5f, Theme.Weight.SemiBold, theme.Accent);
                _ui.Text(tile.Name, thumb.Right + 18, y + 54, width - 520, 14, Theme.Weight.SemiBold);

                var x = row.Right - 16;
                var removeW = _ui.Measure("Remove", 12) + 22;
                x -= removeW;
                _ui.Chip(x, row.MidY, "Remove", () => ToggleIsland(id), false, 12);
                x -= 70;
                _ui.Switch(x, row.MidY, wide, () =>
                {
                    if (!s.HomeWide.Remove(id)) s.HomeWide.Add(id);
                    s.Save();
                    Dirty = true;
                });
                _ui.Text("Wide", x - 10, row.MidY + 4.5f, 50, 12, Theme.Weight.Regular, theme.Dim, SKTextAlign.Right);
                x -= 70;
                var index = i;
                var downW = _ui.Measure("↓", 12) + 22;
                x -= downW;
                if (i < ids.Count - 1) _ui.Chip(x, row.MidY, "↓", () => MoveIsland(ids, index, +1), false, 12);
                x -= downW + 6;
                if (i > 0) _ui.Chip(x, row.MidY, "↑", () => MoveIsland(ids, index, -1), false, 12);
                y += rowH;
            }
            y += 18;
        }

        SettingsPanel.Row[] options =
        [
            new("Temperature", "For the weather tiles and the island", () => s.WeatherFahrenheit ? "°F" : "°C", () =>
            {
                s.WeatherFahrenheit = !s.WeatherFahrenheit;
                s.Save();
                _ = _hub.Weather.RefreshAsync();
            }),
            new("Weather look", "Colourful skies, or plain", () => s.WeatherColourful ? "Colourful" : "Minimal", () =>
            {
                s.WeatherColourful = !s.WeatherColourful;
                s.Save();
            }),
            new("Focus timer", "Focus and break lengths for the Focus timer tile", () => $"{s.FocusMinutes} / {s.BreakMinutes} min", () =>
            {
                (s.FocusMinutes, s.BreakMinutes) = (s.FocusMinutes, s.BreakMinutes) switch
                {
                    (25, 5) => (50, 10),
                    (50, 10) => (90, 15),
                    (90, 15) => (15, 3),
                    _ => (25, 5),
                };
                s.Save();
            }),
            new("Break reminder", "A nudge to stand up and look away now and then", null, () =>
            {
                s.BreakReminder = !s.BreakReminder;
                s.Save();
            }, On: () => s.BreakReminder),
        ];
        if (s.BreakReminder)
            options = [.. options, new("Remind me every", null, () => $"{s.BreakEveryMinutes} min", () =>
            {
                s.BreakEveryMinutes = s.BreakEveryMinutes switch { 30 => 45, 45 => 50, 50 => 60, 60 => 90, _ => 30 };
                s.Save();
            })];
        return DrawSection("Tile options", options, left, y, Math.Min(width, 760));
    }

    /// <summary>Moves the island tile at <paramref name="index"/> (of the shown list) one place up or down.</summary>
    private void MoveIsland(List<string> shown, int index, int by)
    {
        var other = index + by;
        if (other < 0 || other >= shown.Count) return;
        var list = _hub.Settings.HomeTiles;
        int a = list.IndexOf(shown[index]), b = list.IndexOf(shown[other]);
        if (a < 0 || b < 0) return;
        (list[a], list[b]) = (list[b], list[a]);
        _hub.Settings.Save();
        Dirty = true;
    }

    /// <summary>What's on the desktop now: each widget with its suite, a lock switch and Remove.</summary>
    private float DrawPinned(float left, float y, float width)
    {
        var theme = _hub.Theme;
        var places = _hub.Settings.DesktopWidgets;
        var allLocked = places.Count > 0 && places.All(p => p.Locked);
        _tiles ??= TileCatalogue.Create(_hub);
        var bar = new SKRect(left, y, left + width, y + 58);
        Pane(bar, 14, raised: false);
        _ui.Text("Lock all widgets", left + 18, y + 25, width - 120, 13.5f, Theme.Weight.SemiBold);
        _ui.Text("Locked widgets can't be dragged; their buttons still work.", left + 18, y + 44, width - 120, 11.5f, Theme.Weight.Regular, theme.Dim);
        _ui.Switch(bar.Right - 52, bar.MidY, allLocked, () => { DesktopWidget.LockAll(_hub.Settings, !allLocked); Dirty = true; });
        y += 58 + 18;

        if (places.Count == 0)
        {
            _ui.Text("Nothing on the desktop yet. Pick widgets from a suite on the left.", left + 4, y + 20, width, 13, Theme.Weight.Regular, theme.Dim);
            return y + 40;
        }
        var cards = AllCards().ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        const float rowH = 92;
        var list = new SKRect(left, y, left + width, y + places.Count * rowH);
        Pane(list, 14, raised: false);
        foreach (var place in places.ToList())
        {
            var row = new SKRect(left, y, left + width, y + rowH);
            if (y > list.Top) _ui.Fill(new SKRect(left + 16, y, left + width - 16, y + 1), 0, theme.Overlay(14));
            var thumb = new SKRect(left + 12, y + 10, left + 152, y + rowH - 10);
            Wallpaper(thumb, 8);
            cards.TryGetValue(place.Tile, out var card);
            if (card is { IsTile: true } && _tiles!.FirstOrDefault(t => t.Id == place.Tile) is { } desktopTile) PreviewTile(thumb, desktopTile, place.Wide);
            else card?.Preview(thumb);
            _ui.Hit(thumb, () => { });
            var title = card?.Title ?? place.Tile;
            var group = card?.Group ?? "";
            _ui.Text(group.ToUpper(System.Globalization.CultureInfo.CurrentCulture), thumb.Right + 18, y + 32, width - 420, 9.5f, Theme.Weight.SemiBold, theme.Accent);
            _ui.Text(title, thumb.Right + 18, y + 54, width - 420, 14, Theme.Weight.SemiBold);
            var p = place;
            var removeW = _ui.Measure("Remove", 12) + 22;
            _ui.Chip(row.Right - 16 - removeW, row.MidY, "Remove", () => { _hub.Settings.DesktopWidgets.Remove(p); _hub.Settings.Save(); Dirty = true; }, false, 12);
            var switchX = row.Right - 16 - removeW - 70;
            _ui.Text("Locked", switchX - 10, row.MidY + 4.5f, 56, 12, Theme.Weight.Regular, theme.Dim, SKTextAlign.Right);
            _ui.Switch(switchX, row.MidY, p.Locked, () => { p.Locked = !p.Locked; _hub.Settings.Save(); Dirty = true; });
            // Click-through: the widget ignores the mouse so the desktop under it stays usable. This is the
            // reliable way to turn it back off, since once it's on the widget's own right-click can't be reached.
            var throughX = switchX - 150;
            _ui.Text("Through", throughX - 10, row.MidY + 4.5f, 62, 12, Theme.Weight.Regular, theme.Dim, SKTextAlign.Right);
            _ui.Switch(throughX, row.MidY, p.ClickThrough, () => { p.ClickThrough = !p.ClickThrough; _hub.Settings.Save(); Dirty = true; });
            if (!p.Tile.StartsWith("skin:", StringComparison.OrdinalIgnoreCase))
            {
                // Tiles can be wide on the desktop too; the window is rebuilt at its new size.
                var wideX = throughX - 140;
                _ui.Text("Wide", wideX - 10, row.MidY + 4.5f, 50, 12, Theme.Weight.Regular, theme.Dim, SKTextAlign.Right);
                _ui.Switch(wideX, row.MidY, p.Wide, () =>
                {
                    var all = _hub.Settings.DesktopWidgets;
                    var at = all.IndexOf(p);
                    if (at >= 0) all[at] = new DesktopWidgetPlace { Tile = p.Tile, X = p.X, Y = p.Y, Wide = !p.Wide, Opacity = p.Opacity, Scale = p.Scale, Locked = p.Locked, ClickThrough = p.ClickThrough };
                    _hub.Settings.Save();
                    Dirty = true;
                });
            }
            y += rowH;
        }
        return y + 18;
    }

    private float DrawMake(float left, float y, float width)
    {
        var guide = Path.Combine(SkinLibrary.Folder, "Skins guide.md");
        SettingsPanel.Row[] rows =
        [
            new("Start a new suite", "A copy of Mono to change as you like: colours, fonts, layout", () => "Create", CreateSuite),
            new("How skins work", "The guide: suites, measures, meters, actions, fonts", () => "Open", () => _hub.Open(File.Exists(guide) ? guide : Path.Combine(SkinLibrary.Folder, "README.txt"))),
            new("Your suites", RmLibrary.SuitesRoot, () => "Open", () => { Directory.CreateDirectory(RmLibrary.SuitesRoot); _hub.Open(RmLibrary.SuitesRoot); }),
            new("Install a suite someone shared", "Drop the .hbskin file into the Skins folder", () => "Open", () => _hub.Open(SkinLibrary.Folder)),
        ];
        return DrawSection("Make your own", rows, left, y, Math.Min(width, 760));
    }

    /// <summary>Copies the Mono suite to a new "My Suite" and opens it to edit.</summary>
    private void CreateSuite()
    {
        try
        {
            var source = Path.Combine(RmLibrary.SuitesRoot, "Mono");
            if (!Directory.Exists(source)) return;
            var name = "My Suite";
            for (var n = 2; Directory.Exists(Path.Combine(RmLibrary.SuitesRoot, name)); n++) name = $"My Suite {n}";
            var target = Path.Combine(RmLibrary.SuitesRoot, name);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var dest = Path.Combine(target, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
            }
            File.WriteAllText(Path.Combine(target, "suite.ini"),
                $"[Suite]\r\nName={name}\r\nAuthor={Environment.UserName}\r\nVersion=1\r\nDescription=My own suite, started from Mono.\r\nLicense=Fonts: Bahnschrift (comes with Windows).\r\n");
            RmLibrary.Rescan();
            _widgetPagesAt = -10_000;
            _hub.Open(target);
            var index = WidgetPages().FindIndex(p => p.Key.Equals(RmLibrary.Suite + name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) ShowPage(index);
            Log.Write($"Skins: started a new suite {name}");
        }
        catch (Exception ex) { Log.Write($"Skins: couldn't start a new suite: {ex.Message}"); }
    }
}

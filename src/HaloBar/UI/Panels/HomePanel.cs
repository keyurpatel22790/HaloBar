using HaloBar.Services;
using HaloBar.UI.Skins;
using HaloBar.UI.Tiles;
using SkiaSharp;

namespace HaloBar.UI.Panels;

/// <summary>
/// Widget tiles in pages of four slots; a wide tile takes two. The wheel or the dots turn the
/// page. "Edit" opens the Widgets window, where the island's tiles and the desktop's widgets are
/// both chosen, ordered and sized.
/// </summary>
internal sealed class HomePanel : Panel
{
    private const int SlotsPerPage = 4;
    private readonly List<Tile> _catalogue;
    private int _page;
    private Spring _slide = new(0, 260, 0.9);
    private readonly HashSet<string> _failed = [];

    public HomePanel(Hub hub) : base(hub) => _catalogue = TileCatalogue.Create(hub);

    public override string Title => "Home";
    public override void Icon(SKCanvas c, float cx, float cy, float size, SKColor color) => Icons.Home(c, cx, cy, size, color);

    public override IEnumerable<(string Label, Action Click)> Actions => [("Edit", () => Hub.OpenSettings("widgets:On island"))];

    public override double FrameInterval
    {
        get
        {
            if (!_slide.Settled) return 1 / 60.0;
            var pages = Pages();
            if (pages.Count == 0) return 1;
            return pages[Math.Min(_page, pages.Count - 1)].Min(p => p.Tile.FrameInterval);
        }
    }

    private List<string> Chosen => Hub.Settings.HomeTiles;
    private List<string> Wide => Hub.Settings.HomeWide;

    /// <summary>The chosen tiles laid into pages: each entry is the tile, its first slot and how many it spans.</summary>
    private List<List<(Tile Tile, int Slot, int Span)>> Pages()
    {
        var pages = new List<List<(Tile, int, int)>>();
        var page = new List<(Tile, int, int)>();
        var slot = 0;
        foreach (var id in Chosen)
        {
            var tile = _catalogue.FirstOrDefault(t => t.Id == id);
            if (tile == null) continue;
            var span = Wide.Contains(id) ? 2 : 1;
            if (slot + span > SlotsPerPage)
            {
                pages.Add(page);
                page = [];
                slot = 0;
            }
            page.Add((tile, slot, span));
            slot += span;
        }
        if (page.Count > 0) pages.Add(page);
        return pages;
    }

    public override void Update(double dt) => _slide.Step(dt);

    /// <summary>"edit" (or "desktop") opens the Widgets window there; a number turns to that page.</summary>
    public override void GoTo(string place)
    {
        if (place.Equals("edit", StringComparison.OrdinalIgnoreCase)) Hub.OpenSettings("widgets:On island");
        else if (place.Equals("desktop", StringComparison.OrdinalIgnoreCase)) Hub.OpenSettings("widgets:On desktop");
        if (int.TryParse(place, out var page))
        {
            Turn(page - 1, Math.Max(1, Pages().Count));
            _slide.Snap(_page);
        }
    }

    public override bool Wheel(float notches)
    {
        var count = Pages().Count;
        if (count <= 1) return false;
        Turn(_page + (notches < 0 ? 1 : -1), count);
        return true;
    }

    private void Turn(int page, int count)
    {
        _page = Math.Clamp(page, 0, count - 1);
        _slide.Target = _page;
    }

    public override void Draw(Ui ui, SKRect body)
    {
        var pages = Pages();
        if (pages.Count == 0)
        {
            ui.Empty(body, "No tiles", "Choose some with Edit (opens Widgets)");
            return;
        }
        if (_page >= pages.Count) Turn(pages.Count - 1, pages.Count);

        // Even margins on every side, WITHOUT shrinking the tiles: the side margin used to be far
        // larger than the top/bottom, so bring the sides in rather than pushing top/bottom out (which
        // would make the tiles too short for their content). Dots sit in the lower margin.
        const float gap = 10, side = 12;
        var dots = pages.Count > 1;
        var slotW = (body.Width - side * 2 - gap * (SlotsPerPage - 1)) / SlotsPerPage;
        var top = body.Top + 8;
        var bottom = body.Bottom - (dots ? 18 : 8);

        ui.Canvas.Save();
        ui.Canvas.ClipRect(new SKRect(body.Left + 4, body.Top, body.Right - 4, body.Bottom));
        for (var p = 0; p < pages.Count; p++)
        {
            var shift = (float)((p - _slide.Value) * body.Width);
            if (Math.Abs(shift) >= body.Width) continue;
            foreach (var (tile, slot, span) in pages[p])
            {
                var x = body.Left + side + shift + slot * (slotW + gap);
                var r = new SKRect(x, top, x + slotW * span + gap * (span - 1), bottom);
                DrawTile(ui, tile, r);
            }
        }
        ui.Canvas.Restore();

        if (!dots) return;
        var dotsY = body.Bottom - 6;
        var start = body.MidX - (pages.Count - 1) * 5;
        for (var p = 0; p < pages.Count; p++)
        {
            var cx = start + p * 10;
            ui.Circle(cx, dotsY, p == _page ? 3 : 2.3f, p == _page ? Theme.Text : Theme.Faint);
            var chosen = p;
            ui.Hit(new SKRect(cx - 5, dotsY - 6, cx + 5, dotsY + 6), () => Turn(chosen, pages.Count));
        }
    }

    private void DrawTile(Ui ui, Tile tile, SKRect r)
    {
        ui.Card(r);
        ui.Canvas.Save();
        ui.Canvas.ClipRoundRect(new SKRoundRect(r, Design.Card), SKClipOperation.Intersect, true);
        var saved = ui.Canvas.SaveCount;
        try
        {
            tile.Draw(ui, r);
            _failed.Remove(tile.Id);
        }
        catch (Exception ex)
        {
            // One broken tile shouldn't take the page down with it.
            if (_failed.Add(tile.Id)) Log.Write($"Tile {tile.Id} failed to draw: {ex}");
            ui.Canvas.RestoreToCount(saved);
            ui.Text($"{tile.Name} hit a problem", r.MidX, r.MidY, r.Width - 16, 10.5f, Theme.Weight.Regular, Theme.Faint, SKTextAlign.Center);
        }
        ui.Canvas.Restore();
    }
}

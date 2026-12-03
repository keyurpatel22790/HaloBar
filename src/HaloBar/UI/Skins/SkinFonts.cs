using SkiaSharp;

namespace HaloBar.UI.Skins;

/// <summary>
/// Custom fonts for skins (<c>Font = Anurati</c>). A name is looked up first in any folders the
/// skin brings (a skin pack's @Resources\Fonts), then in the skins' Fonts folder
/// (…\HaloBar\Skins\Fonts\*.ttf|otf, matched by family or file name, so fonts work without
/// installing them), then among the fonts installed in Windows.
/// </summary>
internal static class SkinFonts
{
    public static string Folder => Path.Combine(SkinLibrary.Folder, "Fonts");

    private static readonly Dictionary<string, SKTypeface?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (DateTime Stamp, List<(string Stem, SKTypeface Face)> Faces)> Folders = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Reported = new(StringComparer.OrdinalIgnoreCase);
    // Folders are looked at again at most every couple of seconds: Find runs for every text on every
    // frame, and asking the disk each time cost more than drawing the text.
    private static readonly Dictionary<string, long> Checked = new(StringComparer.OrdinalIgnoreCase);
    private const long RecheckMs = 2000;
    private static readonly object Gate = new();

    /// <summary>The typeface for <paramref name="name"/> at <paramref name="weight"/>, or null when it isn't found.</summary>
    public static SKTypeface? Find(string name, Theme.Weight weight) =>
        Find(name, weight switch { Theme.Weight.Bold => 700, Theme.Weight.SemiBold => 600, _ => 400 }, false, null);

    /// <summary>
    /// The typeface for <paramref name="name"/> nearest <paramref name="weight"/> (100–900), looking in
    /// <paramref name="extra"/> folders first. Null when no folder has it and Windows doesn't either.
    /// </summary>
    public static SKTypeface? Find(string name, int weight, bool italic, IReadOnlyList<string>? extra)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        lock (Gate) return FindLocked(name, weight, italic, extra);
    }

    private static SKTypeface? FindLocked(string name, int weight, bool italic, IReadOnlyList<string>? extra)
    {
        name = name.Trim();
        var folders = new List<string>();
        if (extra != null) folders.AddRange(extra);
        folders.Add(Folder);
        var changed = false;
        foreach (var f in folders) changed |= Refresh(f);
        if (changed) Cache.Clear();
        var key = $"{name}|{weight}|{italic}|{string.Join(";", folders)}";
        if (Cache.TryGetValue(key, out var hit)) return hit;

        var stem = Path.GetFileNameWithoutExtension(name);
        SKTypeface? face = null;
        foreach (var folder in folders)
        {
            var faces = Folders[folder].Faces;
            var family = faces.Where(f => f.Face.FamilyName.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            face = family
                       .OrderBy(f => Math.Abs(f.Face.FontStyle.Weight - weight) + (f.Face.FontStyle.Slant != SKFontStyleSlant.Upright == italic ? 0 : 1000))
                       .Select(f => f.Face).FirstOrDefault()
                   ?? faces.Where(f => f.Stem.Equals(stem, StringComparison.OrdinalIgnoreCase)).Select(f => f.Face).FirstOrDefault();
            if (face != null) break;
        }

        if (face == null)
        {
            var style = new SKFontStyle(weight, (int)SKFontStyleWidth.Normal, italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
            var installed = SKFontManager.Default.MatchFamily(name, style);
            if (installed != null && installed.FamilyName.Equals(name, StringComparison.OrdinalIgnoreCase)) face = installed;
            else installed?.Dispose();
        }
        // "Bahnschrift Light", "Segoe UI Variable Display Semibold": a family plus style words.
        if (face == null && SplitStyle(name, weight, italic) is { } split && split.Family != name)
        {
            var installed = SKFontManager.Default.MatchFamily(split.Family, split.Style);
            if (installed != null && installed.FamilyName.Equals(split.Family, StringComparison.OrdinalIgnoreCase)) face = installed;
            else installed?.Dispose();
        }
        if (face == null && Reported.Add(name)) Log.Write($"Skins: font '{name}' not found (put the .ttf/.otf in {Folder} or install it)");
        Cache[key] = face;
        return face;
    }

    private static readonly (string Word, int Weight)[] Weights =
    [
        ("thin", 100), ("extralight", 200), ("ultralight", 200), ("semilight", 350), ("light", 300), ("regular", 400), ("normal", 400),
        ("medium", 500), ("semibold", 600), ("demibold", 600), ("extrabold", 800), ("ultrabold", 800), ("bold", 700), ("black", 900), ("heavy", 900),
    ];

    private static readonly (string Word, SKFontStyleWidth Width)[] Widths =
    [
        ("extracondensed", SKFontStyleWidth.ExtraCondensed), ("semicondensed", SKFontStyleWidth.SemiCondensed), ("condensed", SKFontStyleWidth.Condensed),
        ("semiexpanded", SKFontStyleWidth.SemiExpanded), ("expanded", SKFontStyleWidth.Expanded),
    ];

    /// <summary>Peels style words off the end of a font name: "Bahnschrift SemiBold Condensed" → Bahnschrift, 600, condensed.</summary>
    private static (string Family, SKFontStyle Style)? SplitStyle(string name, int weight, bool italic)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var width = SKFontStyleWidth.Normal;
        var found = false;
        while (words.Count > 1)
        {
            var w = words[^1].ToLowerInvariant();
            if (w == "italic" || w == "oblique") { italic = true; }
            else if (Widths.FirstOrDefault(x => x.Word == w) is { Word: not null } wd) width = wd.Width;
            else if (Weights.FirstOrDefault(x => x.Word == w) is { Word: not null } wt) weight = wt.Weight;
            else break;
            words.RemoveAt(words.Count - 1);
            found = true;
        }
        if (!found) return null;
        return (string.Join(' ', words), new SKFontStyle(weight, (int)width, italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright));
    }

    /// <summary>(Re)reads a fonts folder when a file was added or removed. True when it changed.</summary>
    private static bool Refresh(string folder)
    {
        var now = Environment.TickCount64;
        if (Folders.ContainsKey(folder) && Checked.TryGetValue(folder, out var at) && now - at < RecheckMs) return false;
        Checked[folder] = now;
        var stamp = Directory.Exists(folder) ? Directory.GetLastWriteTimeUtc(folder) : DateTime.MinValue;
        if (Folders.TryGetValue(folder, out var known) && known.Stamp == stamp) return false;
        var faces = new List<(string, SKTypeface)>();
        if (Directory.Exists(folder))
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (Path.GetExtension(file).ToLowerInvariant() is not (".ttf" or ".otf" or ".ttc")) continue;
                try
                {
                    if (SKTypeface.FromFile(file) is { } face) faces.Add((Path.GetFileNameWithoutExtension(file), face));
                }
                catch (Exception ex) { Log.Write($"Skins: couldn't load font {file}: {ex.Message}"); }
            }
        Folders[folder] = (stamp, faces);
        return true;
    }

    /// <summary>Text drawn letter by letter with extra space between letters (Spacing = px).</summary>
    public static void DrawSpaced(SKCanvas canvas, string text, float x, float baseline, SKFont font, float spacing, SKColor color, SKTextAlign align)
    {
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        DrawSpaced(canvas, text, x, baseline, font, 0, spacing, paint, align);
    }

    /// <summary>
    /// Text drawn letter by letter: <paramref name="lead"/> px before each letter and
    /// <paramref name="trail"/> after it (the classic format's CharacterSpacing), aligned on <paramref name="x"/>.
    /// </summary>
    public static void DrawSpaced(SKCanvas canvas, string text, float x, float baseline, SKFont font, float lead, float trail, SKPaint paint, SKTextAlign align)
    {
        var parts = Letters(text);
        if (parts.Count == 0) return;
        var widths = parts.Select(p => font.MeasureText(p)).ToArray();
        var total = SpacedWidth(widths, lead, trail);
        var left = align switch { SKTextAlign.Center => x - total / 2, SKTextAlign.Right => x - total, _ => x };
        for (var i = 0; i < parts.Count; i++)
        {
            canvas.DrawText(parts[i], left, baseline, SKTextAlign.Left, font, paint);
            left += widths[i] + lead + trail;
        }
    }

    /// <summary>The width <see cref="DrawSpaced(SKCanvas, string, float, float, SKFont, float, float, SKPaint, SKTextAlign)"/> takes.</summary>
    public static float SpacedWidth(string text, SKFont font, float lead, float trail) =>
        SpacedWidth(Letters(text).Select(p => font.MeasureText(p)).ToArray(), lead, trail);

    // Space goes only between letters, not before the first or after the last, so centred text stays centred.
    private static float SpacedWidth(float[] widths, float lead, float trail) =>
        widths.Length == 0 ? 0 : widths.Sum() + (lead + trail) * (widths.Length - 1);

    private static List<string> Letters(string text)
    {
        var parts = new List<string>();
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext()) parts.Add(e.GetTextElement());
        return parts;
    }

    /// <summary>Case = upper | lower | title.</summary>
    public static string ApplyCase(string text, string mode) => mode.Trim().ToLowerInvariant() switch
    {
        "upper" => text.ToUpper(),
        "lower" => text.ToLower(),
        "title" or "proper" => System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(text.ToLower()),
        _ => text,
    };
}

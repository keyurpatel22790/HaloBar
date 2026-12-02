using SkiaSharp;

namespace HaloBar.UI.Skins;

/// <summary>One visible element of a skin: text, a rectangle, a bar, a line graph, an arc, or an image.</summary>
internal sealed class SkinMeter
{
    public string Name = "", Type = "";
    public Dictionary<string, string> Opt = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, SKImage?> ImageCache = new(StringComparer.OrdinalIgnoreCase);

    public void Draw(Ui ui, SKRect o, Skin skin)
    {
        float F(string key, float d = 0) => float.TryParse(skin.Expand(Opt.GetValueOrDefault(key, "")), out var v) ? v : d;
        string S(string key, string d = "") => Opt.TryGetValue(key, out var raw) ? skin.Expand(raw) : d;
        SKColor Col(string key, SKColor d) => Skin.Colour(S(key), d);

        float x = o.Left + F("X"), y = o.Top + F("Y"), w = F("W", 100), h = F("H", 18);
        var measure = skin.Measure(S("Measure"));

        switch (Type.ToLowerInvariant())
        {
            case "rect":
            {
                var rect = new SKRect(x, y, x + w, y + h);
                var radius = F("Radius", 0);
                using var fill = new SKPaint { IsAntialias = true, Color = Col("Color", new SKColor(0, 0, 0, 120)) };
                ui.Canvas.DrawRoundRect(rect, radius, radius, fill);
                if (F("StrokeWidth") > 0)
                    using (var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = F("StrokeWidth"), Color = Col("StrokeColor", SKColors.White.WithAlpha(40)) })
                        ui.Canvas.DrawRoundRect(rect, radius, radius, stroke);
                break;
            }
            case "text":
            {
                var size = F("FontSize", 13);
                var text = SkinFonts.ApplyCase(Substitute(S("Text"), skin), S("Case"));
                var align = S("Align", "left").ToLowerInvariant() switch { "center" => SKTextAlign.Center, "right" => SKTextAlign.Right, _ => SKTextAlign.Left };
                // No width given: allow the full skin width (the anchor X + Align place it).
                var maxW = Math.Max(10, Opt.ContainsKey("W") ? w : skin.Width);
                var weight = Weight(S("Weight"));
                var spacing = F("Spacing", 0);
                // A soft shadow so text stays legible floating on any wallpaper (Shadow = 0 turns it off).
                var shadow = S("Shadow", "1") is "1" or "true";
                var shadowColor = SKColors.Black.WithAlpha((byte)Math.Clamp(F("ShadowAlpha", 120), 0, 255));
                var color = Col("Color", SKColors.White);
                var face = SkinFonts.Find(S("Font"), weight);
                if (face == null && spacing == 0)
                {
                    var baseline = y + size * 0.82f;
                    if (shadow) ui.Text(text, x + 1.2f, baseline + 1.2f, maxW, size, weight, shadowColor, align);
                    ui.Text(text, x, baseline, maxW, size, weight, color, align);
                    break;
                }
                // A skin font (or letter spacing): Y is the top of the text, as in the classic format.
                using (var font = face != null
                           ? new SKFont(face, size) { Edging = SKFontEdging.Antialias, Subpixel = true }
                           : ui.Theme.Font(size, weight, text))
                {
                    var baseline = face != null ? y - font.Metrics.Ascent : y + size * 0.82f;
                    void Line(float dx, float dy, SKColor c)
                    {
                        if (spacing != 0) SkinFonts.DrawSpaced(ui.Canvas, text, x + dx, baseline + dy, font, spacing, c, align);
                        else ui.Theme.DrawLine(ui.Canvas, text, x + dx, baseline + dy, maxW, font, c, align);
                    }
                    if (shadow) Line(1.2f, 1.2f, shadowColor);
                    Line(0, 0, color);
                }
                break;
            }
            case "bar":
            {
                var frac = (float)(measure?.Percent ?? 0);
                var vertical = S("Orientation").StartsWith("vert", StringComparison.OrdinalIgnoreCase);
                var track = new SKRect(x, y, x + w, y + h);
                var radius = F("Radius", Math.Min(w, h) / 2);
                using (var bg = new SKPaint { IsAntialias = true, Color = Col("Background", SKColors.White.WithAlpha(28)) })
                    ui.Canvas.DrawRoundRect(track, radius, radius, bg);
                var fill = vertical
                    ? new SKRect(x, y + h * (1 - frac), x + w, y + h)
                    : new SKRect(x, y, x + w * frac, y + h);
                using (var fg = new SKPaint { IsAntialias = true, Color = Col("Color", new SKColor(0x4C, 0x9A, 0xFF)) })
                    ui.Canvas.DrawRoundRect(fill, radius, radius, fg);
                break;
            }
            case "line":
            {
                Area(ui.Canvas, new SKRect(x, y, x + w, y + h), measure?.History, Col("Color", new SKColor(0x4C, 0x9A, 0xFF)), F("LineWidth", 1.6f));
                break;
            }
            case "arc":
            {
                var radius = F("Radius", Math.Min(w, h) / 2);
                var cx = F("W") > 0 ? x + w / 2 : x;
                var cy = F("H") > 0 ? y + h / 2 : y;
                ui.Arc(cx, cy, radius, (float)(measure?.Percent ?? 0), Col("Color", new SKColor(0x4C, 0x9A, 0xFF)), F("Thickness", 4), Col("Background", SKColors.White.WithAlpha(28)));
                break;
            }
            case "image":
            {
                var image = LoadImage(S("Path"));
                if (image != null)
                    ui.Canvas.DrawImage(image, new SKRect(x, y, x + (w > 0 ? w : image.Width), y + (h > 0 ? h : image.Height)), new SKSamplingOptions(SKFilterMode.Linear));
                break;
            }
        }
    }

    /// <summary>Replaces [MeasureName] and [MeasureName:field] in a text meter's text.</summary>
    private static string Substitute(string text, Skin skin)
    {
        if (text.IndexOf('[') < 0) return text;
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '[' && text.IndexOf(']', i + 1) is var end && end > i)
            {
                var token = text[(i + 1)..end];
                var colon = token.IndexOf(':');
                var name = colon < 0 ? token : token[..colon];
                var field = colon < 0 ? "" : token[(colon + 1)..];
                if (skin.Measure(name) is { } m) { sb.Append(m.Field(field)); i = end; continue; }
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    private static void Area(SKCanvas canvas, SKRect r, IReadOnlyList<float>? values, SKColor color, float lineWidth)
    {
        if (values is not { Count: >= 2 }) return;
        var n = values.Count;
        float X(int i) => r.Left + r.Width * i / (n - 1);
        float Y(float v) => r.Bottom - Math.Clamp(v, 0, 1) * r.Height;
        using var line = new SKPath();
        line.MoveTo(X(0), Y(values[0]));
        for (var i = 1; i < n; i++) line.LineTo(X(i), Y(values[i]));
        using var area = new SKPath();
        area.AddPath(line);
        area.LineTo(X(n - 1), r.Bottom);
        area.LineTo(X(0), r.Bottom);
        area.Close();
        using (var fill = new SKPaint
               {
                   IsAntialias = true,
                   Shader = SKShader.CreateLinearGradient(new SKPoint(r.Left, r.Top), new SKPoint(r.Left, r.Bottom),
                       [color.WithAlpha(96), color.WithAlpha(8)], SKShaderTileMode.Clamp),
               })
            canvas.DrawPath(area, fill);
        using (var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = lineWidth, Color = color, StrokeJoin = SKStrokeJoin.Round, StrokeCap = SKStrokeCap.Round })
            canvas.DrawPath(line, stroke);
    }

    private static Theme.Weight Weight(string w) => w.ToLowerInvariant() switch
    {
        "bold" => Theme.Weight.Bold,
        "semibold" or "medium" => Theme.Weight.SemiBold,
        _ => Theme.Weight.Regular,
    };

    private static SKImage? LoadImage(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (ImageCache.TryGetValue(path, out var cached)) return cached;
        SKImage? image = null;
        try { if (File.Exists(path)) using (var data = SKData.Create(path)) image = SKImage.FromEncodedData(data); }
        catch { image = null; }
        ImageCache[path] = image;
        return image;
    }
}

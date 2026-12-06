using System.Globalization;
using System.Text;
using SkiaSharp;

namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// One classic skin meter: String, Image, Bar, Line, Histogram, Roundline, Rotator, Shape, Button or
/// Bitmap. <see cref="Layout"/> works out its box (X/Y may be relative to the meter before it) and
/// <see cref="Draw"/> paints it. Angles are radians with 0 at three o'clock, as in the classic format.
/// </summary>
internal sealed class RmMeter(RmSkin skin, string name, string kind)
{
    public readonly string Name = name;
    public readonly string Kind = kind;
    /// <summary>The box, top-left and size, in skin coordinates.</summary>
    public float X, Y, W, H;
    /// <summary>The X/Y the skin gave (a centred string's X is its middle).</summary>
    public float AX, AY;
    /// <summary>Set by !ShowMeter / !HideMeter; otherwise the Hidden option decides.</summary>
    public bool? HiddenSet;
    public bool Hidden;
    public float EffW => Hidden ? 0 : W;
    public float EffH => Hidden ? 0 : H;

    private readonly RmSkin _s = skin;
    private float _padL, _padT, _padR, _padB;
    private int _lastTick = -1;
    private readonly List<double>[] _history = [[], [], [], [], [], [], [], []];

    // String layout, kept from Layout for Draw.
    private SKFont? _font;
    private readonly Dictionary<int, SKFont> _fallbacks = [];
    private List<string> _lines = [];
    private float _lineH, _ascent, _lead, _trail;
    private char _h = 'L', _v = 'T';
    private SKColor _color, _effectColor;
    private string _effect = "";
    private float _gradAngle;
    private List<(SKColor Color, float Offset)>? _grad;
    private SKImage? _image;
    private SKRect? _crop;
    private List<ShapeItem> _shapes = [];

    private string Opt(string key, string fallback = "") => _s.Opt(Name, key, fallback);
    private double Num(string key, double fallback) => _s.Num(Name, key, fallback);
    private bool Has(string key) => _s.Has(Name, key);
    private RmMeasure? MeasureOf(string key = "MeasureName") => Opt(key) is { Length: > 0 } n ? _s.Measure(n) : null;

    // ───────────────────────────── layout ─────────────────────────────

    public void Layout(RmMeter? prev)
    {
        Hidden = HiddenSet ?? Num("Hidden", 0) != 0;
        var (x, rx) = _s.Pos(Name, "X");
        var (y, ry) = _s.Pos(Name, "Y");
        AX = (float)(rx switch { 'r' => (prev?.AX ?? 0) + x, 'R' => (prev?.AX ?? 0) + (prev?.EffW ?? 0) + x, _ => x });
        AY = (float)(ry switch { 'r' => (prev?.AY ?? 0) + y, 'R' => (prev?.AY ?? 0) + (prev?.EffH ?? 0) + y, _ => y });

        var pad = RmSkin.SplitTop(Opt("Padding"), ',');
        float P(int i) => i < pad.Count ? (float)RmSkin.Eval(pad[i], 0) : 0;
        (_padL, _padT, _padR, _padB) = (P(0), P(1), P(2), P(3));

        float? wOpt = Has("W") ? (float)Num("W", 0) : null;
        float? hOpt = Has("H") ? (float)Num("H", 0) : null;
        if (wOpt <= 0) wOpt = null;
        if (hOpt <= 0) hOpt = null;

        if (_s.Tick != _lastTick)
        {
            _lastTick = _s.Tick;
            if (Kind is "line" or "histogram") Sample(wOpt ?? 100);
        }

        float w = wOpt ?? 0, h = hOpt ?? 0;
        switch (Kind)
        {
            case "string":
                LayoutString(wOpt, hOpt, out w, out h);
                break;
            case "image":
            case "rotator":
            case "button":
            case "bitmap":
            {
                _image = RmImages.Get(ImagePath(), _s.Hub);
                _crop = Kind == "image" ? Crop() : null;
                var iw = _crop?.Width ?? _image?.Width ?? 0;
                var ih = _crop?.Height ?? _image?.Height ?? 0;
                if (Kind == "button" && _image != null) { if (_image.Width > _image.Height) iw /= 3f; else ih /= 3f; }
                if (Kind == "bitmap" && _image != null) BitmapFrame(out iw, out ih);
                if (Kind == "bitmap" && Num("BitmapExtend", 0) != 0) iw = (iw + (float)Num("BitmapSeparation", 0)) * Digits().Length;
                if (wOpt == null && hOpt == null) { w = iw; h = ih; }
                else if (wOpt == null) w = Kind == "image" && ih > 0 ? iw * h / ih : iw;
                else if (hOpt == null) h = Kind == "image" && iw > 0 ? ih * w / iw : ih;
                break;
            }
            case "bar":
                if (wOpt == null || hOpt == null)
                {
                    var img = RmImages.Get(_s.ResolvePath(Opt("BarImage")), _s.Hub);
                    if (img != null) { w = wOpt ?? img.Width; h = hOpt ?? img.Height; }
                }
                break;
            case "roundline":
                if (wOpt == null || hOpt == null)
                {
                    var r = (float)Math.Max(Num("LineLength", 20), Num("LineStart", 0)) * 2;
                    w = wOpt ?? r;
                    h = hOpt ?? r;
                }
                break;
            case "shape":
            {
                _shapes = Shapes();
                var bounds = SKRect.Empty;
                foreach (var s in _shapes)
                {
                    var b = s.Path.Bounds;
                    b.Inflate(s.StrokeWidth / 2, s.StrokeWidth / 2);
                    bounds = bounds.IsEmpty ? b : SKRect.Union(bounds, b);
                }
                w = wOpt ?? Math.Max(0, bounds.Right);
                h = hOpt ?? Math.Max(0, bounds.Bottom);
                break;
            }
        }
        W = w + _padL + _padR;
        H = h + _padT + _padB;
        X = AX;
        Y = AY;
        if (Kind == "string")
        {
            X -= _h switch { 'C' => W / 2, 'R' => W, _ => 0 };
            Y -= _v switch { 'C' => H / 2, 'B' => H, _ => 0 };
        }
    }

    private void Sample(float width)
    {
        var count = Math.Clamp((int)width, 2, 2000);
        for (var n = 0; n < _history.Length; n++)
        {
            var m = MeasureOf(n == 0 ? "MeasureName" : "MeasureName" + (n + 1));
            if (m == null) { _history[n].Clear(); continue; }
            _history[n].Add(m.Value);
            if (_history[n].Count > count) _history[n].RemoveRange(0, _history[n].Count - count);
        }
    }

    // ───────────────────────────── string ─────────────────────────────

    private string BuildText()
    {
        var measures = new List<RmMeasure?>();
        for (var n = 1; n < 40; n++)
        {
            var key = n == 1 ? "MeasureName" : "MeasureName" + n;
            if (!Has(key)) { if (n > 1) break; continue; }
            measures.Add(MeasureOf(key));
        }
        var decimals = (int)Num("NumOfDecimals", -1);
        var auto = Opt("AutoScale", "0");
        var scale = Num("Scale", 1);
        var percentual = Num("Percentual", 0) != 0;
        var values = measures.Select(m => m?.Text(decimals, auto, scale, percentual) ?? "").ToList();
        var text = Has("Text") ? Opt("Text") : values.Count > 0 ? "%1" : "";
        for (var i = values.Count; i >= 1; i--) text = text.Replace("%" + i, values[i - 1]);
        return Opt("Prefix") + text + Opt("Postfix");
    }

    private void LayoutString(float? wOpt, float? hOpt, out float w, out float h)
    {
        var text = BuildText().Replace("\r", "");
        var face = Opt("FontFace", "Arial");
        var size = Num("FontSize", 10);
        var style = Opt("StringStyle", "Normal").ToLowerInvariant();
        var weight = style.Contains("bold") ? 700 : 400;
        var italic = style.Contains("italic");
        if (Num("FontWeight", 0) is var fw && fw > 0) weight = (int)fw;
        var caseMode = Opt("StringCase", "None");
        _color = _s.Color(Name, "FontColor", SKColors.Black);
        _effect = Opt("StringEffect", "None").ToLowerInvariant();
        _effectColor = _s.Color(Name, "FontEffectColor", SKColors.Black);
        _lead = _trail = 0;
        _grad = null;

        // InlineSettings that apply to the whole text (no InlinePattern, or .*).
        for (var n = 1; n < 30; n++)
        {
            var suffix = n == 1 ? "" : n.ToString(CultureInfo.InvariantCulture);
            if (!Has("InlineSetting" + suffix)) { if (n > 1) break; continue; }
            var pattern = Opt("InlinePattern" + suffix, ".*");
            if (pattern is not (".*" or "" or "(?s).*")) continue;
            var parts = Opt("InlineSetting" + suffix).Split('|', StringSplitOptions.TrimEntries);
            string A(int i) => i < parts.Length ? parts[i] : "";
            switch (A(0).ToLowerInvariant())
            {
                case "characterspacing": _lead = (float)RmSkin.Eval(A(1), 0); _trail = (float)RmSkin.Eval(A(2), 0); break;
                case "color": _color = RmSkin.ParseColor(A(1), _color); break;
                case "face": face = A(1); break;
                case "size": size = RmSkin.Eval(A(1), size); break;
                case "weight": weight = (int)RmSkin.Eval(A(1), weight); break;
                case "italic": italic = true; break;
                case "case": caseMode = A(1); break;
                case "gradientcolor":
                    _gradAngle = (float)RmSkin.Eval(A(1), 0);
                    _grad = [];
                    foreach (var stop in parts.Skip(2))
                    {
                        var cs = stop.Split(';', StringSplitOptions.TrimEntries);
                        if (cs.Length >= 2) _grad.Add((RmSkin.ParseColor(cs[0], SKColors.White), (float)Math.Clamp(RmSkin.Eval(cs[1], 0), 0, 1)));
                    }
                    if (_grad.Count < 2) _grad = null;
                    break;
            }
        }
        text = caseMode.ToLowerInvariant() switch
        {
            "upper" => text.ToUpper(),
            "lower" => text.ToLower(),
            "proper" => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(text.ToLower()),
            _ => text,
        };

        var align = Opt("StringAlign", "Left").ToLowerInvariant();
        string rest;
        if (align.StartsWith("center")) { _h = 'C'; rest = align[6..]; }
        else if (align.StartsWith("right")) { _h = 'R'; rest = align[5..]; }
        else { _h = 'L'; rest = align.StartsWith("left") ? align[4..] : ""; }
        _v = rest switch { "center" => 'C', "bottom" => 'B', _ => 'T' };

        var typeface = SkinFonts.Find(face, weight, italic, _s.FontFolders)
                       ?? SKFontManager.Default.MatchFamily("Arial", new SKFontStyle(weight, 5, italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright))
                       ?? SKTypeface.Default;
        var px = (float)Math.Max(1, size) * 4f / 3f; // FontSize is in points
        if (_font == null || _font.Typeface != typeface || Math.Abs(_font.Size - px) > 0.01f)
        {
            _font?.Dispose();
            foreach (var f in _fallbacks.Values) f.Dispose();
            _fallbacks.Clear();
            _font = new SKFont(typeface, px) { Edging = SKFontEdging.Antialias, Subpixel = true };
            if (weight >= 600 && typeface.FontStyle.Weight < 600) _font.Embolden = true;
            if (italic && typeface.FontStyle.Slant == SKFontStyleSlant.Upright) _font.SkewX = -0.22f;
        }
        var metrics = _font.Metrics;
        _ascent = -metrics.Ascent;
        _lineH = -metrics.Ascent + metrics.Descent + metrics.Leading;

        var lines = text.Split('\n').ToList();
        var clip = (int)Num("ClipString", 0);
        var clipW = wOpt ?? (Has("ClipStringW") ? (float)Num("ClipStringW", 0) : 0);
        if (clip == 2 && clipW > 0) lines = Wrap(lines, clipW);
        if (clip == 2 && (hOpt ?? (Has("ClipStringH") ? (float)Num("ClipStringH", 0) : 0)) is var clipH && clipH > 0 && lines.Count * _lineH > clipH)
        {
            var keep = Math.Max(1, (int)(clipH / _lineH));
            lines = lines.Take(keep).ToList();
            lines[^1] = Ellipsize(lines[^1] + "…", clipW);
        }
        if (clip >= 1 && clipW > 0) lines = lines.Select(l => Ellipsize(l, clipW)).ToList();
        _lines = lines;

        var textW = lines.Count == 0 ? 0 : lines.Max(Measure);
        w = wOpt ?? (float)Math.Ceiling(textW);
        h = hOpt ?? (float)Math.Ceiling(lines.Count * _lineH);
    }

    private float Measure(string line)
    {
        var font = FontFor(line);
        return _lead != 0 || _trail != 0 ? SkinFonts.SpacedWidth(line, font, _lead, _trail) : font.MeasureText(line);
    }

    private string Ellipsize(string line, float max)
    {
        if (Measure(line) <= max) return line;
        var s = line.TrimEnd('…');
        while (s.Length > 0 && Measure(s + "…") > max) s = s[..^1];
        return s + "…";
    }

    private List<string> Wrap(List<string> lines, float max)
    {
        var result = new List<string>();
        foreach (var line in lines)
        {
            var current = "";
            foreach (var word in line.Split(' '))
            {
                var tryLine = current.Length == 0 ? word : current + " " + word;
                if (current.Length > 0 && Measure(tryLine) > max)
                {
                    result.Add(current);
                    current = word;
                }
                else current = tryLine;
            }
            result.Add(current);
        }
        return result;
    }

    /// <summary>The skin's font, or one Windows picks for a character it doesn't have (emoji, other scripts).</summary>
    private SKFont FontFor(string line)
    {
        var font = _font!;
        foreach (var rune in line.EnumerateRunes())
        {
            if (rune.Value < 0x20 || Rune.IsWhiteSpace(rune)) continue;
            if (font.Typeface.GetGlyph(rune.Value) != 0) continue;
            if (!_fallbacks.TryGetValue(rune.Value, out var fallback))
            {
                var tf = SKFontManager.Default.MatchCharacter(font.Typeface.FamilyName, font.Typeface.FontStyle, null, rune.Value);
                fallback = tf == null ? font : new SKFont(tf, font.Size) { Edging = SKFontEdging.Antialias, Subpixel = true };
                _fallbacks[rune.Value] = fallback;
            }
            return fallback;
        }
        return font;
    }

    private void DrawString(SKCanvas canvas)
    {
        if (_font == null || _lines.Count == 0) return;
        var inner = Inner();
        var textH = _lines.Count * _lineH;
        var top = inner.Top + _v switch { 'C' => (inner.Height - textH) / 2, 'B' => inner.Height - textH, _ => 0 };
        var align = _h switch { 'C' => SKTextAlign.Center, 'R' => SKTextAlign.Right, _ => SKTextAlign.Left };
        var x = _h switch { 'C' => inner.MidX, 'R' => inner.Right, _ => inner.Left };
        var angle = Num("Angle", 0);
        if (angle != 0)
        {
            canvas.Save();
            canvas.RotateRadians((float)angle, AX, AY);
        }
        using var paint = new SKPaint { IsAntialias = true };
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            if (line.Length == 0) continue;
            var baseline = top + _ascent + i * _lineH;
            var font = FontFor(line);
            if (_effect == "shadow")
            {
                paint.Color = _effectColor;
                Line(line, x + 1, baseline + 1, font);
            }
            else if (_effect == "border")
            {
                paint.Color = _effectColor;
                Line(line, x - 1, baseline, font);
                Line(line, x + 1, baseline, font);
                Line(line, x, baseline - 1, font);
                Line(line, x, baseline + 1, font);
            }
            paint.Color = _color;
            if (_grad != null)
            {
                // GradientColor spans the text itself (0° = left to right).
                var lw = Measure(line);
                var left = _h switch { 'C' => x - lw / 2, 'R' => x - lw, _ => x };
                var box = new SKRect(left, baseline - _ascent, left + lw, baseline - _ascent + _lineH);
                var rad = _gradAngle * Math.PI / 180;
                var dx = (float)Math.Cos(rad) * box.Width / 2;
                var dy = (float)Math.Sin(rad) * box.Height / 2;
                paint.Color = SKColors.White;
                paint.Shader = SKShader.CreateLinearGradient(new SKPoint(box.MidX - dx, box.MidY - dy), new SKPoint(box.MidX + dx, box.MidY + dy),
                    _grad.Select(g => g.Color).ToArray(), _grad.Select(g => g.Offset).ToArray(), SKShaderTileMode.Clamp);
            }
            Line(line, x, baseline, font);
            paint.Shader?.Dispose();
            paint.Shader = null;
        }
        if (angle != 0) canvas.Restore();

        void Line(string text, float lx, float by, SKFont font)
        {
            if (_lead != 0 || _trail != 0) SkinFonts.DrawSpaced(canvas, text, lx, by, font, _lead, _trail, paint, align);
            else canvas.DrawText(text, lx, by, align, font, paint);
        }
    }

    // ───────────────────────────── images ─────────────────────────────

    private string ImagePath()
    {
        var key = Kind switch { "button" => "ButtonImage", "bitmap" => "BitmapImage", _ => "ImageName" };
        var name = Opt(key);
        if (name.Length == 0 && Kind is "image" && MeasureOf() is { } m) name = m.Text();
        name = name.Trim().Trim('"');
        if (name.Length == 0) return "";
        if (name.StartsWith(RmImages.CoverPrefix, StringComparison.OrdinalIgnoreCase)) return name;
        var folder = Opt("ImagePath", Opt("Path"));
        if (folder.Length > 0 && !Path.IsPathRooted(name)) name = Path.Combine(folder, name);
        if (Path.GetExtension(name).Length == 0) name += ".png";
        return _s.ResolvePath(name);
    }

    private SKRect? Crop()
    {
        var p = RmSkin.SplitTop(Opt("ImageCrop"), ',');
        if (p.Count < 4 || _image == null) return null;
        float F(int i) => (float)RmSkin.Eval(p[i], 0);
        var (x, y, w, h) = (F(0), F(1), F(2), F(3));
        var origin = p.Count > 4 ? (int)F(4) : 1;
        if (origin is 2 or 3) x += _image.Width;
        if (origin is 3 or 4) y += _image.Height;
        if (origin == 5) { x += _image.Width / 2f; y += _image.Height / 2f; }
        return new SKRect(x, y, x + w, y + h);
    }

    private SKPaint ImagePaint()
    {
        var paint = new SKPaint { IsAntialias = true, Color = SKColors.White.WithAlpha((byte)Math.Clamp(Num("ImageAlpha", 255), 0, 255)) };
        var tint = _s.Color(Name, "ImageTint", SKColors.White);
        var grey = Num("Greyscale", 0) != 0;
        if (tint != SKColors.White || grey)
        {
            float r = tint.Red / 255f, g = tint.Green / 255f, b = tint.Blue / 255f, a = tint.Alpha / 255f;
            var m = grey
                ? new[] { 0.299f * r, 0.587f * r, 0.114f * r, 0, 0, 0.299f * g, 0.587f * g, 0.114f * g, 0, 0, 0.299f * b, 0.587f * b, 0.114f * b, 0, 0, 0, 0, 0, a, 0 }
                : new[] { r, 0, 0, 0, 0, 0, g, 0, 0, 0, 0, 0, b, 0, 0, 0, 0, 0, a, 0 };
            paint.ColorFilter = SKColorFilter.CreateColorMatrix(m);
        }
        return paint;
    }

    private static readonly SKSamplingOptions Smooth = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private void DrawImage(SKCanvas canvas)
    {
        if (_image == null) return;
        var dest = Inner();
        if (dest.Width <= 0 || dest.Height <= 0) return;
        var src = _crop ?? new SKRect(0, 0, _image.Width, _image.Height);
        using var paint = ImagePaint();
        canvas.Save();
        // Radius (HaloBar): rounded corners, e.g. for album art.
        var radius = (float)Num("Radius", 0);
        if (radius > 0) canvas.ClipRoundRect(new SKRoundRect(dest, radius), SKClipOperation.Intersect, true);
        else canvas.ClipRect(dest);
        var rotate = Num("ImageRotate", 0);
        if (rotate != 0) canvas.RotateDegrees((float)rotate, dest.MidX, dest.MidY);
        var flip = Opt("ImageFlip", "None").ToLowerInvariant();
        if (flip is "horizontal" or "both") canvas.Scale(-1, 1, dest.MidX, dest.MidY);
        if (flip is "vertical" or "both") canvas.Scale(1, -1, dest.MidX, dest.MidY);
        if (Num("Tile", 0) != 0)
        {
            using var shader = _image.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, Smooth, SKMatrix.CreateTranslation(dest.Left, dest.Top));
            paint.Shader = shader;
            canvas.DrawRect(dest, paint);
        }
        else
        {
            switch ((int)Num("PreserveAspectRatio", 0))
            {
                case 1:
                {
                    var k = Math.Min(dest.Width / src.Width, dest.Height / src.Height);
                    var w = src.Width * k;
                    var h = src.Height * k;
                    dest = new SKRect(dest.MidX - w / 2, dest.MidY - h / 2, dest.MidX + w / 2, dest.MidY + h / 2);
                    break;
                }
                case 2:
                {
                    var k = Math.Max(dest.Width / src.Width, dest.Height / src.Height);
                    var w = dest.Width / k;
                    var h = dest.Height / k;
                    src = new SKRect(src.MidX - w / 2, src.MidY - h / 2, src.MidX + w / 2, src.MidY + h / 2);
                    break;
                }
            }
            canvas.DrawImage(_image, src, dest, Smooth, paint);
        }
        canvas.Restore();
    }

    // ───────────────────────────── value meters ─────────────────────────────

    /// <summary>The measure's position from 0 to 1 (ValueRemainder wraps it, e.g. 43200 for an hour hand).</summary>
    private double Fraction(RmMeasure? m)
    {
        if (m == null) return 0;
        var rem = Num("ValueRemainder", 0);
        if (rem > 0) return ((m.Value % rem) + rem) % rem / rem;
        return m.Percent;
    }

    private void DrawBar(SKCanvas canvas)
    {
        var r = Inner();
        var p = (float)Fraction(MeasureOf());
        var vertical = !Opt("BarOrientation", "Vertical").StartsWith("h", StringComparison.OrdinalIgnoreCase);
        var flip = Num("Flip", 0) != 0;
        SKRect fill;
        if (vertical) fill = flip ? new SKRect(r.Left, r.Top, r.Right, r.Top + r.Height * p) : new SKRect(r.Left, r.Bottom - r.Height * p, r.Right, r.Bottom);
        else fill = flip ? new SKRect(r.Right - r.Width * p, r.Top, r.Right, r.Bottom) : new SKRect(r.Left, r.Top, r.Left + r.Width * p, r.Bottom);
        if (fill.Width <= 0 || fill.Height <= 0) return;
        var image = RmImages.Get(_s.ResolvePath(Opt("BarImage")), _s.Hub);
        if (image != null)
        {
            canvas.Save();
            canvas.ClipRect(fill);
            using var paint = ImagePaint();
            canvas.DrawImage(image, new SKRect(0, 0, image.Width, image.Height), r, Smooth, paint);
            canvas.Restore();
            return;
        }
        using var bar = new SKPaint { IsAntialias = true, Color = _s.Color(Name, "BarColor", new SKColor(0, 255, 0)) };
        canvas.DrawRect(fill, bar);
    }

    private void DrawLine(SKCanvas canvas)
    {
        var r = Inner();
        if (r.Width <= 1 || r.Height <= 0) return;
        if (Num("HorizontalLines", 0) != 0)
        {
            using var grid = new SKPaint { Color = _s.Color(Name, "HorizontalLineColor", SKColors.Black), StrokeWidth = 1 };
            for (var i = 1; i < 4; i++) canvas.DrawLine(r.Left, r.Top + r.Height * i / 4, r.Right, r.Top + r.Height * i / 4, grid);
        }
        var lines = Math.Clamp((int)Num("LineCount", 1), 1, _history.Length);
        var auto = Num("AutoScale", 0) != 0;
        var top = auto ? _history.Take(lines).SelectMany(h => h).DefaultIfEmpty(1).Max() : 0;
        var fromLeft = Opt("GraphStart", "Right").Equals("Left", StringComparison.OrdinalIgnoreCase);
        var flip = Num("Flip", 0) != 0;
        using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)Num("LineWidth", 1), StrokeJoin = SKStrokeJoin.Round };
        for (var n = 0; n < lines; n++)
        {
            var hist = _history[n];
            var m = MeasureOf(n == 0 ? "MeasureName" : "MeasureName" + (n + 1));
            if (hist.Count < 2 || m == null) continue;
            var scale = Num(n == 0 ? "Scale" : "Scale" + (n + 1), 1);
            paint.Color = _s.Color(Name, n == 0 ? "LineColor" : "LineColor" + (n + 1), SKColors.White);
            using var path = new SKPath();
            for (var i = 0; i < hist.Count; i++)
            {
                var v = auto ? (top > 0 ? hist[i] / top : 0) : (m.Max - m.Min == 0 ? 0 : (hist[i] * scale - m.Min) / (m.Max - m.Min));
                v = Math.Clamp(v, 0, 1);
                var age = hist.Count - 1 - i;
                var px = fromLeft ? r.Left + age : r.Right - 1 - age;
                var py = flip ? r.Top + (float)v * r.Height : r.Bottom - (float)v * r.Height;
                if (i == 0) path.MoveTo(px, py); else path.LineTo(px, py);
            }
            canvas.DrawPath(path, paint);
        }
    }

    private void DrawHistogram(SKCanvas canvas)
    {
        var r = Inner();
        var auto = Num("AutoScale", 0) != 0;
        var fromLeft = Opt("GraphStart", "Right").Equals("Left", StringComparison.OrdinalIgnoreCase);
        var flip = Num("Flip", 0) != 0;
        var colors = new[] { _s.Color(Name, "PrimaryColor", new SKColor(0, 255, 0)), _s.Color(Name, "SecondaryColor", new SKColor(255, 0, 0)) };
        using var paint = new SKPaint { IsAntialias = false, StrokeWidth = 1 };
        for (var n = 0; n < 2; n++)
        {
            var hist = _history[n];
            var m = MeasureOf(n == 0 ? "MeasureName" : "MeasureName2");
            if (hist.Count == 0 || m == null) continue;
            var top = auto ? hist.DefaultIfEmpty(1).Max() : 0;
            paint.Color = colors[n];
            for (var i = 0; i < hist.Count; i++)
            {
                var v = Math.Clamp(auto ? (top > 0 ? hist[i] / top : 0) : (m.Max - m.Min == 0 ? 0 : (hist[i] - m.Min) / (m.Max - m.Min)), 0, 1);
                var age = hist.Count - 1 - i;
                var px = (fromLeft ? r.Left + age : r.Right - 1 - age) + 0.5f;
                var len = (float)v * r.Height;
                if (flip) canvas.DrawLine(px, r.Top, px, r.Top + len, paint);
                else canvas.DrawLine(px, r.Bottom, px, r.Bottom - len, paint);
            }
        }
    }

    private void DrawRoundline(SKCanvas canvas)
    {
        var r = Inner();
        var p = Fraction(MeasureOf());
        var cx = r.MidX;
        var cy = r.MidY;
        var start = Num("StartAngle", 0);
        var rotation = Num("RotationAngle", Math.PI * 2);
        var lineStart = Num("LineStart", 0);
        var lineLength = Num("LineLength", 20);
        if (Num("ControlStart", 0) != 0) lineStart += Num("LineStartShift", 0) * p;
        if (Num("ControlLength", 0) != 0) lineLength += Num("LineLengthShift", 0) * p;
        var controlAngle = Num("ControlAngle", 1) != 0;
        var sweep = controlAngle ? rotation * p : rotation;
        using var paint = new SKPaint { IsAntialias = true, Color = _s.Color(Name, "LineColor", SKColors.Black) };
        if (Num("Solid", 0) != 0)
        {
            if (Math.Abs(sweep) < 1e-6) return;
            var outer = new SKRect(cx - (float)lineLength, cy - (float)lineLength, cx + (float)lineLength, cy + (float)lineLength);
            var inner = new SKRect(cx - (float)lineStart, cy - (float)lineStart, cx + (float)lineStart, cy + (float)lineStart);
            var a0 = (float)(start * 180 / Math.PI);
            var a1 = (float)(sweep * 180 / Math.PI);
            using var path = new SKPath();
            if (Math.Abs(a1) >= 359.99f)
            {
                path.AddOval(outer);
                if (lineStart > 0) path.AddOval(inner, SKPathDirection.CounterClockwise);
                path.FillType = SKPathFillType.EvenOdd;
            }
            else
            {
                path.ArcTo(outer, a0, a1, true);
                if (lineStart > 0) path.ArcTo(inner, a0 + a1, -a1, false);
                else path.LineTo(cx, cy);
                path.Close();
            }
            canvas.DrawPath(path, paint);
        }
        else
        {
            var angle = start + sweep;
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = (float)Num("LineWidth", 1);
            var cos = (float)Math.Cos(angle);
            var sin = (float)Math.Sin(angle);
            canvas.DrawLine(cx + cos * (float)lineStart, cy + sin * (float)lineStart, cx + cos * (float)lineLength, cy + sin * (float)lineLength, paint);
        }
    }

    private void DrawRotator(SKCanvas canvas)
    {
        if (_image == null) return;
        var r = Inner();
        var p = Fraction(MeasureOf());
        var angle = Num("StartAngle", 0) + Num("RotationAngle", Math.PI * 2) * p;
        var ox = (float)Num("OffsetX", 0);
        var oy = (float)Num("OffsetY", 0);
        using var paint = ImagePaint();
        canvas.Save();
        canvas.Translate(r.MidX, r.MidY);
        canvas.RotateRadians((float)angle);
        canvas.DrawImage(_image, new SKRect(0, 0, _image.Width, _image.Height), new SKRect(-ox, -oy, -ox + _image.Width, -oy + _image.Height), Smooth, paint);
        canvas.Restore();
    }

    private void DrawButton(SKCanvas canvas)
    {
        if (_image == null) return;
        var horizontal = _image.Width > _image.Height;
        var fw = horizontal ? _image.Width / 3f : _image.Width;
        var fh = horizontal ? _image.Height : _image.Height / 3f;
        var frame = _s.Hovering(this) ? 2 : 0;
        var src = horizontal ? new SKRect(fw * frame, 0, fw * (frame + 1), fh) : new SKRect(0, fh * frame, fw, fh * (frame + 1));
        using var paint = ImagePaint();
        canvas.DrawImage(_image, src, Inner(), Smooth, paint);
    }

    private void BitmapFrame(out float fw, out float fh)
    {
        var frames = Math.Max(1, (int)Num("BitmapFrames", 1));
        var horizontal = _image!.Width > _image.Height;
        fw = horizontal ? _image.Width / (float)frames : _image.Width;
        fh = horizontal ? _image.Height : _image.Height / (float)frames;
    }

    private string Digits()
    {
        var v = (long)Math.Round(MeasureOf()?.Value ?? 0);
        var digits = (int)Num("BitmapDigits", 0);
        var s = Math.Abs(v).ToString(CultureInfo.InvariantCulture);
        return digits > 0 ? s.PadLeft(digits, '0')[^Math.Min(digits, Math.Max(digits, s.Length))..] : s;
    }

    private void DrawBitmap(SKCanvas canvas)
    {
        if (_image == null) return;
        var frames = Math.Max(1, (int)Num("BitmapFrames", 1));
        BitmapFrame(out var fw, out var fh);
        var horizontal = _image.Width > _image.Height;
        SKRect Src(int f) => horizontal ? new SKRect(fw * f, 0, fw * (f + 1), fh) : new SKRect(0, fh * f, fw, fh * (f + 1));
        var r = Inner();
        using var paint = ImagePaint();
        if (Num("BitmapExtend", 0) != 0)
        {
            var sep = (float)Num("BitmapSeparation", 0);
            var x = r.Left;
            foreach (var c in Digits())
            {
                var f = Math.Clamp(c - '0', 0, frames - 1);
                canvas.DrawImage(_image, Src(f), new SKRect(x, r.Top, x + fw, r.Top + fh), Smooth, paint);
                x += fw + sep;
            }
            return;
        }
        var m = MeasureOf();
        var zero = Num("BitmapZeroFrame", 0) != 0;
        int frame;
        if (m == null) frame = 0;
        else if (zero) frame = m.Value <= m.Min ? 0 : 1 + (int)Math.Min(frames - 2, Fraction(m) * (frames - 1));
        else frame = (int)Math.Min(frames - 1, Fraction(m) * frames);
        canvas.DrawImage(_image, Src(Math.Max(0, frame)), r, Smooth, paint);
    }

    // ───────────────────────────── shapes ─────────────────────────────

    private sealed class ShapeItem
    {
        public required SKPath Path;
        public SKColor Fill = SKColors.White, Stroke = SKColors.Black;
        public SKShader? FillShader, StrokeShader;
        public float StrokeWidth = 1;
        public SKStrokeCap Cap = SKStrokeCap.Butt;
        public SKStrokeJoin Join = SKStrokeJoin.Miter;
        public float[]? Dashes;
        public bool Line;
    }

    private List<ShapeItem> Shapes()
    {
        foreach (var old in _shapes) { old.Path.Dispose(); old.FillShader?.Dispose(); old.StrokeShader?.Dispose(); }
        var list = new List<ShapeItem>();
        for (var n = 1; n < 200; n++)
        {
            var key = n == 1 ? "Shape" : "Shape" + n;
            if (!Has(key)) { if (n > 2) break; continue; }
            try { if (ParseShape(Opt(key)) is { } item) list.Add(item); }
            catch { /* a shape that doesn't parse is skipped */ }
        }
        return list;
    }

    private ShapeItem? ParseShape(string def)
    {
        var segments = def.Split('|').Select(s => s.Trim()).ToList();
        if (segments.Count == 0 || segments[0].Length == 0) return null;
        // Extend pulls modifiers from other options.
        for (var i = 1; i < segments.Count; i++)
        {
            if (!segments[i].StartsWith("Extend", StringComparison.OrdinalIgnoreCase)) continue;
            var names = segments[i][6..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            segments.RemoveAt(i);
            foreach (var extra in names) segments.InsertRange(i, Opt(extra).Split('|').Select(s => s.Trim()));
        }
        var (type, args) = Word(segments[0]);
        var p = RmSkin.SplitTop(args, ',').Select(a => (float)RmSkin.Eval(a, 0)).ToList();
        float A(int i, float d = 0) => i < p.Count ? p[i] : d;
        var path = new SKPath();
        var item = new ShapeItem { Path = path };
        switch (type.ToLowerInvariant())
        {
            case "rectangle":
                path.AddRoundRect(new SKRect(A(0), A(1), A(0) + A(2), A(1) + A(3)), A(4), p.Count > 5 ? A(5) : A(4));
                break;
            case "ellipse":
                path.AddOval(new SKRect(A(0) - A(2), A(1) - (p.Count > 3 ? A(3) : A(2)), A(0) + A(2), A(1) + (p.Count > 3 ? A(3) : A(2))));
                break;
            case "line":
                path.MoveTo(A(0), A(1));
                path.LineTo(A(2), A(3));
                item.Line = true;
                break;
            case "arc":
            {
                path.MoveTo(A(0), A(1));
                ArcTo(path, A(0), A(1), A(2), A(3), A(4, 180), A(5), A(6));
                item.Line = p.Count <= 7 || A(7, 1) != 0;
                break;
            }
            case "curve":
                path.MoveTo(A(0), A(1));
                if (p.Count >= 8) path.CubicTo(A(4), A(5), A(6), A(7), A(2), A(3));
                else path.QuadTo(A(4), A(5), A(2), A(3));
                item.Line = true;
                break;
            case "path":
                // An open path (no ClosePath) is a line: stroked, not filled.
                item.Line = !BuildPath(path, Opt(args.Trim()));
                break;
            default:
                path.Dispose();
                return null;
        }

        var transform = SKMatrix.Identity;
        foreach (var segment in segments.Skip(1))
        {
            var (mod, rest) = Word(segment);
            var a = RmSkin.SplitTop(rest, ',');
            float M(int i, float d = 0) => i < a.Count ? (float)RmSkin.Eval(a[i], d) : d;
            switch (mod.ToLowerInvariant())
            {
                case "fill":
                {
                    var (what, value) = Word(rest);
                    if (what.Equals("Color", StringComparison.OrdinalIgnoreCase)) item.Fill = RmSkin.ParseColor(value, item.Fill);
                    else if (what.EndsWith("Gradient", StringComparison.OrdinalIgnoreCase)) item.FillShader = Gradient(what, Opt(value.Trim()), path.Bounds);
                    break;
                }
                case "stroke":
                {
                    var (what, value) = Word(rest);
                    if (what.Equals("Color", StringComparison.OrdinalIgnoreCase)) item.Stroke = RmSkin.ParseColor(value, item.Stroke);
                    else if (what.EndsWith("Gradient", StringComparison.OrdinalIgnoreCase)) item.StrokeShader = Gradient(what, Opt(value.Trim()), path.Bounds);
                    break;
                }
                case "strokewidth": item.StrokeWidth = M(0, 1); break;
                case "strokestartcap": case "strokeendcap":
                    item.Cap = rest.Trim().ToLowerInvariant() switch { "round" => SKStrokeCap.Round, "square" => SKStrokeCap.Square, _ => SKStrokeCap.Butt };
                    break;
                case "strokelinejoin":
                    item.Join = rest.Trim().ToLowerInvariant() switch { "round" => SKStrokeJoin.Round, "bevel" => SKStrokeJoin.Bevel, _ => SKStrokeJoin.Miter };
                    break;
                case "strokedashes": item.Dashes = a.Select(v => (float)RmSkin.Eval(v, 1) * Math.Max(1, item.StrokeWidth)).ToArray(); break;
                case "offset": transform = transform.PostConcat(SKMatrix.CreateTranslation(M(0), M(1))); break;
                case "rotate":
                {
                    var b = path.Bounds;
                    var ax = a.Count > 1 ? b.Left + M(1) : b.MidX;
                    var ay = a.Count > 2 ? b.Top + M(2) : b.MidY;
                    transform = transform.PostConcat(SKMatrix.CreateRotationDegrees(M(0), ax, ay));
                    break;
                }
                case "scale":
                {
                    var b = path.Bounds;
                    transform = transform.PostConcat(SKMatrix.CreateScale(M(0, 1), M(1, 1), a.Count > 2 ? b.Left + M(2) : b.MidX, a.Count > 3 ? b.Top + M(3) : b.MidY));
                    break;
                }
                case "skew":
                    transform = transform.PostConcat(SKMatrix.CreateSkew((float)Math.Tan(M(0) * Math.PI / 180), (float)Math.Tan(M(1) * Math.PI / 180)));
                    break;
            }
        }
        if (!transform.IsIdentity) path.Transform(transform);
        return item;
    }

    private static (string Head, string Tail) Word(string s)
    {
        s = s.Trim();
        var space = s.IndexOfAny([' ', '\t']);
        return space < 0 ? (s, "") : (s[..space], s[(space + 1)..].Trim());
    }

    private static void ArcTo(SKPath path, float x0, float y0, float x1, float y1, float degrees, float direction, float size)
    {
        var chord = (float)Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
        // theta must match the sweep the chord was measured at, or the reconstructed radius collapses as
        // the angle nears 360° (start and end converge): a near-full ring (e.g. 100% gauge) would shrink
        // to a tiny loop. Keep it just shy of 360° so sin(theta/2) stays non-zero.
        var theta = Math.Clamp(Math.Abs(degrees), 1, 359.95) * Math.PI / 180;
        var radius = (float)(chord / (2 * Math.Sin(theta / 2)));
        path.ArcTo(radius, radius, 0, size != 0 || Math.Abs(degrees) > 180 ? SKPathArcSize.Large : SKPathArcSize.Small,
            direction != 0 ? SKPathDirection.CounterClockwise : SKPathDirection.Clockwise, x1, y1);
    }

    /// <summary>Builds a Path shape; true when it was closed (ClosePath 1).</summary>
    private static bool BuildPath(SKPath path, string def)
    {
        var parts = def.Split('|').Select(s => s.Trim()).ToList();
        if (parts.Count == 0) return false;
        var closed = false;
        var start = RmSkin.SplitTop(parts[0], ',').Select(v => (float)RmSkin.Eval(v, 0)).ToList();
        float cx = start.ElementAtOrDefault(0), cy = start.ElementAtOrDefault(1);
        path.MoveTo(cx, cy);
        foreach (var part in parts.Skip(1))
        {
            var (cmd, rest) = Word(part);
            var a = RmSkin.SplitTop(rest, ',').Select(v => (float)RmSkin.Eval(v, 0)).ToList();
            float A(int i, float d = 0) => i < a.Count ? a[i] : d;
            switch (cmd.ToLowerInvariant())
            {
                case "lineto": path.LineTo(A(0), A(1)); (cx, cy) = (A(0), A(1)); break;
                case "arcto":
                {
                    if (a.Count >= 4 && A(2) > 0)
                        path.ArcTo(A(2), A(3, A(2)), A(4), A(6) != 0 ? SKPathArcSize.Large : SKPathArcSize.Small, A(5) != 0 ? SKPathDirection.CounterClockwise : SKPathDirection.Clockwise, A(0), A(1));
                    else ArcTo(path, cx, cy, A(0), A(1), 180, A(5), A(6));
                    (cx, cy) = (A(0), A(1));
                    break;
                }
                case "curveto":
                    if (a.Count >= 6) path.CubicTo(A(2), A(3), A(4), A(5), A(0), A(1));
                    else path.QuadTo(A(2), A(3), A(0), A(1));
                    (cx, cy) = (A(0), A(1));
                    break;
                case "closepath":
                    if (A(0, 1) != 0)
                    {
                        path.Close();
                        closed = true;
                    }
                    break;
            }
        }
        return closed;
    }

    /// <summary>LinearGradient: "angle ; color ; offset | color ; offset". RadialGradient: "cx,cy ; ox,oy ; rx,ry ; color ; offset | …".</summary>
    private sealed record GradientDef(SKColor[] Colors, float[] Offsets, string[] Head);

    [ThreadStatic] private static Dictionary<string, GradientDef?>? _gradients;

    /// <summary>A gradient's colours and stops, read once per definition (shapes ask every frame).</summary>
    private static GradientDef? ParseGradient(bool radial, string def)
    {
        var cache = _gradients ??= new Dictionary<string, GradientDef?>(StringComparer.Ordinal);
        var key = (radial ? "R" : "L") + def;
        if (cache.TryGetValue(key, out var hit)) return hit;
        var stops = def.Split('|').Select(s => s.Trim()).ToList();
        var head = stops[0].Split(';').Select(s => s.Trim()).ToList();
        var colors = new List<SKColor>();
        var offsets = new List<float>();
        void Stop(string colour, string offset)
        {
            colors.Add(RmSkin.ParseColor(colour, SKColors.White));
            offsets.Add((float)Math.Clamp(RmSkin.Eval(offset, 0), 0, 1));
        }
        var skip = radial ? 3 : 1;
        if (head.Count >= skip + 2) Stop(head[skip], head[skip + 1]);
        foreach (var s in stops.Skip(1))
        {
            var p = s.Split(';').Select(v => v.Trim()).ToList();
            if (p.Count >= 2) Stop(p[0], p[1]);
        }
        var parsed = colors.Count < 2 ? null : new GradientDef([.. colors], [.. offsets], [.. head]);
        if (cache.Count > 1024) cache.Clear();
        cache[key] = parsed;
        return parsed;
    }

    private static SKShader? Gradient(string kind, string def, SKRect bounds)
    {
        var radial = kind.StartsWith("Radial", StringComparison.OrdinalIgnoreCase);
        if (ParseGradient(radial, def) is not { } g) return null;
        var head = g.Head;
        if (radial)
        {
            var c = RmSkin.SplitTop(head.ElementAtOrDefault(0) ?? "", ',');
            var r = RmSkin.SplitTop(head.ElementAtOrDefault(2) ?? "", ',');
            var center = new SKPoint(bounds.Left + (float)RmSkin.Eval(c.ElementAtOrDefault(0) ?? "", bounds.Width / 2), bounds.Top + (float)RmSkin.Eval(c.ElementAtOrDefault(1) ?? "", bounds.Height / 2));
            var radius = (float)RmSkin.Eval(r.ElementAtOrDefault(0) ?? "", Math.Max(bounds.Width, bounds.Height) / 2);
            return SKShader.CreateRadialGradient(center, Math.Max(1, radius), g.Colors, g.Offsets, SKShaderTileMode.Clamp);
        }
        var angle = RmSkin.Eval(head[0], 0) * Math.PI / 180;
        var dx = (float)Math.Cos(angle) * bounds.Width / 2;
        var dy = (float)Math.Sin(angle) * bounds.Height / 2;
        return SKShader.CreateLinearGradient(new SKPoint(bounds.MidX - dx, bounds.MidY - dy), new SKPoint(bounds.MidX + dx, bounds.MidY + dy), g.Colors, g.Offsets, SKShaderTileMode.Clamp);
    }

    private void DrawShapes(SKCanvas canvas)
    {
        canvas.Save();
        canvas.Translate(X + _padL, Y + _padT);
        using var paint = new SKPaint { IsAntialias = true };
        foreach (var s in _shapes)
        {
            if (!s.Line && (s.Fill.Alpha > 0 || s.FillShader != null))
            {
                paint.Style = SKPaintStyle.Fill;
                paint.Color = s.FillShader != null ? SKColors.White : s.Fill;
                paint.Shader = s.FillShader;
                paint.PathEffect = null;
                canvas.DrawPath(s.Path, paint);
            }
            if (s.StrokeWidth > 0 && (s.Stroke.Alpha > 0 || s.StrokeShader != null))
            {
                paint.Style = SKPaintStyle.Stroke;
                paint.StrokeWidth = s.StrokeWidth;
                paint.StrokeCap = s.Cap;
                paint.StrokeJoin = s.Join;
                paint.Color = s.StrokeShader != null ? SKColors.White : s.Stroke;
                paint.Shader = s.StrokeShader;
                using var dash = s.Dashes is { Length: >= 2 } d ? SKPathEffect.CreateDash(d, 0) : null;
                paint.PathEffect = dash;
                canvas.DrawPath(s.Path, paint);
                paint.PathEffect = null;
            }
        }
        canvas.Restore();
    }

    // ───────────────────────────── draw ─────────────────────────────

    private SKRect Inner() => new(X + _padL, Y + _padT, X + W - _padR, Y + H - _padB);

    /// <summary>WeatherIcon: the WMO code from MeasureName (a Weather measure, Type=Code) or Code=.</summary>
    private int WeatherCode() => (int)(MeasureOf()?.Value ?? Num("Code", 2));

    /// <summary>WeatherIcon: day or night, from MeasureName2 (Type=IsDay) or Day=.</summary>
    private bool WeatherDay() => (MeasureOf("MeasureName2")?.Value ?? Num("Day", 1)) != 0;

    /// <summary>A solid or two-colour gradient fill (SolidColor / SolidColor2 / GradientAngle in degrees).</summary>
    internal static void FillGradient(SKCanvas canvas, SKRect r, SKColor a, SKColor b, float angle)
    {
        using var paint = new SKPaint { IsAntialias = true, Color = a };
        if (a != b)
        {
            var rad = angle * Math.PI / 180;
            var dx = (float)Math.Cos(rad) * r.Width / 2;
            var dy = (float)Math.Sin(rad) * r.Height / 2;
            paint.Shader = SKShader.CreateLinearGradient(new SKPoint(r.MidX - dx, r.MidY - dy), new SKPoint(r.MidX + dx, r.MidY + dy), [a, b], SKShaderTileMode.Clamp);
        }
        canvas.DrawRect(r, paint);
    }

    public void Draw(SKCanvas canvas)
    {
        var matrix = Opt("TransformationMatrix");
        var transformed = false;
        if (matrix.Length > 0)
        {
            var m = matrix.Split(';').Select(v => (float)RmSkin.Eval(v, 0)).ToArray();
            if (m.Length >= 6)
            {
                canvas.Save();
                canvas.Concat(new SKMatrix(m[0], m[2], m[4], m[1], m[3], m[5], 0, 0, 1));
                transformed = true;
            }
        }
        var solid = _s.Color(Name, "SolidColor", new SKColor(0, 0, 0, 0));
        if (solid.Alpha > 2 && W > 0 && H > 0)
            FillGradient(canvas, new SKRect(X, Y, X + W, Y + H), solid, _s.Color(Name, "SolidColor2", solid), (float)Num("GradientAngle", 0));
        switch (Kind)
        {
            case "string": DrawString(canvas); break;
            case "image": DrawImage(canvas); break;
            case "bar": DrawBar(canvas); break;
            case "line": DrawLine(canvas); break;
            case "histogram": DrawHistogram(canvas); break;
            case "roundline": DrawRoundline(canvas); break;
            case "rotator": DrawRotator(canvas); break;
            case "shape": DrawShapes(canvas); break;
            case "button": DrawButton(canvas); break;
            case "bitmap": DrawBitmap(canvas); break;
            case "weathericon": RmIcons.Weather(canvas, Inner(), WeatherCode(), WeatherDay(), _s.Color(Name, "Color", SKColors.White),
                _s.Color(Name, "Color2", new SKColor(255, 200, 90)), _s.Color(Name, "Color3", new SKColor(120, 180, 255)),
                Opt("Style", "Fill").StartsWith("l", StringComparison.OrdinalIgnoreCase), (float)Num("LineWidth", 0)); break;
        }
        if (transformed) canvas.Restore();
    }
}

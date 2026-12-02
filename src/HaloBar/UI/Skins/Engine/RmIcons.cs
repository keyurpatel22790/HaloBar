using SkiaSharp;

namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// HaloBar's own vector weather icons for the WeatherIcon meter, drawn from WMO weather codes (what
/// HaloBar's forecast gives): sun or moon, partly cloudy, cloud, fog, drizzle, rain, snow, storm.
/// Style Fill paints soft solid shapes; Style Line draws outlines.
/// </summary>
internal static class RmIcons
{
    private enum Kind { Clear, Partly, Cloud, Fog, Drizzle, Rain, Snow, Storm }

    private static Kind KindOf(int code) => code switch
    {
        0 or 1 => Kind.Clear,
        2 => Kind.Partly,
        3 => Kind.Cloud,
        45 or 48 => Kind.Fog,
        >= 51 and <= 57 => Kind.Drizzle,
        (>= 61 and <= 67) or (>= 80 and <= 82) => Kind.Rain,
        (>= 71 and <= 77) or 85 or 86 => Kind.Snow,
        >= 95 => Kind.Storm,
        _ => Kind.Partly,
    };

    public static void Weather(SKCanvas canvas, SKRect box, int code, bool day, SKColor ink, SKColor sun, SKColor drop, bool line, float lineWidth)
    {
        if (box.Width <= 0 || box.Height <= 0) return;
        var size = Math.Min(box.Width, box.Height);
        // Its own layer: the gap cut around a cloud must not cut through what's behind the icon.
        var bounds = new SKRect(box.MidX - size * 0.6f, box.MidY - size * 0.6f, box.MidX + size * 0.6f, box.MidY + size * 0.6f);
        canvas.SaveLayer(bounds, null);
        canvas.Translate(box.MidX - size / 2, box.MidY - size / 2);
        canvas.Scale(size / 100f);
        var stroke = lineWidth > 0 ? lineWidth * 100f / size : 5f;
        using var paint = new SKPaint { IsAntialias = true, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, StrokeWidth = stroke };

        void Shape(SKPath path, SKColor color)
        {
            paint.Color = color;
            paint.Style = line ? SKPaintStyle.Stroke : SKPaintStyle.Fill;
            canvas.DrawPath(path, paint);
        }

        void Strokes(SKColor color, params (float X0, float Y0, float X1, float Y1)[] lines)
        {
            paint.Color = color;
            paint.Style = SKPaintStyle.Stroke;
            foreach (var l in lines) canvas.DrawLine(l.X0, l.Y0, l.X1, l.Y1, paint);
        }

        void Sky(float cx, float cy, float r)
        {
            if (day)
            {
                using var disc = new SKPath();
                disc.AddCircle(cx, cy, r);
                Shape(disc, sun);
                var rays = new List<(float, float, float, float)>();
                for (var i = 0; i < 8; i++)
                {
                    var a = i * Math.PI / 4;
                    var (c, s) = ((float)Math.Cos(a), (float)Math.Sin(a));
                    rays.Add((cx + c * (r + stroke * 1.4f), cy + s * (r + stroke * 1.4f), cx + c * (r + stroke * 3.2f), cy + s * (r + stroke * 3.2f)));
                }
                Strokes(sun, [.. rays]);
            }
            else
            {
                using var full = new SKPath();
                full.AddCircle(cx, cy, r * 1.15f);
                using var bite = new SKPath();
                bite.AddCircle(cx + r * 0.62f, cy - r * 0.45f, r * 1.0f);
                using var moon = full.Op(bite, SKPathOp.Difference);
                if (moon != null) Shape(moon, sun);
            }
        }

        SKPath Cloud(float dx, float dy, float scale)
        {
            using var a = new SKPath();
            a.AddCircle(33, 60, 14);
            using var b = new SKPath();
            b.AddCircle(52, 50, 20);
            using var c = new SKPath();
            c.AddCircle(70, 61, 13);
            using var base_ = new SKPath();
            base_.AddRoundRect(new SKRect(22, 58, 82, 74), 8, 8);
            using var ab = a.Op(b, SKPathOp.Union) ?? new SKPath();
            using var abc = ab.Op(c, SKPathOp.Union) ?? new SKPath();
            var all = abc.Op(base_, SKPathOp.Union) ?? new SKPath();
            all.Transform(SKMatrix.CreateScale(scale, scale, 52, 62).PostConcat(SKMatrix.CreateTranslation(dx, dy)));
            return all;
        }

        switch (KindOf(code))
        {
            case Kind.Clear:
                Sky(50, 50, 20);
                break;
            case Kind.Partly:
            {
                Sky(38, 38, 14);
                using var cloud = Cloud(8, 6, 0.85f);
                if (!line)
                {
                    // A thin gap between sun and cloud so the cloud reads in front.
                    paint.Color = SKColors.Transparent;
                    paint.BlendMode = SKBlendMode.Clear;
                    paint.Style = SKPaintStyle.Stroke;
                    paint.StrokeWidth = stroke * 1.6f;
                    canvas.DrawPath(cloud, paint);
                    paint.BlendMode = SKBlendMode.SrcOver;
                    paint.StrokeWidth = stroke;
                }
                Shape(cloud, ink);
                break;
            }
            case Kind.Cloud:
            {
                using var cloud = Cloud(0, -4, 1.05f);
                Shape(cloud, ink);
                break;
            }
            case Kind.Fog:
                Strokes(ink, (20, 38, 80, 38), (14, 52, 74, 52), (26, 66, 86, 66), (20, 80, 70, 80));
                break;
            case Kind.Drizzle:
            {
                using var cloud = Cloud(0, -14, 0.95f);
                Shape(cloud, ink);
                Strokes(drop, (36, 72, 34, 78), (52, 72, 50, 78), (68, 72, 66, 78), (44, 84, 42, 90), (60, 84, 58, 90));
                break;
            }
            case Kind.Rain:
            {
                using var cloud = Cloud(0, -14, 0.95f);
                Shape(cloud, ink);
                Strokes(drop, (38, 70, 32, 86), (54, 70, 48, 86), (70, 70, 64, 86));
                break;
            }
            case Kind.Snow:
            {
                using var cloud = Cloud(0, -14, 0.95f);
                Shape(cloud, ink);
                foreach (var (x, y) in new[] { (36f, 78f), (52f, 86f), (68f, 78f) })
                    Strokes(drop, (x - 4, y, x + 4, y), (x - 2.5f, y - 3.5f, x + 2.5f, y + 3.5f), (x - 2.5f, y + 3.5f, x + 2.5f, y - 3.5f));
                break;
            }
            case Kind.Storm:
            {
                using var cloud = Cloud(0, -14, 0.95f);
                Shape(cloud, ink);
                using var bolt = new SKPath();
                bolt.MoveTo(54, 64);
                bolt.LineTo(40, 82);
                bolt.LineTo(50, 82);
                bolt.LineTo(44, 96);
                bolt.LineTo(62, 76);
                bolt.LineTo(52, 76);
                bolt.Close();
                paint.Color = sun;
                paint.Style = line ? SKPaintStyle.Stroke : SKPaintStyle.Fill;
                canvas.DrawPath(bolt, paint);
                break;
            }
        }
        canvas.Restore();
    }
}

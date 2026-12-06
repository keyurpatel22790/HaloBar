using SkiaSharp;

namespace HaloBar.Services;

/// <summary>
/// One source of live-wallpaper frames. Each kind owns its own frame bitmap (at whatever resolution
/// suits it) and returns the current frame for the time <paramref name="t"/>; the window stretches it
/// to the monitor. Built-in aurora, a still image, an animated GIF, or a folder slideshow.
/// </summary>
internal abstract class WallpaperContent : IDisposable
{
    /// <summary>The frame to show at time <paramref name="t"/> seconds, or null if nothing is ready.</summary>
    public abstract SKBitmap? Frame(double t);
    /// <summary>How long to wait before the next frame, in ms.</summary>
    public virtual int FrameMs => 50;
    public virtual void Dispose() { }

    /// <summary>Draws <paramref name="img"/> to fill <paramref name="w"/>×<paramref name="h"/>, centre-cropped.</summary>
    protected static void Cover(SKCanvas c, SKImage img, int w, int h)
    {
        var scale = Math.Max((float)w / img.Width, (float)h / img.Height);
        float dw = img.Width * scale, dh = img.Height * scale;
        c.DrawImage(img, new SKRect((w - dw) / 2, (h - dh) / 2, (w + dw) / 2, (h + dh) / 2),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
    }

    public static WallpaperContent For(string source, string path, int w, int h) => source.ToLowerInvariant() switch
    {
        "image" when File.Exists(path) => new ImageContent(path, w, h),
        "gif" when File.Exists(path) => new GifContent(path, w, h),
        "video" when File.Exists(path) => new VideoContent(path, w, h),
        "slideshow" when Directory.Exists(path) => new SlideshowContent(path, w, h),
        _ => new AuroraContent(Math.Max(1, w / 4), Math.Max(1, h / 4)),
    };
}

/// <summary>A slow procedural aurora: a shifting gradient with drifting soft blobs. Rendered small.</summary>
internal sealed class AuroraContent(int w, int h) : WallpaperContent
{
    private readonly SKBitmap _frame = new(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));

    public override SKBitmap Frame(double t)
    {
        using var c = new SKCanvas(_frame);
        c.Clear(new SKColor(0x0C, 0x0E, 0x16));
        var k = (float)(Math.Sin(t * 0.22) * 0.5 + 0.5);
        using (var bg = new SKPaint
               {
                   Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(w, h),
                       [new SKColor(0x1A, 0x26, 0x48), new SKColor(0x3A, 0x22, 0x55), new SKColor(0x0E, 0x2E, 0x3E)],
                       [0, k * 0.5f + 0.25f, 1], SKShaderTileMode.Clamp),
               })
            c.DrawRect(0, 0, w, h, bg);
        // Noticeably alive: the blobs drift and breathe over ~10–20 s, not minutes.
        (float X, float Y, float R, SKColor Col)[] blobs =
        [
            ((float)(0.30 + 0.16 * Math.Sin(t * 0.37)) * w, (float)(0.35 + 0.14 * Math.Cos(t * 0.29)) * h, w * (0.28f + 0.05f * (float)Math.Sin(t * 0.5)), new SKColor(0x4C, 0x9A, 0xFF, 120)),
            ((float)(0.70 + 0.15 * Math.Cos(t * 0.33)) * w, (float)(0.32 + 0.16 * Math.Sin(t * 0.26)) * h, w * (0.30f + 0.05f * (float)Math.Cos(t * 0.43)), new SKColor(0xB1, 0x7C, 0xFF, 110)),
            ((float)(0.55 + 0.20 * Math.Sin(t * 0.3)) * w, (float)(0.70 + 0.12 * Math.Cos(t * 0.46)) * h, w * (0.26f + 0.05f * (float)Math.Sin(t * 0.38)), new SKColor(0x34, 0xC7, 0x99, 100)),
        ];
        using var blob = new SKPaint { IsAntialias = true, ImageFilter = SKImageFilter.CreateBlur(w * 0.07f, w * 0.07f) };
        foreach (var (x, y, r, col) in blobs) { blob.Color = col; c.DrawCircle(x, y, r, blob); }
        return _frame;
    }

    public override void Dispose() => _frame.Dispose();
}

/// <summary>A still image, scaled to fill the monitor. Drawn once.</summary>
internal sealed class ImageContent : WallpaperContent
{
    private readonly SKBitmap _frame;
    private bool _drawn;

    public ImageContent(string path, int w, int h)
    {
        _frame = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var image = SKImage.FromEncodedData(path);
        using var c = new SKCanvas(_frame);
        c.Clear(SKColors.Black);
        if (image != null) Cover(c, image, w, h);
        _drawn = true;
    }

    public override int FrameMs => 1000;              // static: redraw rarely
    public override SKBitmap? Frame(double t) => _drawn ? _frame : null;
    public override void Dispose() => _frame.Dispose();
}

/// <summary>An animated GIF, looped, scaled to fill.</summary>
internal sealed class GifContent : WallpaperContent
{
    private readonly SKCodec? _codec;
    private readonly SKBitmap _decoded;           // at the GIF's own size
    private readonly SKBitmap _frame;             // at the monitor size
    private readonly int[] _durations;
    private readonly int _count;
    private int _shown = -1;
    private double _loopStart;

    public GifContent(string path, int w, int h)
    {
        _frame = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        _codec = SKCodec.Create(path);
        var info = _codec?.Info ?? new SKImageInfo(w, h);
        _decoded = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        _count = Math.Max(1, _codec?.FrameCount ?? 1);
        _durations = new int[_count];
        for (var i = 0; i < _count && _codec != null; i++)
            _durations[i] = Math.Max(30, _codec.FrameInfo.Length > i ? _codec.FrameInfo[i].Duration : 80);
    }

    public override int FrameMs => 30;

    public override SKBitmap? Frame(double t)
    {
        if (_codec == null) return _frame;
        if (_loopStart == 0) _loopStart = t;
        var total = _durations.Sum();
        var into = total > 0 ? ((t - _loopStart) * 1000) % total : 0;
        var idx = 0; double acc = 0;
        for (var i = 0; i < _count; i++) { acc += _durations[i]; if (into < acc) { idx = i; break; } }
        if (idx != _shown)
        {
            Decode(idx);
            _shown = idx;
            using var c = new SKCanvas(_frame);
            c.Clear(SKColors.Black);
            using var img = SKImage.FromBitmap(_decoded);
            Cover(c, img, _frame.Width, _frame.Height);
        }
        return _frame;
    }

    private void Decode(int index)
    {
        if (_codec == null) return;
        // Decode onto the prior frame so delta-encoded GIFs composite correctly.
        var prior = index > 0 ? index - 1 : -1;
        var opts = new SKCodecOptions(index, prior);
        _codec.GetPixels(_decoded.Info, _decoded.GetPixels(), opts);
    }

    public override void Dispose() { _codec?.Dispose(); _decoded.Dispose(); _frame.Dispose(); }
}

/// <summary>A folder of images, cross-shown one after another every few seconds.</summary>
internal sealed class SlideshowContent : WallpaperContent
{
    private readonly string[] _files;
    private readonly SKBitmap _frame;
    private readonly int _w, _h;
    private int _shown = -1;
    private const double EverySeconds = 20;

    public SlideshowContent(string folder, int w, int h)
    {
        (_w, _h) = (w, h);
        _frame = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        _files = Directory.EnumerateFiles(folder)
            .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f).ToArray();
    }

    public override int FrameMs => 1000;

    public override SKBitmap? Frame(double t)
    {
        if (_files.Length == 0) return null;
        var idx = (int)(t / EverySeconds) % _files.Length;
        if (idx != _shown)
        {
            _shown = idx;
            using var image = SKImage.FromEncodedData(_files[idx]);
            using var c = new SKCanvas(_frame);
            c.Clear(SKColors.Black);
            if (image != null) Cover(c, image, _w, _h);
        }
        return _frame;
    }

    public override void Dispose() => _frame.Dispose();
}

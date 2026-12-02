using HaloBar.Platform;
using HaloBar.Rendering;
using SkiaSharp;

namespace HaloBar.Tests;

/// <summary>
/// A widget's drawing surface survives being resized again and again between frames (a skin whose
/// size changes as it plays, or Bigger/Smaller): it used to fail on the GPU and take HaloBar down.
/// </summary>
public class SurfaceResizeTests
{
    [Fact]
    public void ResizesBetweenFramesWithoutFailing()
    {
        using var gfx = new GraphicsDevice();
        using var window = new WidgetWindow();
        window.Place(100, 100, 200, 120);
        using var surface = new CompositionSurface(gfx, window.Handle, 200, 120);
        var sizes = new[] { (260, 140), (300, 300), (180, 100), (640, 250), (40, 30), (760, 300), (200, 120) };
        for (var round = 0; round < 3; round++)
            foreach (var (w, h) in sizes)
            {
                surface.Resize(w, h);
                var canvas = surface.BeginFrame();
                canvas.Clear(SKColors.Transparent);
                using var paint = new SKPaint { Color = SKColors.White };
                canvas.DrawCircle(w / 2f, h / 2f, Math.Min(w, h) / 3f, paint);
                Assert.True(surface.Present());
                Assert.Equal(w, surface.Width);
                Assert.Equal(h, surface.Height);
            }
    }
}

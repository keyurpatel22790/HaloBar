using System.Diagnostics;
using System.IO;
using HaloBar.Platform;
using SkiaSharp;

namespace HaloBar.Services;

/// <summary>
/// Draws a live wallpaper on the desktop, behind the icons, by blitting Skia frames to a layered
/// WorkerW-layer window (<see cref="WallpaperWindow"/>). For now a slow procedural "aurora", rendered
/// small on its own thread and stretched to the monitor. Primary monitor only, to start.
/// </summary>
internal sealed class WallpaperService : IDisposable
{
    private readonly SKRectI _bounds;
    private readonly string _source, _path;
    private readonly Thread _thread;
    private volatile bool _stop;
    /// <summary>Frozen in place: stop advancing frames so the last one stays on screen (saves CPU/GPU).</summary>
    public volatile bool Paused;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public WallpaperService(string source, string path)
    {
        _source = source;
        _path = path;
        var all = Monitors.All();
        var primary = all.FirstOrDefault(m => m.IsPrimary) ?? all[0];
        var b = primary.Bounds;
        _bounds = new SKRectI(b.Left, b.Top, b.Right, b.Bottom);
        _thread = new Thread(Run) { IsBackground = true, Name = "HaloBar wallpaper", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    private void Run()
    {
        WallpaperWindow? window = null;
        WallpaperContent? content = null;
        try
        {
            window = new WallpaperWindow(_bounds);
            window.AttachToDesktop();
            content = WallpaperContent.For(_source, _path, _bounds.Width, _bounds.Height);
            Log.Write($"Wallpaper: started ({_source})");

            var frames = 0;
            var thumbSaved = false;
            while (!_stop)
            {
                try
                {
                    // Paused: don't advance the content, so the last blitted frame stays frozen on screen.
                    // Still keep our place under the icons, and idle a little slower to save power.
                    if (Paused)
                    {
                        if (frames++ % 20 == 0) window.KeepBehindIcons();
                        Thread.Sleep(100);
                        continue;
                    }
                    if (content.Frame(_clock.Elapsed.TotalSeconds) is { } frame)
                    {
                        window.Blit(frame);
                        // A moment in (past any black lead-in), save a still for the gallery's preview.
                        if (!thumbSaved && _source.Equals("video", StringComparison.OrdinalIgnoreCase) && _clock.Elapsed.TotalSeconds >= 1.5)
                        {
                            SaveThumb(frame);
                            thumbSaved = true;
                        }
                    }
                    if (frames++ % 40 == 0) window.KeepBehindIcons();
                }
                catch (Exception ex) { Log.Write($"Wallpaper frame: {ex.Message}"); }
                Thread.Sleep(content.FrameMs);
            }
        }
        catch (Exception ex) { Log.Write($"Wallpaper: couldn't start: {ex.Message}"); }
        finally
        {
            content?.Dispose();
            window?.Dispose();
        }
    }

    /// <summary>Save a 640×360 still of a video frame as the wallpaper's gallery preview (keyed by the video's path).</summary>
    private void SaveThumb(SKBitmap frame)
    {
        try
        {
            if (frame.Width < 2 || frame.Height < 2) return;
            var path = WebWallpaper.ThumbFor(_path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var img = SKImage.FromBitmap(frame);
            using var surface = SKSurface.Create(new SKImageInfo(640, 360));
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Black);
            var k = Math.Max(640f / frame.Width, 360f / frame.Height);
            float dw = frame.Width * k, dh = frame.Height * k;
            canvas.DrawImage(img, new SKRect((640 - dw) / 2, (360 - dh) / 2, (640 + dw) / 2, (360 + dh) / 2), new SKSamplingOptions(SKFilterMode.Linear));
            using var snap = surface.Snapshot();
            using var data = snap.Encode(SKEncodedImageFormat.Jpeg, 90);
            var tmp = path + ".tmp";
            using (var fs = File.Create(tmp)) data.SaveTo(fs);
            File.Move(tmp, path, true);
            Log.Write($"Wallpaper: video preview saved for {_path}");
        }
        catch (Exception ex) { Log.Write($"Wallpaper video thumb: {ex.Message}"); }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(500);
    }
}

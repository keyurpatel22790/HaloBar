using SkiaSharp;
using Vortice.MediaFoundation;

namespace HaloBar.Services;

/// <summary>
/// A looping video wallpaper (.mp4 …), decoded with Media Foundation to RGB32 frames and shown
/// through the same blit pipeline as the other kinds. Decoded at its own size and stretched to fill.
/// </summary>
internal sealed class VideoContent : WallpaperContent
{
    private const int FirstVideoStream = unchecked((int)0xFFFFFFFC);
    private const int AllStreams = unchecked((int)0xFFFFFFFE);
    private const int EndOfStream = 0x2; // MF_SOURCE_READERF_ENDOFSTREAM

    private readonly string _path;
    private readonly int _outW, _outH;
    private readonly SKBitmap _frame;
    private IMFSourceReader? _reader;
    private SKBitmap? _decoded;
    private int _vw, _vh;
    private bool _ready, _drew;

    public VideoContent(string path, int w, int h)
    {
        _path = path;
        (_outW, _outH) = (w, h);
        _frame = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        try { MediaFactory.MFStartup().CheckError(); } catch (Exception ex) { Log.Write($"Wallpaper video: MFStartup {ex.Message}"); }
        Open();
    }

    private void Open()
    {
        try
        {
            using var attrs = MediaFactory.MFCreateAttributes(1);
            attrs.Set(SourceReaderAttributeKeys.EnableVideoProcessing, 1u); // allow RGB32 (+ scaling)
            _reader = MediaFactory.MFCreateSourceReaderFromURL(_path, attrs);
            _reader.SetStreamSelection(AllStreams, false);
            _reader.SetStreamSelection(FirstVideoStream, true);
            using var outType = MediaFactory.MFCreateMediaType();
            outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            outType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.Rgb32);
            _reader.SetCurrentMediaType(FirstVideoStream, outType);
            using var cur = _reader.GetCurrentMediaType(FirstVideoStream);
            var fs = cur.GetUInt64(MediaTypeAttributeKeys.FrameSize);
            _vw = (int)(fs >> 32);
            _vh = (int)(fs & 0xFFFFFFFF);
            if (_vw <= 0 || _vh <= 0) { _vw = _outW; _vh = _outH; }
            _decoded ??= new SKBitmap(new SKImageInfo(_vw, _vh, SKColorType.Bgra8888, SKAlphaType.Opaque));
            _ready = true;
            Log.Write($"Wallpaper video: {_vw}x{_vh} {Path.GetFileName(_path)}");
        }
        catch (Exception ex)
        {
            Log.Write($"Wallpaper video: couldn't open {Path.GetFileName(_path)}: {ex.Message}");
            _reader = null;
        }
    }

    public override int FrameMs => 33; // ~30fps, close to typical video rates

    public override SKBitmap? Frame(double t)
    {
        if (!_ready || _reader == null || _decoded == null) return _drew ? _frame : null;
        try
        {
            var sample = _reader.ReadSample(FirstVideoStream, 0, out _, out var flags, out _);
            if (((int)flags & EndOfStream) != 0) { Reopen(); return _drew ? _frame : null; } // loop
            if (sample != null)
            {
                using (sample)
                {
                    using var buffer = sample.ConvertToContiguousBuffer();
                    buffer.Lock(out var ptr, out _, out var current);
                    unsafe
                    {
                        Buffer.MemoryCopy((void*)ptr, (void*)_decoded.GetPixels(), _decoded.ByteCount, Math.Min(current, _decoded.ByteCount));
                    }
                    buffer.Unlock();
                }
                using var c = new SKCanvas(_frame);
                using var img = SKImage.FromBitmap(_decoded);
                Cover(c, img, _outW, _outH);
                _drew = true;
            }
        }
        catch (Exception ex) { Log.Write($"Wallpaper video frame: {ex.Message}"); }
        return _drew ? _frame : null;
    }

    private void Reopen()
    {
        try { _reader?.Dispose(); } catch { }
        _reader = null; _ready = false;
        Open();
    }

    public override void Dispose()
    {
        try { _reader?.Dispose(); } catch { }
        _decoded?.Dispose();
        _frame.Dispose();
        try { MediaFactory.MFShutdown(); } catch { }
    }
}

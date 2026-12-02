using System.Runtime.InteropServices;
using HaloBar.Services;
using SkiaSharp;

namespace HaloBar.UI.Skins.Engine;

/// <summary>Windows facts classic skin measures ask for: memory, drives, screen size, the Recycle Bin.</summary>
internal static class RmSys
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    public readonly record struct Mem(double TotalPhys, double AvailPhys, double TotalPage, double AvailPage);

    private static Mem _mem;
    private static long _memAt;

    public static Mem Memory()
    {
        if (Environment.TickCount64 - _memAt < 500) return _mem;
        _memAt = Environment.TickCount64;
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref m)) _mem = new Mem(m.ullTotalPhys, m.ullAvailPhys, m.ullTotalPageFile, m.ullAvailPageFile);
        return _mem;
    }

    public sealed record DriveFacts(double Total, double Free, string Label, int Type);

    private static readonly Dictionary<string, (long At, DriveFacts? Facts)> Drives = new(StringComparer.OrdinalIgnoreCase);

    public static DriveFacts? Drive(string name)
    {
        lock (Drives) return DriveLocked(name);
    }

    private static DriveFacts? DriveLocked(string name)
    {
        name = name.Trim().TrimEnd('\\');
        if (name.Length == 1) name += ":";
        if (Drives.TryGetValue(name, out var hit) && Environment.TickCount64 - hit.At < 2000) return hit.Facts;
        DriveFacts? facts = null;
        try
        {
            var d = new DriveInfo(name + "\\");
            if (d.IsReady)
                facts = new DriveFacts(d.TotalSize, d.AvailableFreeSpace, d.VolumeLabel, d.DriveType switch
                {
                    DriveType.Removable => 3, DriveType.Fixed => 4, DriveType.Network => 5, DriveType.CDRom => 6, DriveType.Ram => 7, _ => 0,
                });
        }
        catch { facts = null; }
        Drives[name] = (Environment.TickCount64, facts);
        return facts;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, ref RECT rect, uint ini);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    public static (int Width, int Height) Screen() => (GetSystemMetrics(0), GetSystemMetrics(1));

    public static SKRectI WorkArea()
    {
        var r = new RECT();
        return SystemParametersInfo(0x0030, 0, ref r, 0) ? new SKRectI(r.Left, r.Top, r.Right, r.Bottom) : new SKRectI(0, 0, Screen().Width, Screen().Height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref SHQUERYRBINFO info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);

    private static (double Count, double Size) _bin;
    private static long _binAt = -10_000;
    private static bool _binBusy;

    /// <summary>Items and bytes in the Recycle Bin (read in the background every few seconds: it can be slow).</summary>
    public static (double Count, double Size) RecycleBin()
    {
        if (!_binBusy && Environment.TickCount64 - _binAt > 4000)
        {
            _binBusy = true;
            _binAt = Environment.TickCount64;
            Task.Run(() =>
            {
                try
                {
                    var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
                    if (SHQueryRecycleBin(null, ref info) == 0) _bin = (info.i64NumItems, info.i64Size);
                }
                catch { /* keep the last count */ }
                finally { _binBusy = false; }
            });
        }
        return _bin;
    }

    /// <summary>Empties the Recycle Bin with Windows' own confirmation dialog.</summary>
    public static void EmptyRecycleBin()
    {
        Task.Run(() =>
        {
            try { SHEmptyRecycleBin(IntPtr.Zero, null, 0); }
            catch (Exception ex) { Log.Write($"Skins: couldn't empty the Recycle Bin: {ex.Message}"); }
            _binAt = -10_000;
        });
    }
}

/// <summary>Images skins draw, cached by path and reloaded when the file changes; album art comes from HaloBar's media.</summary>
internal static class RmImages
{
    public const string CoverPrefix = "halobar-cover:";

    private static readonly Dictionary<string, (DateTime Stamp, SKImage? Image, long Checked)> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static SKImage? Get(string path, Hub? hub)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.StartsWith(CoverPrefix, StringComparison.OrdinalIgnoreCase)) return hub?.Media.Snapshot?.Artwork;
        if (Cache.TryGetValue(path, out var hit) && Environment.TickCount64 - hit.Checked < 1000) return hit.Image;
        var stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        if (hit.Image != null && hit.Stamp == stamp)
        {
            Cache[path] = (stamp, hit.Image, Environment.TickCount64);
            return hit.Image;
        }
        SKImage? image = null;
        if (stamp != DateTime.MinValue)
        {
            try
            {
                using var data = SKData.Create(path);
                image = data == null ? null : SKImage.FromEncodedData(data);
            }
            catch { image = null; }
        }
        if (Cache.Count > 400) Cache.Clear();
        Cache[path] = (stamp, image, Environment.TickCount64);
        return image;
    }
}

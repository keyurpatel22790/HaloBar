using HaloBar.Services;
using HaloBar.UI.Skins.Engine;
using HaloBar.UI.Tiles;
using SkiaSharp;

namespace HaloBar.UI.Skins;

/// <summary>
/// The skins folder (…\HaloBar\Skins\*.ini). Loads and caches parsed skins, reloading a file the
/// moment it changes on disk (so editing a skin updates its widget live), and writes a few sample
/// skins the first time so the desktop looks good out of the box.
/// </summary>
internal static class SkinLibrary
{
    public static string Folder => Path.Combine(AppPaths.Folder, "Skins");

    private static readonly Dictionary<string, (Skin? Skin, DateTime Stamp)> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static string? PathOf(string name)
    {
        var flat = Path.Combine(Folder, name + ".ini");
        if (File.Exists(flat)) return flat;
        var nested = Path.Combine(Folder, name, "skin.ini");
        return File.Exists(nested) ? nested : null;
    }

    /// <summary>
    /// The parsed skin for <paramref name="name"/>, reloaded if its file changed. Null if missing/broken.
    /// Names starting "rm:" are imported skin packages.
    /// </summary>
    public static IDesktopSkin? Load(string name)
    {
        if (RmLibrary.Handles(name)) return RmLibrary.Load(name);
        var path = PathOf(name);
        if (path == null) return null;
        var stamp = File.GetLastWriteTimeUtc(path);
        if (Cache.TryGetValue(name, out var hit) && hit.Stamp == stamp) return hit.Skin;
        Skin? skin = null;
        try { skin = Skin.Parse(File.ReadAllText(path), name); }
        catch (Exception ex) { Log.Write($"Skin '{name}' failed to load: {ex.Message}"); }
        Cache[name] = (skin, stamp);
        return skin;
    }

    public const string ImportedPrefix = "rm:";

    /// <summary>Names of every skin in the folder, for the gallery (imported skin packages as "rm:Pack\Skin").</summary>
    public static IEnumerable<string> Names()
    {
        if (!Directory.Exists(Folder)) yield break;
        foreach (var f in Directory.EnumerateFiles(Folder, "*.ini")) yield return Path.GetFileNameWithoutExtension(f);
        foreach (var d in Directory.EnumerateDirectories(Folder))
            if (File.Exists(Path.Combine(d, "skin.ini"))) yield return Path.GetFileName(d);
        foreach (var n in RmLibrary.Names()) yield return n;
    }

    /// <summary>What the gallery calls a skin ("Mond · Clock" for an imported one).</summary>
    public static string Label(string name) =>
        RmLibrary.Handles(name) ? RmLibrary.Label(name) : name;

    /// <summary>Writes the sample skins once, and a short authoring note, so the folder isn't empty.</summary>
    public static void EnsureSamples()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            if (Directory.EnumerateFiles(Folder).Any() || Directory.EnumerateDirectories(Folder).Any()) return;
            foreach (var (file, text) in Samples) File.WriteAllText(Path.Combine(Folder, file), text.ReplaceLineEndings());
            Log.Write($"Skins: wrote {Samples.Count} sample skins to {Folder}");
        }
        catch (Exception ex) { Log.Write($"Skins: couldn't write samples: {ex.Message}"); }
    }

    private static readonly List<(string File, string Text)> Samples =
    [
        ("Clock.ini", """
            ; A big clock and date. Edit this file and the widget updates live.
            [Meta]
            Name = Clock
            Width = 230
            Height = 110
            Update = 1000

            [Variables]
            Ink = FFFFFF
            Accent = 7FD3FF

            [MeasureTime]
            Type = time
            Format = HH:mm

            [MeasureDate]
            Type = date
            Format = dddd, d MMMM

            [Clock]
            Type = text
            Text = [MeasureTime]
            X = 20
            Y = 20
            FontSize = 46
            Weight = bold
            Color = #Ink#

            [Date]
            Type = text
            Text = [MeasureDate]
            X = 22
            Y = 78
            FontSize = 13
            Color = #Accent#
            """),

        ("System.ini", """
            ; CPU / GPU / RAM with arcs and a live graph.
            [Meta]
            Name = System
            Width = 250
            Height = 150
            Update = 1000

            [Variables]
            Cpu = 4C9AFF
            Gpu = B17CFF
            Ram = 34C759

            [MeasureCpu]
            Type = cpu
            [MeasureGpu]
            Type = gpu
            [MeasureRam]
            Type = ram

            [CpuArc]
            Type = arc
            Measure = MeasureCpu
            X = 46
            Y = 54
            Radius = 26
            Thickness = 5
            Color = #Cpu#
            [CpuText]
            Type = text
            Text = [MeasureCpu:percent]
            X = 46
            Y = 44
            W = 0
            FontSize = 14
            Weight = bold
            Align = center
            Color = FFFFFF
            [CpuLabel]
            Type = text
            Text = CPU
            X = 46
            Y = 86
            FontSize = 10
            Align = center
            Color = 9AA3B2

            [GpuArc]
            Type = arc
            Measure = MeasureGpu
            X = 125
            Y = 54
            Radius = 26
            Thickness = 5
            Color = #Gpu#
            [GpuText]
            Type = text
            Text = [MeasureGpu:percent]
            X = 125
            Y = 44
            FontSize = 14
            Weight = bold
            Align = center
            Color = FFFFFF
            [GpuLabel]
            Type = text
            Text = GPU
            X = 125
            Y = 86
            FontSize = 10
            Align = center
            Color = 9AA3B2

            [RamArc]
            Type = arc
            Measure = MeasureRam
            X = 204
            Y = 54
            Radius = 26
            Thickness = 5
            Color = #Ram#
            [RamText]
            Type = text
            Text = [MeasureRam:percent]
            X = 204
            Y = 44
            FontSize = 14
            Weight = bold
            Align = center
            Color = FFFFFF
            [RamLabel]
            Type = text
            Text = RAM
            X = 204
            Y = 86
            FontSize = 10
            Align = center
            Color = 9AA3B2

            [CpuGraph]
            Type = line
            Measure = MeasureCpu
            X = 16
            Y = 104
            W = 218
            H = 36
            Color = #Cpu#
            """),

        ("Weather.ini", """
            [Meta]
            Name = Weather
            Width = 230
            Height = 120
            Update = 5000

            [Variables]
            Ink = FFFFFF
            Dim = C8D2E0
            Accent = FFB454

            [MeasureTemp]
            Type = temp
            [MeasureCond]
            Type = condition
            [MeasureHigh]
            Type = high
            [MeasureLow]
            Type = low
            [MeasurePlace]
            Type = place

            [Temp]
            Type = text
            Text = [MeasureTemp]
            X = 18
            Y = 14
            FontSize = 44
            Weight = bold
            Color = #Ink#
            [Cond]
            Type = text
            Text = [MeasureCond]
            X = 20
            Y = 70
            FontSize = 14
            Weight = semibold
            Color = #Accent#
            [HL]
            Type = text
            Text = H [MeasureHigh]  L [MeasureLow]
            X = 20
            Y = 92
            FontSize = 11
            Color = #Dim#
            [Place]
            Type = text
            Text = [MeasurePlace]
            X = 212
            Y = 20
            FontSize = 11
            Align = right
            Color = #Dim#
            """),

        ("Network.ini", """
            [Meta]
            Name = Network
            Width = 250
            Height = 120
            Update = 1000

            [Variables]
            Down = 4C9AFF
            Up = 34C759

            [MeasureDown]
            Type = netdown
            [MeasureUp]
            Type = netup

            [DownLabel]
            Type = text
            Text = ↓ [MeasureDown]
            X = 16
            Y = 12
            FontSize = 14
            Weight = bold
            Color = #Down#
            [UpLabel]
            Type = text
            Text = ↑ [MeasureUp]
            X = 140
            Y = 12
            FontSize = 14
            Weight = bold
            Color = #Up#
            [DownGraph]
            Type = line
            Measure = MeasureDown
            X = 14
            Y = 42
            W = 222
            H = 66
            Color = #Down#
            [UpGraph]
            Type = line
            Measure = MeasureUp
            X = 14
            Y = 42
            W = 222
            H = 66
            Color = #Up#
            """),

        ("NowPlaying.ini", """
            [Meta]
            Name = Now Playing
            Width = 280
            Height = 82
            Update = 1000

            [Variables]
            Ink = FFFFFF
            Dim = C0C6D0
            Accent = FF7AA2

            [MeasureState]
            Type = playing
            [MeasureTrack]
            Type = track
            [MeasureArtist]
            Type = artist

            [State]
            Type = text
            Text = [MeasureState]
            X = 18
            Y = 12
            FontSize = 10
            Weight = semibold
            Color = #Accent#
            [Track]
            Type = text
            Text = [MeasureTrack]
            X = 18
            Y = 28
            FontSize = 16
            Weight = bold
            Color = #Ink#
            [Artist]
            Type = text
            Text = [MeasureArtist]
            X = 18
            Y = 54
            FontSize = 12
            Color = #Dim#
            """),

        ("README.txt", """
            HaloBar skins — make your own desktop widgets.

            A skin is a text file in this folder (Name.ini). It has:
              [Meta]       Name, Width, Height, Update (ms)
              [Variables]  reusable values, written #Name# elsewhere
              [Measures]   invisible data: Type = cpu | gpu | ram | ramused |
                           cputemp | gputemp | netdown | netup | battery |
                           time | date | uptime | string
              [Meters]     visible: Type = text | rect | bar | line | arc | image

            Meters are positioned with X, Y (top-left, in pixels) and sized with W, H.
            Text can show a measure with [MeasureName] or [MeasureName:percent].
            Colors are hex RRGGBB or RRGGBBAA (AA = opacity).

            Text options: Font = a font name (put .ttf/.otf files in the Fonts folder
            here, or use any font installed in Windows), Case = upper | lower | title,
            Spacing = extra pixels between letters. With a Font, Y is the top of the text.

            Suites: the Suites folder holds HaloBar's full skin format — suites of skins
            with shapes, gradients, images, weather icons, music controls and actions
            (start by copying one of the built-in suites: Aurora, Mono, Studio). Share a
            suite from the gallery ("Share as file") as a .hbskin; drop a .hbskin here to
            install it. The full guide is docs/skins.md in HaloBar's source.

            A .rmskin skin package you have the right to use can be dropped here too: it
            shows in the Widgets window as a suite. Its Lua scripts run in a sandbox.

            Skins are fully transparent by default — they float on your wallpaper with no
            background. Add a "rect" meter for a panel, or put Blur = 1 in [Meta] for
            frosted glass behind the whole skin. Text gets a soft shadow (Shadow = 0 to turn off).

            Save the file and the widget updates instantly. Right-click a widget on the
            desktop to resize it, change its opacity, or remove it. See Clock.ini and
            System.ini here for working examples.
            """),
    ];
}

/// <summary>A desktop widget whose look comes from a skin file rather than built-in tile code.</summary>
internal sealed class SkinTile : Tile
{
    private readonly string _name;

    private SkinTile(Hub hub, string name) : base(hub) => _name = name;

    /// <summary>A skin tile for <paramref name="name"/>, or null if that skin is missing/broken.</summary>
    public static SkinTile? For(Hub hub, string name)
    {
        var skin = SkinLibrary.Load(name);
        if (skin == null) return null;
        // An imported skin sizes itself from its meters: measure once so the widget opens at that size.
        if (skin is RmSkin rm)
        {
            try { rm.Prime(hub); }
            catch (Exception ex) { Log.Write($"Skin {name}: first update failed: {ex.Message}"); }
        }
        return new SkinTile(hub, name);
    }

    private IDesktopSkin? Skin => SkinLibrary.Load(_name);

    /// <summary>Whether this skin's width can be changed (a visualizer).</summary>
    public bool Stretchy => Skin is RmSkin { Stretchy: true };

    /// <summary>The width this widget draws its skin at, in DIPs (null: the skin's own).</summary>
    public double? WidthDip { get; set; }

    /// <summary>The skin's current width in DIPs.</summary>
    public double CurrentWidth => Skin?.Width ?? 200;

    public override string Id => "skin:" + _name;
    public override string Name => Skin?.Name ?? _name;
    public override SKSize? Fixed => Skin is { } s ? new SKSize(s.Width, s.Height) : new SKSize(220, 120);
    public override bool Card => Skin?.Card ?? false;
    public override bool Backdrop => Skin?.Blur ?? false;
    // Up to 60 frames a second for a skin that asks to update that often (a visualizer).
    public override double FrameInterval => Math.Max(1 / 60.0, (Skin?.UpdateMs ?? 1000) / 1000.0);

    public override bool Unchanged()
    {
        if (Skin is not RmSkin rm) return false;
        // Keep it stepping (and its own thread alive) as drawing would; then ask whether anything moved.
        if (rm.Stretchy) rm.SetWidth(WidthDip);
        rm.Update(Hub);
        return rm.Unchanged();
    }

    public override void Draw(Ui ui, SKRect t)
    {
        if (Skin is not { } skin) return;
        if (skin is RmSkin { Stretchy: true } stretchy) stretchy.SetWidth(WidthDip);
        skin.Update(Hub);
        skin.Draw(ui, t);
        // A mouse action or IfCondition changed what shows: draw again now rather than next tick.
        if (skin is RmSkin { Dirty: true } rm)
        {
            rm.Dirty = false;
            Changed();
        }
    }
}

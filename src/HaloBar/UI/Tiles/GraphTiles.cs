using HaloBar.Services;
using SkiaSharp;

namespace HaloBar.UI.Tiles;

/// <summary>
/// Shared machinery for the live monitoring widgets (classic-skin style): a capped rolling history per
/// series, sampled about once a second whatever the redraw rate, and a filled line/area graph.
/// </summary>
internal abstract class GraphTile(Hub hub) : Tile(hub)
{
    public override double FrameInterval => 1;
    private DateTime _last = DateTime.MinValue;
    private bool _tick;

    /// <summary>Called once at the top of Draw: decides whether this frame starts a new sample.</summary>
    protected void StartTick()
    {
        var now = DateTime.Now;
        _tick = (now - _last).TotalMilliseconds >= 700;
        if (_tick) _last = now;
    }

    /// <summary>Pushes a new point on a tick, otherwise keeps the latest point live, capped.</summary>
    protected void Feed(List<float> series, float value, int cap = 72)
    {
        if (_tick || series.Count == 0) { series.Add(value); while (series.Count > cap) series.RemoveAt(0); }
        else series[^1] = value;
    }

    /// <summary>A filled area under a line of 0..1 values across <paramref name="r"/> (newest at the right).</summary>
    protected static void Graph(Ui ui, SKRect r, IReadOnlyList<float> values, SKColor color, float lineWidth = 1.6f)
    {
        if (values.Count < 2) return;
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
                   IsAntialias = true, Style = SKPaintStyle.Fill,
                   Shader = SKShader.CreateLinearGradient(new SKPoint(r.Left, r.Top), new SKPoint(r.Left, r.Bottom),
                       [color.WithAlpha(96), color.WithAlpha(8)], SKShaderTileMode.Clamp),
               })
            ui.Canvas.DrawPath(area, fill);
        using (var stroke = new SKPaint
               {
                   IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = lineWidth, Color = color,
                   StrokeJoin = SKStrokeJoin.Round, StrokeCap = SKStrokeCap.Round,
               })
            ui.Canvas.DrawPath(line, stroke);
    }

    protected static readonly SKColor CpuColor = new(0x4C, 0x9A, 0xFF), GpuColor = new(0xB1, 0x7C, 0xFF), RamColor = new(0x34, 0xC7, 0x59);
}

/// <summary>A live resource monitor: CPU, GPU and RAM, each a running line graph with its current %.</summary>
internal sealed class MonitorTile(Hub hub) : GraphTile(hub)
{
    public override string Id => "monitor";
    public override string Name => "Performance graph";
    private readonly List<float> _cpu = [], _gpu = [], _ram = [];

    public override void Draw(Ui ui, SKRect t)
    {
        Hub.Stats.Touch();
        var s = Hub.Stats.Snapshot;
        StartTick();
        Feed(_cpu, s.Cpu);
        Feed(_gpu, s.Gpu);
        Feed(_ram, s.Ram);
        Heading(ui, t, "Performance");

        (string Label, List<float> Series, float Now, SKColor Colour, string Detail)[] rows =
        [
            ("CPU", _cpu, s.Cpu, CpuColor, s.CpuTemp is { } ct ? Prefs.Temp(ct) : $"{s.Cpu:P0}"),
            ("GPU", _gpu, s.Gpu, GpuColor, s.GpuTemp is { } gt ? Prefs.Temp(gt) : $"{s.Gpu:P0}"),
            ("RAM", _ram, s.Ram, RamColor, $"{s.RamUsedGb:0.0}/{s.RamTotalGb:0} GB"),
        ];
        var top = t.Top + 30;
        var rowH = (t.Bottom - 8 - top) / rows.Length;
        for (var i = 0; i < rows.Length; i++)
        {
            var (label, series, now, colour, detail) = rows[i];
            var y = top + i * rowH;
            ui.Text(label, t.Left + 12, y + 10, 40, 10.5f, Theme.Weight.SemiBold, Theme.Dim);
            ui.Text($"{now:P0}", t.Left + 44, y + 10, 46, 10.5f, Theme.Weight.Bold, now > 0.85f ? Bad : Theme.Text);
            ui.Text(detail, t.Right - 12, y + 10, t.Width - 70, 10, Theme.Weight.Regular, Theme.Faint, SKTextAlign.Right);
            Graph(ui, new SKRect(t.Left + 12, y + 14, t.Right - 12, y + rowH - 4), series, colour);
        }
    }
}

/// <summary>Live network throughput: a graph of download and upload, with the current rates.</summary>
internal sealed class NetGraphTile(Hub hub) : GraphTile(hub)
{
    public override string Id => "netgraph";
    public override string Name => "Network graph";
    public override bool WideByDefault => true;
    private readonly List<float> _down = [], _up = [];

    public override void Draw(Ui ui, SKRect t)
    {
        Hub.Stats.Touch();
        var s = Hub.Stats.Snapshot;
        StartTick();
        Feed(_down, (float)s.DownBytesPerSec);
        Feed(_up, (float)s.UpBytesPerSec);
        Heading(ui, t, "Network");

        var peak = Math.Max(1f, Math.Max(_down.DefaultIfEmpty(0).Max(), _up.DefaultIfEmpty(0).Max()));
        var down = _down.Select(v => v / peak).ToList();
        var up = _up.Select(v => v / peak).ToList();

        ui.Text("↓ " + StatsService.Rate(s.DownBytesPerSec), t.Left + 12, t.Top + 42, t.Width / 2 - 14, 12.5f, Theme.Weight.Bold, CpuColor);
        ui.Text("↑ " + StatsService.Rate(s.UpBytesPerSec), t.MidX + 4, t.Top + 42, t.Width / 2 - 14, 12.5f, Theme.Weight.Bold, RamColor);
        var g = new SKRect(t.Left + 12, t.Top + 54, t.Right - 12, t.Bottom - 10);
        Graph(ui, g, down, CpuColor);
        Graph(ui, g, up, RamColor);
    }
}

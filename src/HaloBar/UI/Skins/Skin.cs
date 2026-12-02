using HaloBar.Services;
using SkiaSharp;

namespace HaloBar.UI.Skins;

/// <summary>What a desktop widget needs from a skin: HaloBar's own format or an imported skin package.</summary>
internal interface IDesktopSkin
{
    string Name { get; }
    float Width { get; }
    float Height { get; }
    int UpdateMs { get; }
    bool Card { get; }
    bool Blur { get; }
    void Update(Hub hub);
    void Draw(Ui ui, SKRect r);
}

/// <summary>
/// A custom desktop widget authored as a text file, after the classic desktop-skin format: a few invisible <b>measures</b>
/// (data: cpu, ram, net, time…) and visible <b>meters</b> (text, bar, graph, arc, rectangle, image)
/// laid out on a canvas, with #variables# shared across the file. Parsed from an INI-like skin and
/// drawn into the desktop-widget window, so it gets drag, opacity and resize for free.
/// </summary>
internal sealed class Skin : IDesktopSkin
{
    public string Name { get; set; } = "Skin";
    public float Width { get; set; } = 200;
    public float Height { get; set; } = 120;
    public int UpdateMs { get; set; } = 1000;
    public bool Card { get; set; }          // most skins paint their own look on a transparent window
    public bool Blur { get; set; }          // opt-in Windows acrylic blur behind the skin (default: fully transparent)
    public readonly Dictionary<string, string> Vars = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<SkinMeasure> Measures = [];
    public readonly List<SkinMeter> Meters = [];

    private DateTime _lastUpdate = DateTime.MinValue;

    public SkinMeasure? Measure(string name) => Measures.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Resolves #variables# inside a value (leaves unknown ones as-is).</summary>
    public string Expand(string value)
    {
        if (value.IndexOf('#') < 0) return value;
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '#' && value.IndexOf('#', i + 1) is var end && end > i)
            {
                var key = value[(i + 1)..end];
                sb.Append(Vars.GetValueOrDefault(key, ""));
                i = end;
            }
            else sb.Append(value[i]);
        }
        return sb.ToString();
    }

    public void Update(Hub hub)
    {
        var now = DateTime.Now;
        if (_lastUpdate != DateTime.MinValue && (now - _lastUpdate).TotalMilliseconds < UpdateMs - 10) return;
        _lastUpdate = now;
        foreach (var m in Measures) m.Update(hub, now);
    }

    public void Draw(Ui ui, SKRect r)
    {
        foreach (var meter in Meters) meter.Draw(ui, r, this);
    }

    /// <summary>Hex colour (RRGGBB or RRGGBBAA), or <paramref name="fallback"/>.</summary>
    public static SKColor Colour(string? hex, SKColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        hex = hex.Trim().TrimStart('#');
        if ((hex.Length == 6 || hex.Length == 8) && uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var v))
        {
            if (hex.Length == 6) return new SKColor((byte)(v >> 16), (byte)(v >> 8), (byte)v);
            return new SKColor((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        }
        return fallback;
    }

    // ───────────────────────────── parsing ─────────────────────────────

    // Note: measure types must not collide with meter types (text, rect, bar, line, arc, image) — a
    // section is a measure when its Type is here, a meter otherwise. The literal-text measure is
    // "string" so it doesn't clash with the "text" meter.
    private static readonly HashSet<string> MeasureTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "cpu", "gpu", "ram", "ramused", "cputemp", "gputemp", "netdown", "netup", "disk", "battery",
        "time", "date", "string", "uptime", "temp", "condition", "high", "low", "place", "track", "artist", "playing",
    };

    public static Skin? Parse(string text, string name)
    {
        try
        {
            var skin = new Skin { Name = name };
            string? section = null;
            var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            void Commit()
            {
                if (section == null) return;
                var s = section;
                if (s.Equals("Meta", StringComparison.OrdinalIgnoreCase) || s.Equals(Engine.RmSkin.Header, StringComparison.OrdinalIgnoreCase))
                {
                    skin.Name = opt.GetValueOrDefault("Name", name);
                    if (int.TryParse(opt.GetValueOrDefault("Update"), out var u)) skin.UpdateMs = Math.Clamp(u, 100, 10000);
                    if (float.TryParse(opt.GetValueOrDefault("Width"), out var w)) skin.Width = Math.Clamp(w, 40, 1200);
                    if (float.TryParse(opt.GetValueOrDefault("Height"), out var h)) skin.Height = Math.Clamp(h, 30, 1200);
                    skin.Card = opt.GetValueOrDefault("Card", "0") is "1" or "true";
                    skin.Blur = opt.GetValueOrDefault("Blur", "0") is "1" or "true";
                }
                else if (s.Equals("Variables", StringComparison.OrdinalIgnoreCase))
                    foreach (var (k, val) in opt) skin.Vars[k] = val;
                else
                {
                    var type = opt.GetValueOrDefault("Type", "");
                    if (MeasureTypes.Contains(type))
                        skin.Measures.Add(new SkinMeasure { Name = s, Type = type, Opt = new(opt, StringComparer.OrdinalIgnoreCase) });
                    else if (type.Length > 0)
                        skin.Meters.Add(new SkinMeter { Name = s, Type = type, Opt = new(opt, StringComparer.OrdinalIgnoreCase) });
                }
                opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] is ';' or '#') continue;
                if (line[0] == '[' && line[^1] == ']') { Commit(); section = line[1..^1].Trim(); continue; }
                var eq = line.IndexOf('=');
                if (eq <= 0 || section == null) continue;
                opt[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
            Commit();
            return skin.Meters.Count > 0 ? skin : null;
        }
        catch (Exception ex)
        {
            Log.Write($"Skin '{name}' failed to parse: {ex.Message}");
            return null;
        }
    }
}

/// <summary>One invisible data source in a skin: it holds a current value, a max, text, and a short history.</summary>
internal sealed class SkinMeasure
{
    public string Name = "", Type = "";
    public Dictionary<string, string> Opt = new(StringComparer.OrdinalIgnoreCase);
    public double Value, Max = 1;
    public string Text = "";
    public readonly List<float> History = [];

    public void Update(Hub hub, DateTime now)
    {
        hub.Stats.Touch(); // keep CPU, GPU and network sampling while a skin shows them
        var st = hub.Stats.Snapshot;
        switch (Type.ToLowerInvariant())
        {
            case "cpu": Value = st.Cpu; Max = 1; Text = $"{st.Cpu:P0}"; break;
            case "gpu": Value = st.Gpu; Max = 1; Text = $"{st.Gpu:P0}"; break;
            case "ram": Value = st.Ram; Max = 1; Text = $"{st.RamUsedGb:0.0}/{st.RamTotalGb:0} GB"; break;
            case "ramused": Value = st.RamUsedGb; Max = Math.Max(1, st.RamTotalGb); Text = $"{st.RamUsedGb:0.0} GB"; break;
            case "cputemp": Value = st.CpuTemp ?? 0; Max = 100; Text = st.CpuTemp is { } c ? Prefs.Temp(c) : "—"; break;
            case "gputemp": Value = st.GpuTemp ?? 0; Max = 100; Text = st.GpuTemp is { } g ? Prefs.Temp(g) : "—"; break;
            case "netdown": Value = st.DownBytesPerSec; Max = Math.Max(Max * 0.98, Math.Max(1, Value)); Text = StatsService.Rate(st.DownBytesPerSec); break;
            case "netup": Value = st.UpBytesPerSec; Max = Math.Max(Max * 0.98, Math.Max(1, Value)); Text = StatsService.Rate(st.UpBytesPerSec); break;
            case "battery":
                Value = hub.Power.HasBattery ? hub.Power.Percent : 100; Max = 100;
                Text = hub.Power.HasBattery ? $"{hub.Power.Percent}%" : "AC"; break;
            case "uptime":
                var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
                Text = up.Days > 0 ? $"{up.Days}d {up.Hours}h" : $"{up.Hours}h {up.Minutes}m"; Value = 0; break;
            case "time": Text = now.ToString(Opt.GetValueOrDefault("Format", "HH:mm")); Value = 0; break;
            case "date": Text = now.ToString(Opt.GetValueOrDefault("Format", "ddd d MMM")); Value = 0; break;
            case "string": Text = Opt.GetValueOrDefault("Text", ""); Value = 0; break;
            case "disk":
            {
                var want = Opt.GetValueOrDefault("Drive", "");
                var drives = SystemInfo.Drives();
                var d = (want.Length > 0 ? drives.FirstOrDefault(x => x.Name.StartsWith(want, StringComparison.OrdinalIgnoreCase)) : null) ?? drives.FirstOrDefault();
                if (d != null) { Value = d.Used; Max = 1; Text = $"{SystemInfo.Size(d.Free)} free"; } else { Value = 0; Text = "—"; }
                break;
            }
            case "temp": { var w = hub.Weather.Snapshot; Value = w?.Temperature ?? 0; Max = 50; Text = w != null ? $"{Math.Round(w.Temperature)}°" : "—"; break; }
            case "condition": Text = hub.Weather.Snapshot?.Describe() ?? hub.Weather.Status; Value = 0; break;
            case "high": { var w = hub.Weather.Snapshot; Text = w != null ? $"{Math.Round(w.High)}°" : "—"; Value = 0; break; }
            case "low": { var w = hub.Weather.Snapshot; Text = w != null ? $"{Math.Round(w.Low)}°" : "—"; Value = 0; break; }
            case "place": Text = hub.Weather.Snapshot?.Place ?? ""; Value = 0; break;
            case "track": Text = hub.Media.Snapshot?.Title ?? ""; Value = 0; break;
            case "artist": Text = hub.Media.Snapshot?.Artist ?? ""; Value = 0; break;
            // Empty when nothing is playing, so a Now Playing skin simply vanishes instead of showing "Paused".
            case "playing": Value = hub.Media.Snapshot?.IsPlaying == true ? 1 : 0; Text = hub.Media.Snapshot?.IsPlaying == true ? "Now playing" : ""; break;
        }
        if (Opt.TryGetValue("MaxValue", out var mv) && double.TryParse(mv, out var m) && m > 0) Max = m;
        History.Add((float)(Max > 0 ? Math.Clamp(Value / Max, 0, 1) : 0));
        while (History.Count > 90) History.RemoveAt(0);
    }

    public double Percent => Max > 0 ? Math.Clamp(Value / Max, 0, 1) : 0;

    public string Field(string field) => field.ToLowerInvariant() switch
    {
        "percent" => $"{Percent:P0}",
        "value" => Value.ToString("0.#"),
        _ => Text,
    };
}

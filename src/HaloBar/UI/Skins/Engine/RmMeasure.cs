using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using HaloBar.Services;

namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// One classic skin measure: a number (with min/max for percentages) and, for text measures, a string.
/// Built-in types (Time, CPU, PhysicalMemory, FreeDiskSpace, NetIn/Out, Uptime, Calc, String, Loop,
/// Registry) and the common plugins are answered from HaloBar's own services.
/// </summary>
internal sealed class RmMeasure(RmSkin skin, string name, string kind, string plugin)
{
    public readonly string Name = name;
    public readonly string Kind = kind;
    public readonly string Plugin = plugin;
    public double Value, Min, Max = 1;
    /// <summary>The text value, or null for a number-only measure (formatted by the meter).</summary>
    public string? Str;
    public bool Disabled = skin.Num(name, "Disabled", 0) != 0;
    public bool Paused = skin.Num(name, "Paused", 0) != 0;
    internal RmWebState? Web;
    internal RmLua? Lua;

    private readonly RmSkin _s = skin;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private int _counter, _divCount;
    private bool _updated;
    private double _loop, _netMax = 1, _random = double.NaN;
    private int _loops;
    private bool _loopStarted;
    private readonly Queue<double> _average = new();
    private readonly Dictionary<string, bool> _cond = new();
    private string? _lastText;
    private string? _subsRaw;
    private List<(string From, string To)> _subs = [];
    private DateTime _slowAt = DateTime.MinValue;
    private string? _slowStr;
    private double _slowValue;
    private List<string>? _quoteItems;

    private static readonly HashSet<string> Reported = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True the first time <paramref name="what"/> is reported (skins log from several threads).</summary>
    private static bool FirstReport(string what)
    {
        lock (Reported) return Reported.Add(what);
    }

    public double Percent => Max - Min == 0 ? 0 : Math.Clamp((Value - Min) / (Max - Min), 0, 1);

    private string Opt(string key, string fallback = "") => _s.Opt(Name, key, fallback);
    private double Num(string key, double fallback) => _s.Num(Name, key, fallback);

    public void Update(Hub hub, bool force = false)
    {
        if ((Disabled || Paused) && !force) return;
        var divider = (int)Num("UpdateDivider", _s.DefaultDivider);
        if (_updated && !force)
        {
            if (divider < 0) return;
            if (divider > 1 && ++_divCount % divider != 0) return;
        }
        _counter++;
        var max = double.NaN;
        try { Compute(hub, ref max); }
        catch (Exception ex)
        {
            if (FirstReport(_s.LibraryName + Name)) Log.Write($"Skin {_s.LibraryName}: measure {Name} failed: {ex.Message}");
        }
        Min = Num("MinValue", 0);
        var mv = Opt("MaxValue");
        Max = mv.Length > 0 ? RmSkin.Eval(mv, 1) : double.IsNaN(max) ? 1 : max;
        if (Num("InvertMeasure", 0) != 0) Value = Max - (Value - Min);
        var avg = (int)Num("AverageSize", 0);
        if (avg > 1)
        {
            _average.Enqueue(Value);
            while (_average.Count > avg) _average.Dequeue();
            Value = _average.Average();
        }
        var first = !_updated;
        _updated = true;
        Conditions(first);
    }

    // ───────────────────────────── values ─────────────────────────────

    private void Compute(Hub hub, ref double max)
    {
        var st = SkinPreview.Stats(hub);
        switch (Kind)
        {
            case "time":
            {
                var now = DateTime.Now;
                var tz = Opt("TimeZone");
                if (tz.Length > 0 && !tz.Equals("local", StringComparison.OrdinalIgnoreCase) && RmText.TryNumber(tz, out var hours))
                {
                    now = DateTime.UtcNow.AddHours(hours);
                    if (Num("DaylightSavingTime", 1) != 0 && TimeZoneInfo.Local.IsDaylightSavingTime(DateTime.Now)) now = now.AddHours(1);
                }
                var stamp = (now - new DateTime(1601, 1, 1)).TotalSeconds;
                var fmt = Opt("Format");
                Str = RmText.Strftime(now, fmt.Length > 0 ? fmt : "%H:%M:%S");
                Value = fmt.Length > 0 && RmText.TryNumber(Str, out var n) ? n : stamp;
                break;
            }
            case "cpu":
                Value = st.Cpu * 100;
                max = 100;
                Str = null;
                break;
            case "physicalmemory":
            case "memory":
            case "swapmemory":
            {
                var mem = RmSys.Memory();
                double total, used;
                if (Kind == "physicalmemory") { total = mem.TotalPhys; used = mem.TotalPhys - mem.AvailPhys; }
                else if (Kind == "memory") { total = mem.TotalPage; used = mem.TotalPage - mem.AvailPage; }
                else
                {
                    total = Math.Max(0, mem.TotalPage - mem.TotalPhys);
                    used = Math.Clamp(mem.TotalPage - mem.AvailPage - (mem.TotalPhys - mem.AvailPhys), 0, total);
                }
                Value = Num("Total", 0) != 0 ? total : used;
                max = Math.Max(1, total);
                Str = null;
                break;
            }
            case "freediskspace":
            {
                var drive = Opt("Drive", "C:");
                var d = RmSys.Drive(drive);
                if (Num("Label", 0) != 0) { Str = d?.Label ?? ""; Value = 0; break; }
                if (Num("Type", 0) != 0) { Value = d?.Type ?? 0; Str = null; break; }
                Value = d == null ? 0 : Num("Total", 0) != 0 ? d.Total : d.Free;
                max = Math.Max(1, d?.Total ?? 1);
                Str = null;
                break;
            }
            case "netin":
            case "netout":
            case "nettotal":
                Value = Kind switch { "netin" => st.DownBytesPerSec, "netout" => st.UpBytesPerSec, _ => st.DownBytesPerSec + st.UpBytesPerSec };
                _netMax = Math.Max(_netMax * 0.998, Math.Max(1, Value));
                max = _netMax;
                Str = null;
                break;
            case "uptime":
            {
                var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
                Str = RmText.Uptime(up, Opt("Format", "%4!i!d %3!i!:%2!02i!"), Num("AddDaysToHours", 0) != 0);
                Value = up.TotalSeconds;
                break;
            }
            case "calc":
            {
                if (double.IsNaN(_random) || Num("UpdateRandom", 0) != 0)
                {
                    var lo = Num("LowBound", 0);
                    var hi = Num("HighBound", 100);
                    _random = Math.Floor(lo + Random.Shared.NextDouble() * (hi - lo + 1));
                }
                RmExpr.TryEval(Opt("Formula", "0"), out var v, Ident);
                Value = v;
                Str = null;
                break;
            }
            case "string":
                Str = Opt("String");
                Value = RmText.ParseNumber(Str);
                break;
            case "loop":
            {
                var start = Num("StartValue", 0);
                var end = Num("EndValue", 100);
                var inc = Num("Increment", 1);
                var count = Num("LoopCount", 0);
                if (!_loopStarted) { _loop = start; _loopStarted = true; }
                else
                {
                    _loop += inc;
                    if (inc >= 0 ? _loop > end : _loop < end)
                    {
                        _loops++;
                        _loop = count > 0 && _loops >= count ? end : start;
                    }
                }
                Value = _loop;
                max = Math.Max(start, end);
                Str = null;
                break;
            }
            case "registry":
                Slow(TimeSpan.FromSeconds(2), () =>
                {
                    var hive = Opt("RegHKey", "HKEY_CURRENT_USER").ToUpperInvariant() switch
                    {
                        "HKEY_LOCAL_MACHINE" => Microsoft.Win32.Registry.LocalMachine,
                        "HKEY_CLASSES_ROOT" => Microsoft.Win32.Registry.ClassesRoot,
                        "HKEY_USERS" => Microsoft.Win32.Registry.Users,
                        "HKEY_CURRENT_CONFIG" => Microsoft.Win32.Registry.CurrentConfig,
                        _ => Microsoft.Win32.Registry.CurrentUser,
                    };
                    using var key = hive.OpenSubKey(Opt("RegKey"));
                    var value = key?.GetValue(Opt("RegValue"))?.ToString() ?? "";
                    return (value, RmText.ParseNumber(value));
                });
                break;
            case "plugin":
                ComputePlugin(hub, ref max);
                break;
            // HaloBar's own measures.
            case "weather": Weather(hub, ref max); break;
            case "media": NowPlaying(hub, ref max); break;
            case "battery":
            {
                var p = SkinPreview.Power(hub);
                Str = null;
                switch (Opt("Type", "Percent").ToLowerInvariant())
                {
                    case "charging": Value = p.Charging ? 1 : 0; break;
                    case "pluggedin": Value = p.PluggedIn ? 1 : 0; break;
                    case "hasbattery": Value = p.HasBattery ? 1 : 0; break;
                    case "timeleft":
                        Value = p.TimeLeft?.TotalSeconds ?? 0;
                        Str = p.TimeLeft is { } left ? $"{(int)left.TotalHours}:{left.Minutes:00}" : "";
                        break;
                    default: Value = p.HasBattery ? Math.Max(0, p.Percent) : 100; max = 100; break;
                }
                break;
            }
            case "volume":
                Value = Opt("Type").Equals("Muted", StringComparison.OrdinalIgnoreCase) ? (SkinPreview.Muted(hub) ? 1 : 0) : Math.Round(SkinPreview.Volume(hub) * 100);
                max = 100;
                Str = null;
                break;
            case "gpu":
                Value = st.Gpu * 100;
                max = 100;
                Str = null;
                break;
            case "cputemp":
            case "gputemp":
            {
                var t = Kind == "cputemp" ? st.CpuTemp : st.GpuTemp;
                Value = t ?? 0;
                max = 100;
                Str = t is { } c ? $"{Math.Round(c)}°" : "—";
                break;
            }
            case "ram":
            {
                var mem = RmSys.Memory();
                var total = hub != null && mem.TotalPhys > 0 ? mem.TotalPhys : st.RamTotalGb * 1073741824.0;
                Value = hub != null && mem.TotalPhys > 0 ? mem.TotalPhys - mem.AvailPhys : st.RamUsedGb * 1073741824.0;
                max = Math.Max(1, total);
                Str = null;
                break;
            }
            case "disk":
            {
                var d = RmSys.Drive(Opt("Drive", "C:"));
                Value = d == null ? 0 : d.Total - d.Free;
                max = Math.Max(1, d?.Total ?? 1);
                Str = null;
                break;
            }
            case "network":
            {
                var type = Opt("Type", "Down").ToLowerInvariant();
                Value = type switch { "up" => st.UpBytesPerSec, "total" => st.DownBytesPerSec + st.UpBytesPerSec, _ => st.DownBytesPerSec };
                _netMax = Math.Max(_netMax * 0.998, Math.Max(1, Value));
                max = _netMax;
                Str = null;
                break;
            }
            case "audio":
            {
                // HaloBar's own: Band=N of Bands (default 16), or the overall level.
                if (hub == null && !RmAudio.Testing) Value = SamplePeak(Has("Band") ? Num("Band", 0) : -1);
                // Quick to rise, slow to fall (Attack/Decay in ms): the bounce smooth visualizers have.
                else if (Has("Band"))
                    Value = Smooth(RmAudio.Band((int)Num("Band", 0), (int)Num("Bands", 16), Num("FreqMin", 30), Num("FreqMax", 16000), Num("Sensitivity", 35)),
                        Num("Attack", 20), Num("Decay", 220));
                else Value = Smooth(RmAudio.Rms(Num("Gain", 2.5)), Num("Attack", 20), Num("Decay", 220));
                max = 1;
                Str = null;
                break;
            }
            case "calendar": Calendar(); break;
            case "script":
            {
                Lua ??= new RmLua(_s, this);
                Lua.Update(out var value, out var text);
                Value = value;
                Str = text;
                break;
            }
            default:
                Unsupported("Measure=" + Kind);
                break;
        }
    }

    private bool Has(string key) => _s.Has(Name, key);

    /// <summary>
    /// AudioLevel: the PC's sound. A child measure (Parent=…) reads its parent's FFT settings:
    /// Type=Band with BandIdx of Bands, Type=FFT with FFTIdx, or Type=RMS / Peak for the level.
    /// </summary>
    private void AudioLevel(Hub? hub)
    {
        var type = Opt("Type", "RMS").ToUpperInvariant();
        var parent = Opt("Parent");
        string P(string key, string fallback) => _s.Opt(parent.Length > 0 ? parent : Name, key, fallback);
        double PN(string key, double fallback) => RmSkin.Eval(P(key, ""), fallback);
        if (hub == null && !RmAudio.Testing)
        {
            Value = SamplePeak(type == "BAND" ? Num("BandIdx", 0) : -1);
            return;
        }
        var sensitivity = PN("Sensitivity", 35);
        var fft = (int)PN("FFTSize", 4096);
        var target = type switch
        {
            "BAND" => RmAudio.Band((int)Num("BandIdx", 0), (int)PN("Bands", 10), PN("FreqMin", 20), PN("FreqMax", 20000), sensitivity, fft),
            "FFT" => RmAudio.Bin((int)Num("FFTIdx", 0), sensitivity, fft),
            "PEAK" => RmAudio.Peak(PN("PeakGain", 1)),
            _ => RmAudio.Rms(PN("RMSGain", 1)),
        };
        Value = Smooth(target, PN("FFTAttack", 0), PN("FFTDecay", 0));
    }

    private double _smooth;
    private long _smoothAt;

    /// <summary>Eases toward a new level: attack and decay in milliseconds (0 = at once).</summary>
    private double Smooth(double target, double attackMs = 0, double decayMs = 120)
    {
        var now = Environment.TickCount64;
        var dt = Math.Clamp(now - _smoothAt, 1, 1000);
        _smoothAt = now;
        var tau = target > _smooth ? attackMs : decayMs;
        _smooth = tau <= 0 ? target : _smooth + (target - _smooth) * (1 - Math.Exp(-dt / tau));
        return _smooth;
    }

    /// <summary>Sample sound for previews (no app running): a moving level, varied per band.</summary>
    private static double SamplePeak(double band)
    {
        var peak = SkinPreview.Peak(null);
        if (band < 0) return peak;
        var t = Environment.TickCount64 / 1000.0;
        return Math.Clamp(peak * (1.3 - band * 0.004) * (0.55 + 0.45 * Math.Sin(t * (2.1 + band * 0.37) + band * 1.7)), 0, 1);
    }

    /// <summary>Measure=Weather, Type = Temperature | High | Low | Condition | Code | IsDay | Place | Unit | Sunrise | Sunset | UV.</summary>
    private void Weather(Hub? hub, ref double max)
    {
        var w = SkinPreview.Weather(hub);
        var type = Opt("Type", "Temperature").ToLowerInvariant();
        Str = null;
        Value = 0;
        if (w == null)
        {
            Str = type is "code" or "isday" or "uv" ? null : type is "temperature" or "high" or "low" ? "—" : "";
            return;
        }
        static string Deg(double t) => $"{Math.Round(t)}°";
        switch (type)
        {
            case "high": Value = w.High; Str = Deg(w.High); break;
            case "low": Value = w.Low; Str = Deg(w.Low); break;
            case "condition": Str = w.Describe(); break;
            case "code": Value = w.Code; max = 99; break;
            case "isday": Value = w.IsDay ? 1 : 0; break;
            case "place": Str = w.Place; break;
            case "unit": Str = w.Unit; break;
            case "uv": Value = w.Uv; max = 11; break;
            case "sunrise":
            case "sunset":
            {
                var at = type == "sunrise" ? w.Sunrise : w.Sunset;
                Str = at is { } t ? RmText.Strftime(t, Opt("Format", "%H:%M")) : "";
                Value = at?.TimeOfDay.TotalSeconds ?? 0;
                break;
            }
            default: Value = w.Temperature; Str = Deg(w.Temperature); max = w.Fahrenheit ? 120 : 50; break;
        }
    }

    /// <summary>
    /// Measure=Calendar for month grids. Cell = 1..42 (week rows): the day number in that cell (Value 1 for
    /// today, 0 for other days, -1 outside this month; ShowOther=1 shows those days too). Type=Header with
    /// Cell = 1..7 gives the short weekday names. FirstDay = Monday (default) or Sunday.
    /// </summary>
    private void Calendar()
    {
        var now = DateTime.Now;
        var firstDay = Opt("FirstDay", "Monday").StartsWith("s", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        var cell = (int)Num("Cell", 1);
        if (Opt("Type").Equals("Header", StringComparison.OrdinalIgnoreCase))
        {
            var index = (cell - 1 + firstDay) % 7;
            Str = CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames[index];
            Value = index == (int)now.DayOfWeek ? 1 : 0;
            return;
        }
        var first = new DateTime(now.Year, now.Month, 1);
        var offset = ((int)first.DayOfWeek - firstDay + 7) % 7;
        if (Opt("Type").Equals("TodayCell", StringComparison.OrdinalIgnoreCase))
        {
            Value = offset + now.Day;
            Str = null;
            return;
        }
        var day = cell - offset;
        if (day >= 1 && day <= DateTime.DaysInMonth(now.Year, now.Month))
        {
            Str = day.ToString(Inv);
            Value = day == now.Day ? 1 : 0;
        }
        else
        {
            Str = Num("ShowOther", 0) != 0 ? first.AddDays(day - 1).Day.ToString(Inv) : "";
            Value = -1;
        }
    }

    private void Unsupported(string what)
    {
        Str = "";
        Value = 0;
        if (FirstReport(what)) Log.Write($"Skins: {what} isn't supported; measures using it stay empty (skin {_s.LibraryName})");
    }

    /// <summary>For values that are slow to read: refresh at most every <paramref name="every"/>.</summary>
    private void Slow(TimeSpan every, Func<(string Str, double Value)> read)
    {
        if (DateTime.Now - _slowAt >= every)
        {
            _slowAt = DateTime.Now;
            try { (_slowStr, _slowValue) = read(); }
            catch { (_slowStr, _slowValue) = ("", 0); }
        }
        Str = _slowStr;
        Value = _slowValue;
    }

    private double? Ident(string id)
    {
        if (id.Equals("Counter", StringComparison.OrdinalIgnoreCase)) return _counter;
        if (id.Equals("Random", StringComparison.OrdinalIgnoreCase)) return _random;
        return _s.MeasureValue(id);
    }

    private void ComputePlugin(Hub hub, ref double max)
    {
        switch (Plugin)
        {
            case "nowplaying":
            case "webnowplaying":
            case "spotifyplugin":
                NowPlaying(hub, ref max);
                break;
            case "powerplugin":
            {
                var p = SkinPreview.Power(hub);
                var pct = p.HasBattery ? Math.Max(0, p.Percent) : 100;
                Str = null;
                switch (Opt("PowerState", "PERCENT").ToUpperInvariant())
                {
                    case "ACLINE": Value = p.PluggedIn || !p.HasBattery ? 1 : 0; break;
                    case "STATUS": Value = !p.HasBattery ? 0 : p.Charging ? 1 : pct < 5 ? 2 : pct < 33 ? 3 : 4; max = 4; break;
                    case "STATUS2": Value = !p.HasBattery ? 0 : p.Charging ? 1 : 2; break;
                    case "LIFETIME":
                        Value = p.TimeLeft?.TotalSeconds ?? 0;
                        Str = p.TimeLeft is { } left ? $"{(int)left.TotalHours}:{left.Minutes:00}" : "Unknown";
                        break;
                    case "MHZ": case "HZ": Value = 0; break;
                    default: Value = pct; max = 100; break;
                }
                break;
            }
            case "sysinfo":
                SysInfo(ref max);
                break;
            case "recyclemanager":
            {
                var (count, size) = RmSys.RecycleBin();
                Value = Opt("RecycleType", "COUNT").Equals("SIZE", StringComparison.OrdinalIgnoreCase) ? size : count;
                Str = null;
                break;
            }
            case "usagemonitor":
            {
                var alias = Opt("Alias").ToUpperInvariant();
                var st = SkinPreview.Stats(hub);
                Value = alias switch
                {
                    "CPU" => st.Cpu * 100,
                    "RAM" or "MEMORY" => st.Ram * 100,
                    "GPU" => st.Gpu * 100,
                    "NETWORK" => st.DownBytesPerSec + st.UpBytesPerSec,
                    _ => 0,
                };
                max = alias == "NETWORK" ? Math.Max(1, _netMax = Math.Max(_netMax * 0.998, Value)) : 100;
                Str = null;
                break;
            }
            case "audiolevel":
                AudioLevel(hub);
                max = 1;
                Str = null;
                break;
            case "win7audioplugin":
                Value = SkinPreview.Muted(hub) ? -1 : Math.Round(SkinPreview.Volume(hub) * 100);
                max = 100;
                Str = null;
                break;
            case "coretemp":
                Value = SkinPreview.Stats(hub).CpuTemp ?? 0;
                max = 100;
                Str = null;
                break;
            case "webparser":
                RmWeb.Update(this, _s, hub);
                break;
            case "quoteplugin":
                Quote();
                break;
            case "mediakey":
                Value = 0;
                Str = "";
                break;
            default:
                Unsupported($"Plugin {Plugin}");
                break;
        }
    }

    internal const string CoverToken = RmImages.CoverPrefix;

    private void NowPlaying(Hub hub, ref double max)
    {
        var m = SkinPreview.Media(hub);
        var type = (Opt("PlayerType") is { Length: > 0 } pt ? pt : Opt("Type")).ToUpperInvariant();
        static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
        var pos = m?.LivePosition ?? TimeSpan.Zero;
        var dur = m?.Duration ?? TimeSpan.Zero;
        Str = null;
        Value = 0;
        switch (type)
        {
            case "TITLE": case "TRACKNAME": case "TRACK": Str = m?.Title ?? ""; break;
            case "ARTIST": case "ARTISTNAME": Str = m?.Artist ?? ""; break;
            case "ALBUM": case "ALBUMNAME": Str = ""; break;
            case "PLAYER": Str = m?.SourceApp ?? ""; break;
            case "COVER": case "ALBUMART": case "COVERPATH":
                Str = m?.Artwork != null ? $"{CoverToken}{(m.Title + m.Artist).GetHashCode():x}" : "";
                break;
            case "DURATION": case "LENGTH": Value = dur.TotalSeconds; Str = Clock(dur); max = Math.Max(1, dur.TotalSeconds); break;
            case "POSITION": Value = Math.Floor(pos.TotalSeconds); Str = Clock(pos); max = Math.Max(1, dur.TotalSeconds); break;
            case "PROGRESS": Value = dur.TotalSeconds > 0 ? Math.Clamp(pos.TotalSeconds / dur.TotalSeconds * 100, 0, 100) : 0; max = 100; break;
            case "STATE": case "PLAYING": Value = m == null ? 0 : m.IsPlaying ? 1 : 2; max = 2; break;
            case "STATUS": Value = m != null ? 1 : 0; break;
            case "VOLUME": Value = Math.Round(SkinPreview.Volume(hub) * 100); max = 100; break;
            case "FILE": case "GENRE": case "LYRICS": case "YEAR": Str = ""; break;
            default: Value = 0; break;
        }
    }

    private void SysInfo(ref double max)
    {
        var type = Opt("SysInfoType").ToUpperInvariant();
        Str = null;
        Value = 0;
        switch (type)
        {
            case "COMPUTER_NAME": case "HOST_NAME": Str = Environment.MachineName; break;
            case "USER_NAME": Str = Environment.UserName; break;
            case "OS_VERSION": Str = "Windows " + (Environment.OSVersion.Version.Build >= 22000 ? "11" : "10"); break;
            case "OS_BITS": Value = Environment.Is64BitOperatingSystem ? 64 : 32; break;
            case "NUM_MONITORS": Value = HaloBar.Platform.Monitors.All().Count; break;
            case "SCREEN_SIZE": { var (w, h) = RmSys.Screen(); Str = $"{w} x {h}"; break; }
            case "DOMAIN_NAME": case "DOMAIN_WORKGROUP": Str = Environment.UserDomainName; break;
            case "INTERNET_CONNECTIVITY": case "LAN_CONNECTIVITY":
                Slow(TimeSpan.FromSeconds(5), () => ("", NetworkInterface.GetIsNetworkAvailable() ? 1 : -1));
                break;
            case "IP_ADDRESS":
                Slow(TimeSpan.FromSeconds(30), () =>
                {
                    var ip = NetworkInterface.GetAllNetworkInterfaces()
                        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                        .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.Address.ToString() ?? "";
                    return (ip, 0);
                });
                break;
            default: Str = ""; break;
        }
    }

    private void Quote()
    {
        var path = _s.ResolvePath(Opt("PathName"));
        if (_quoteItems == null)
        {
            _quoteItems = [];
            try
            {
                if (Directory.Exists(path))
                {
                    var filters = Opt("FileFilter", "*").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    var option = Num("Subfolders", 0) != 0 ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                    foreach (var f in filters.Length == 0 ? ["*"] : filters) _quoteItems.AddRange(Directory.EnumerateFiles(path, f, option).Take(5000));
                }
                else if (File.Exists(path))
                {
                    var sep = Opt("Separator", "\n");
                    _quoteItems.AddRange(RmText.ReadFile(path).Split(sep == "\n" ? "\n" : sep).Select(l => l.Trim()).Where(l => l.Length > 0));
                }
            }
            catch { /* unreadable: no quotes */ }
        }
        Str = _quoteItems.Count > 0 ? _quoteItems[Random.Shared.Next(_quoteItems.Count)] : "";
        Value = 0;
    }

    // ───────────────────────────── text ─────────────────────────────

    /// <summary>The value as a String meter shows it (NumOfDecimals, AutoScale, Scale, Percentual), after Substitute.</summary>
    public string Text(int decimals = -1, string autoScale = "0", double scale = 1, bool percentual = false)
    {
        var s = Str ?? RmText.Number(percentual ? Percent * 100 : Value / (scale == 0 ? 1 : scale), decimals, autoScale);
        return Substitute(s);
    }

    /// <summary>The value a [MeasureName] section variable gives.</summary>
    public string SectionValue() => Substitute(Str ?? Value.ToString("0.#####", Inv));

    private string Substitute(string s)
    {
        var raw = _s.Raw(Name, "Substitute");
        if (raw == null) return s;
        var resolved = _s.ExpandVars(raw);
        if (!ReferenceEquals(resolved, _subsRaw) && resolved != _subsRaw)
        {
            _subsRaw = resolved;
            _subs = RmText.ParseSubstitute(resolved);
        }
        return RmText.Substitute(s, _subs, Num("RegExpSubstitute", 0) != 0);
    }

    // ───────────────────────────── actions ─────────────────────────────

    private void Conditions(bool first)
    {
        Edge("IfAboveValue", "IfAboveAction", v => Value > v);
        Edge("IfBelowValue", "IfBelowAction", v => Value < v);
        Edge("IfEqualValue", "IfEqualAction", v => (long)Value == (long)v);

        var always = Num("IfConditionMode", 0) != 0;
        for (var n = 1; n < 100; n++)
        {
            var suffix = n == 1 ? "" : n.ToString(Inv);
            if (!_s.Has(Name, "IfCondition" + suffix)) break;
            var ok = RmExpr.TryEval(Opt("IfCondition" + suffix), out var v, Ident) && v != 0;
            var key = "if" + n;
            if (always || !_cond.TryGetValue(key, out var was) || was != ok)
                _s.Bang(Opt((ok ? "IfTrueAction" : "IfFalseAction") + suffix), null);
            _cond[key] = ok;
        }

        var matchAlways = Num("IfMatchMode", 0) != 0;
        for (var n = 1; n < 100; n++)
        {
            var suffix = n == 1 ? "" : n.ToString(Inv);
            if (!_s.Has(Name, "IfMatch" + suffix)) break;
            bool ok;
            try { ok = Regex.IsMatch(SectionValue(), RmText.Pcre(Opt("IfMatch" + suffix)), RegexOptions.None, TimeSpan.FromMilliseconds(200)); }
            catch { ok = false; }
            var key = "match" + n;
            if (matchAlways || !_cond.TryGetValue(key, out var was) || was != ok)
                _s.Bang(Opt((ok ? "IfMatchAction" : "IfNotMatchAction") + suffix), null);
            _cond[key] = ok;
        }

        var text = Str ?? Value.ToString("0.#####", Inv);
        if (!first && text != _lastText) _s.Bang(Opt("OnChangeAction"), null);
        _lastText = text;
        if (_s.Has(Name, "OnUpdateAction")) _s.Bang(Opt("OnUpdateAction"), null);

        void Edge(string valueKey, string actionKey, Func<double, bool> test)
        {
            if (!_s.Has(Name, valueKey) || !_s.Has(Name, actionKey)) return;
            var on = test(Num(valueKey, 0));
            var was = _cond.GetValueOrDefault(valueKey);
            if (on && !was) _s.Bang(Opt(actionKey), null);
            _cond[valueKey] = on;
        }
    }

    /// <summary>!CommandMeasure: plugin commands (PlayPause, Next, OpenBin, Update, …).</summary>
    public void Command(string command)
    {
        var hub = _s.Hub;
        if (hub == null) return;
        var words = command.Trim().Split(' ', 2, StringSplitOptions.TrimEntries);
        var verb = words[0].ToLowerInvariant();
        var arg = words.Length > 1 ? words[1] : "";
        switch (Plugin)
        {
            case "nowplaying":
            case "webnowplaying":
            case "spotifyplugin":
            case "mediakey":
            {
                var media = hub.Media;
                var playing = media.Snapshot?.IsPlaying == true;
                switch (verb)
                {
                    case "playpause": media.TogglePlayPause(); break;
                    case "play": if (!playing) media.TogglePlayPause(); break;
                    case "pause": case "stop": if (playing) media.TogglePlayPause(); break;
                    case "next": media.Next(); break;
                    case "previous": case "prev": media.Previous(); break;
                    case "setposition":
                        if (media.Snapshot is { Duration.TotalSeconds: > 0 } snap && RmText.TryNumber(arg.TrimStart('+'), out var pct))
                        {
                            var target = arg.StartsWith('+') || arg.StartsWith('-')
                                ? snap.LivePosition.TotalSeconds + snap.Duration.TotalSeconds * pct / 100
                                : snap.Duration.TotalSeconds * pct / 100;
                            media.Seek(TimeSpan.FromSeconds(Math.Clamp(target, 0, snap.Duration.TotalSeconds)));
                        }
                        break;
                    case "setvolume": SetVolume(hub, arg); break;
                    case "volumeup": hub.Volume.Nudge(0.05f); break;
                    case "volumedown": hub.Volume.Nudge(-0.05f); break;
                    case "volumemute": case "togglemute": hub.Volume.ToggleMute(); break;
                }
                break;
            }
            case "win7audioplugin":
                switch (verb)
                {
                    case "togglemute": hub.Volume.ToggleMute(); break;
                    case "changevolume": if (RmText.TryNumber(arg, out var d)) hub.Volume.Nudge((float)(d / 100)); break;
                    case "setvolume": SetVolume(hub, arg); break;
                }
                break;
            case "recyclemanager":
                switch (verb)
                {
                    case "openbin": hub.Open("shell:RecycleBinFolder"); break;
                    // Always with Windows' own "are you sure" (never the silent variant).
                    case "emptybin": case "emptybinsilent": RmSys.EmptyRecycleBin(); break;
                }
                break;
            case "webparser":
                if (verb is "update" or "reset" && Web != null) Web.NextAt = DateTime.MinValue;
                break;
        }
        if (Kind == "loop" && verb == "reset") _loopStarted = false;
        if (Kind == "script") Lua?.Run(command);
    }

    private static void SetVolume(Hub hub, string arg)
    {
        if (!RmText.TryNumber(arg.TrimStart('+'), out var v)) return;
        var target = arg.StartsWith('+') || arg.StartsWith('-') ? hub.Volume.Volume + v / 100 : v / 100;
        hub.Volume.Nudge((float)(Math.Clamp(target, 0, 1) - hub.Volume.Volume));
    }
}

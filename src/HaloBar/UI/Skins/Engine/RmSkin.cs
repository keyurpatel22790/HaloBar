using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using HaloBar.Services;
using SkiaSharp;

namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// An imported skin (.ini) running inside a HaloBar desktop widget. It reads the file as classic skin
/// does (variables, @Include, MeterStyle, formulas, relative positions), updates its measures on
/// the skin's Update pace, lays out and draws its meters, and runs the common !bangs from mouse
/// actions and IfConditions. Plugin DLLs never load: the popular ones are rebuilt on HaloBar's own
/// services (NowPlaying, WebParser, SysInfo, PowerPlugin, RecycleManager, …), and Lua isn't run.
/// </summary>
internal sealed class RmSkin : IDesktopSkin
{
    public string Name { get; }
    public float Width { get; private set; } = 40;
    public float Height { get; private set; } = 30;
    public int UpdateMs { get; private set; } = 1000;
    public bool Card => false;
    public bool Blur => false;
    /// <summary>Set when an action changed what shows (hover, a bang) so the widget redraws now.</summary>
    public bool Dirty { get; set; }

    public string LibraryName { get; }
    public string File { get; }
    public string Folder { get; }
    public string Config { get; }
    public string RootFolder { get; }
    public IReadOnlyList<string> Files => _ini.Files;
    internal IReadOnlyList<string> FontFolders => _fontFolders;
    internal int DefaultDivider { get; }
    internal int Tick { get; private set; }
    internal Hub? Hub { get; private set; }
    /// <summary>The pointer in skin coordinates during this frame (null when it's elsewhere).</summary>
    internal SKPoint? Cursor { get; private set; }

    internal readonly List<RmMeasure> Measures = [];
    internal readonly List<RmMeter> Meters = [];
    private readonly Dictionary<string, RmMeasure> _measures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RmMeter> _meters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _builtins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _overrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _fontFolders = [];
    private readonly RmIni _ini = new();
    private readonly HashSet<string> _hovered = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _updateOnce;
    private DateTime _lastUpdate = DateTime.MinValue;
    private Ui? _ui;

    private static readonly HashSet<string> Reported = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True the first time <paramref name="what"/> is reported (skins log from several threads).</summary>
    private static bool FirstReport(string what)
    {
        lock (Reported) return Reported.Add(what);
    }
    /// <summary>The header section name of the classic skin format (HaloBar reads it like [HaloBar]).</summary>
    public const string Header = "Rain" + "meter";
    private const string LegacyBangPrefix = "rain" + "meter";

    private static readonly string[] Reserved = [Header, "HaloBar", "Variables", "Metadata"];
    /// <summary>"hb:" for a HaloBar suite, "rm:" for an imported classic skin skin.</summary>
    public string Prefix { get; }

    public RmSkin(string libraryName, string file, string skinsRoot, string? text = null)
    {
        LibraryName = libraryName;
        File = Path.GetFullPath(file);
        Folder = Path.GetDirectoryName(File)! + "\\";
        skinsRoot = Path.GetFullPath(skinsRoot).TrimEnd('\\');
        Config = Path.GetRelativePath(skinsRoot, Folder.TrimEnd('\\'));
        var root = Config.Split('\\')[0];
        RootFolder = Path.Combine(skinsRoot, root) + "\\";
        Name = RmLibrary.Label(libraryName);
        Prefix = RmLibrary.Handles(libraryName) ? libraryName[..3].ToLowerInvariant() : RmLibrary.Suite;

        // A HaloBar suite keeps its shared files in Assets; an imported skin in @Resources.
        var assets = Directory.Exists(RootFolder + "Assets") || (Prefix == RmLibrary.Suite && !Directory.Exists(RootFolder + "@Resources")) ? "Assets" : "@Resources";
        _builtins["@"] = RootFolder + assets + "\\";
        _builtins["CURRENTPATH"] = Folder;
        _builtins["CURRENTFILE"] = Path.GetFileName(File);
        _builtins["CURRENTCONFIG"] = Config;
        _builtins["ROOTCONFIG"] = root;
        _builtins["ROOTCONFIGPATH"] = RootFolder;
        _builtins["SKINSPATH"] = skinsRoot + "\\";
        _builtins["SETTINGSPATH"] = skinsRoot + "\\";
        _builtins["PROGRAMPATH"] = AppContext.BaseDirectory;
        _builtins["PROGRAMDRIVE"] = Path.GetPathRoot(AppContext.BaseDirectory) ?? "C:";
        _builtins["ADDONSPATH"] = skinsRoot + "\\";
        _builtins["PLUGINSPATH"] = skinsRoot + "\\";
        _builtins["CRLF"] = "\n";
        var (sw, sh) = RmSys.Screen();
        var work = RmSys.WorkArea();
        foreach (var prefix in new[] { "", "P", "V" })
        {
            _builtins[prefix + "SCREENAREAX"] = "0";
            _builtins[prefix + "SCREENAREAY"] = "0";
            _builtins[prefix + "SCREENAREAWIDTH"] = sw.ToString(CultureInfo.InvariantCulture);
            _builtins[prefix + "SCREENAREAHEIGHT"] = sh.ToString(CultureInfo.InvariantCulture);
            _builtins[prefix + "WORKAREAX"] = work.Left.ToString(CultureInfo.InvariantCulture);
            _builtins[prefix + "WORKAREAY"] = work.Top.ToString(CultureInfo.InvariantCulture);
            _builtins[prefix + "WORKAREAWIDTH"] = work.Width.ToString(CultureInfo.InvariantCulture);
            _builtins[prefix + "WORKAREAHEIGHT"] = work.Height.ToString(CultureInfo.InvariantCulture);
        }
        _builtins["CURRENTCONFIGX"] = "0";
        _builtins["CURRENTCONFIGY"] = "0";
        _builtins["CURRENTCONFIGWIDTH"] = "0";
        _builtins["CURRENTCONFIGHEIGHT"] = "0";

        if (text != null) _ini.Parse(text, Folder, s => ExpandVars(s));
        else _ini.Read(File, s => ExpandVars(s));
        // HaloBar's own files open with [HaloBar]; it means what [classic skin] does.
        if (_ini.Sections.TryGetValue("HaloBar", out var own))
            foreach (var (k, v) in own) _ini.Section(Header).TryAdd(k, v);

        _fontFolders.Add(RootFolder + "Assets\\Fonts");
        _fontFolders.Add(RootFolder + "@Resources\\Fonts");
        foreach (var key in new[] { "LocalFont", "LocalFont1", "LocalFont2", "LocalFont3", "LocalFont4", "LocalFont5" })
        {
            var font = Opt(RmSkin.Header, key);
            if (font.Length == 0) continue;
            var dir = Path.GetDirectoryName(Path.IsPathRooted(font) ? font : Path.Combine(Folder, font));
            if (dir != null && !_fontFolders.Contains(dir, StringComparer.OrdinalIgnoreCase)) _fontFolders.Add(dir);
        }

        var update = Num(RmSkin.Header, "Update", 1000);
        _updateOnce = update < 0;
        // Drawn at most 60 times a second; faster steps run on the skin's own thread (below).
        UpdateMs = _updateOnce ? 1000 : (int)Math.Clamp(update, 16, 10000);
        // A skin can ask for faster updates than frames are drawn (a visualizer's 15 ms): those run as
        // extra steps before each frame, so anything that moves step by step keeps its own speed.
        _stepMs = _updateOnce ? 1000 : Math.Clamp(update, 10, 10000);
        DefaultDivider = (int)Num(RmSkin.Header, "DefaultUpdateDivider", 1);

        foreach (var section in _ini.Order)
        {
            if (Reserved.Contains(section, StringComparer.OrdinalIgnoreCase)) continue;
            var measure = Opt(section, "Measure");
            var meter = Opt(section, "Meter");
            if (measure.Length > 0)
            {
                var kind = measure.Trim().ToLowerInvariant();
                var plugin = "";
                if (kind == "plugin")
                {
                    plugin = Path.GetFileNameWithoutExtension(Opt(section, "Plugin").Trim().Replace('/', '\\')).ToLowerInvariant();
                }
                var m = new RmMeasure(this, section, kind, plugin);
                Measures.Add(m);
                _measures[section] = m;
            }
            else if (meter.Length > 0)
            {
                var m = new RmMeter(this, section, meter.Trim().ToLowerInvariant());
                Meters.Add(m);
                _meters[section] = m;
            }
        }
    }

    // ───────────────────────────── values ─────────────────────────────

    public RmMeasure? Measure(string name) => _measures.GetValueOrDefault(name.Trim());
    public RmMeter? Meter(string name) => _meters.GetValueOrDefault(name.Trim());

    private string? Lookup(string key)
    {
        if (_overrides.TryGetValue(key, out var v)) return v;
        if (_ini.Get("Variables", key) is { } raw) return RmIni.Unquote(raw);
        return _builtins.GetValueOrDefault(key);
    }

    /// <summary>A variable's value with its own variables resolved, or null when there's no such variable.</summary>
    internal string? Variable(string name) => Lookup(name) is { } v ? ExpandVars(v) : null;

    /// <summary>Replaces #Variables# (and #*Escaped*#) in <paramref name="s"/>.</summary>
    internal string ExpandVars(string s, int depth = 0)
    {
        if (s.IndexOf('#') < 0 || depth > 8) return s;
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '#' && s.IndexOf('#', i + 1) is var end && end > i + 1)
            {
                var key = s[(i + 1)..end];
                if (key.Length > 2 && key[0] == '*' && key[^1] == '*')
                {
                    sb.Append('#').Append(key[1..^1]).Append('#');
                    i = end;
                    continue;
                }
                if (key.IndexOf('\n') < 0 && Lookup(key) is { } value)
                {
                    sb.Append(ExpandVars(value, depth + 1));
                    i = end;
                    continue;
                }
            }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static readonly Regex SectionVar = new(@"\[([#&\\]?)([^\[\]\r\n]+)\]", RegexOptions.Compiled);

    /// <summary>Replaces section variables: [Measure], [Measure:1], [Measure:%], [Meter:W], [#Var], [\x2B].</summary>
    internal string SectionVars(string s)
    {
        if (s.IndexOf('[') < 0) return s;
        // Where the section variables sit in a text never changes, only what they stand for: find them
        // once per text and fill them in on each frame (a visualizer resolves hundreds a frame).
        var first = FillTemplate(s);
        if (ReferenceEquals(first, s) || first == s || first.IndexOf('[') < 0) return first;
        s = first;
        for (var pass = 1; pass < 3 && s.IndexOf('[') >= 0; pass++)
        {
            var next = SectionVar.Replace(s, m => ResolveSection(m.Groups[1].Value, m.Groups[2].Value) ?? m.Value);
            if (next == s) break;
            s = next;
        }
        return s;
    }

    private readonly Dictionary<string, (string Literal, string? Prefix, string? Body)[]> _templates = new(StringComparer.Ordinal);

    private string FillTemplate(string s)
    {
        (string Literal, string? Prefix, string? Body)[]? parts;
        lock (_templates)
        if (!_templates.TryGetValue(s, out parts))
        {
            var list = new List<(string, string?, string?)>();
            var at = 0;
            foreach (System.Text.RegularExpressions.Match m in SectionVar.Matches(s))
            {
                list.Add((s[at..m.Index], m.Groups[1].Value, m.Groups[2].Value));
                at = m.Index + m.Length;
            }
            if (list.Count == 0) parts = [];
            else
            {
                list.Add((s[at..], null, null));
                parts = [.. list];
            }
            if (_templates.Count > 4096) _templates.Clear(); // texts built on the fly (scripts) can't pile up
            _templates[s] = parts;
        }
        if (parts.Length == 0) return s;
        var sb = new StringBuilder(s.Length + 16);
        foreach (var (literal, prefix, body) in parts)
        {
            sb.Append(literal);
            if (prefix == null) continue;
            sb.Append(ResolveSection(prefix, body!) ?? "[" + prefix + body + "]");
        }
        return sb.ToString();
    }

    private string? ResolveSection(string prefix, string body)
    {
        var inv = CultureInfo.InvariantCulture;
        switch (prefix)
        {
            case "#": return Lookup(body) is { } v ? ExpandVars(v) : null;
            case "&":
            {
                // [&ScriptMeasure:Function(args)]: what the script's function returns.
                var colonAt = body.IndexOf(':');
                return colonAt > 0 && Measure(body[..colonAt]) is { Lua: { } lua } ? lua.Evaluate(body[(colonAt + 1)..]) : null;
            }
            case "\\":
                try
                {
                    var code = body.StartsWith('x') || body.StartsWith('X') ? Convert.ToInt32(body[1..], 16) : int.Parse(body, inv);
                    return char.ConvertFromUtf32(code);
                }
                catch { return null; }
        }
        var colon = body.IndexOf(':');
        var name = (colon < 0 ? body : body[..colon]).Trim();
        var param = colon < 0 ? null : body[(colon + 1)..].Trim();
        if (Measure(name) is { } measure)
        {
            if (param == null) return measure.SectionValue();
            if (param.Length == 0) return measure.Value.ToString("0.#####", inv);
            if (int.TryParse(param, out var decimals)) return measure.Value.ToString("F" + Math.Clamp(decimals, 0, 10), inv);
            if (param == "%") return (measure.Percent * 100).ToString("0.#####", inv);
            if (param.StartsWith('/') && RmText.TryNumber(param[1..], out var div) && div != 0) return (measure.Value / div).ToString("0.#####", inv);
            return param.ToLowerInvariant() switch
            {
                "maxvalue" => measure.Max.ToString("0.#####", inv),
                "minvalue" => measure.Min.ToString("0.#####", inv),
                "escaperegexp" => Regex.Escape(measure.SectionValue()),
                "encodeurl" => Uri.EscapeDataString(measure.SectionValue()),
                "timestamp" => measure.Value.ToString("0", inv),
                _ => measure.SectionValue(),
            };
        }
        if (Meter(name) is { } meter && param != null)
        {
            return param.ToUpperInvariant() switch
            {
                "X" => meter.X.ToString("0.##", inv),
                "Y" => meter.Y.ToString("0.##", inv),
                "W" => meter.EffW.ToString("0.##", inv),
                "H" => meter.EffH.ToString("0.##", inv),
                "XW" => (meter.X + meter.EffW).ToString("0.##", inv),
                "YH" => (meter.Y + meter.EffH).ToString("0.##", inv),
                _ => null,
            };
        }
        return null;
    }

    /// <summary>The raw option (from the section, then its MeterStyles, last style first), or null.</summary>
    // Options are read hundreds of times a frame (a visualizer has hundreds of measures): what each
    // resolves to is kept until a variable changes, or !SetOption changes that option.
    private int _version;
    private readonly Dictionary<string, (int Version, string? Value)> _rawCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Version, string Value)> _optCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Version, string Value)> _expandCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Forgets every resolved option (a variable changed).</summary>
    private void Forget()
    {
        _version++;
        Touch();
    }

    /// <summary>Forgets one option name everywhere (styles pass it on to other sections).</summary>
    private void Forget(string key)
    {
        if (key.Equals("MeterStyle", StringComparison.OrdinalIgnoreCase))
        {
            Forget(); // a different style changes every option it lends
            return;
        }
        Touch();
        var suffix = "\n" + key;
        foreach (var k in _rawCache.Keys.Where(k => k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)).ToList()) _rawCache.Remove(k);
        foreach (var k in _optCache.Keys.Where(k => k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)).ToList()) _optCache.Remove(k);
        foreach (var k in _expandCache.Keys.Where(k => k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)).ToList()) _expandCache.Remove(k);
    }

    internal string? Raw(string section, string key)
    {
        lock (_sync) return RawLocked(section, key);
    }

    private string? RawLocked(string section, string key)
    {
        var cacheKey = section + "\n" + key;
        if (_rawCache.TryGetValue(cacheKey, out var hit) && hit.Version == _version) return hit.Value;
        var found = RawUncached(section, key);
        _rawCache[cacheKey] = (_version, found);
        return found;
    }

    private string? RawUncached(string section, string key)
    {
        if (_ini.Get(section, key) is { } v) return v;
        if (_ini.Get(section, "MeterStyle") is { } styles)
        {
            var list = ExpandVars(RmIni.Unquote(styles)).Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            for (var i = list.Length - 1; i >= 0; i--)
                if (_ini.Get(list[i], key) is { } s) return s;
        }
        return null;
    }

    internal bool Has(string section, string key) => Raw(section, key) != null;

    /// <summary>An option with variables and section variables resolved (enclosing quotes stripped).</summary>
    internal string Opt(string section, string key, string fallback = "")
    {
        // The skin may step on its own thread: every read of its options takes its lock.
        lock (_sync) return OptLocked(section, key, fallback);
    }

    private string OptLocked(string section, string key, string fallback)
    {
        var raw = Raw(section, key);
        if (raw == null) return fallback;
        var cacheKey = section + "\n" + key;
        if (_optCache.TryGetValue(cacheKey, out var hit) && hit.Version == _version) return hit.Value;
        var text = key.Equals("Substitute", StringComparison.OrdinalIgnoreCase) ? raw : RmIni.Unquote(raw);
        if (text.IndexOf('[') >= 0)
        {
            // Section variables ([Measure]) change every update, but the #variables# around them only
            // when a variable does: keep that half, fill in the section variables each time.
            if (!_expandCache.TryGetValue(cacheKey, out var expanded) || expanded.Version != _version)
                _expandCache[cacheKey] = expanded = (_version, ExpandVars(text));
            return SectionVars(expanded.Value);
        }
        var value = Resolve(text);
        _optCache[cacheKey] = (_version, value);
        return value;
    }

    internal string Resolve(string s) => SectionVars(ExpandVars(s));

    internal double Num(string section, string key, double fallback)
    {
        var s = Opt(section, key);
        return s.Length == 0 ? fallback : Eval(s, fallback);
    }

    internal static double Eval(string s, double fallback)
    {
        s = s.Trim();
        if (s.Length == 0) return fallback;
        if (RmText.TryNumber(s, out var v)) return v;
        // A formula with only numbers in it always comes to the same thing, and most of a skin's
        // formulas are the same text frame after frame: remember the answers (per thread, no locks).
        // (Random() is the one function that doesn't: never remembered.)
        if (s.Contains("random", StringComparison.OrdinalIgnoreCase)) return RmExpr.TryEval(s, out v) ? v : fallback;
        var known = _evalCache ??= new Dictionary<string, double?>(StringComparer.Ordinal);
        if (known.TryGetValue(s, out var hit)) return hit ?? fallback;
        double? result = RmExpr.TryEval(s, out v) ? v : null;
        if (known.Count > 8192) known.Clear();
        known[s] = result;
        return result ?? fallback;
    }

    [ThreadStatic] private static Dictionary<string, double?>? _evalCache;

    /// <summary>X/Y with a relative suffix: 5r (from the last meter's position) or 5R (from its far edge).</summary>
    internal (double Value, char Relative) Pos(string section, string key)
    {
        var s = Opt(section, key).Trim();
        if (s.Length == 0) return (0, '\0');
        var rel = '\0';
        if (s[^1] is 'r' or 'R')
        {
            rel = s[^1];
            s = s[..^1];
        }
        return (Eval(s, 0), rel);
    }

    internal SKColor Color(string section, string key, SKColor fallback) => ParseColor(Opt(section, key), fallback);

    /// <summary>classic skin colours: "r,g,b[,a]" (each may be a formula) or hex RRGGBB[AA].</summary>
    internal static SKColor ParseColor(string s, SKColor fallback)
    {
        s = s.Trim();
        if (s.Length == 0) return fallback;
        if (s.Contains(','))
        {
            var p = SplitTop(s, ',');
            byte C(int i, double d) => (byte)Math.Clamp(Math.Round(i < p.Count ? Eval(p[i], d) : d), 0, 255);
            return new SKColor(C(0, 0), C(1, 0), C(2, 0), C(3, 255));
        }
        var hex = s.TrimStart('#');
        if ((hex.Length == 6 || hex.Length == 8) && uint.TryParse(hex, NumberStyles.HexNumber, null, out var v))
            return hex.Length == 6
                ? new SKColor((byte)(v >> 16), (byte)(v >> 8), (byte)v)
                : new SKColor((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return fallback;
    }

    /// <summary>Splits on <paramref name="sep"/> outside parentheses and quotes.</summary>
    internal static List<string> SplitTop(string s, char sep)
    {
        var parts = new List<string>();
        var depth = 0;
        var quote = false;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '"') quote = !quote;
            else if (quote) continue;
            else if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == sep && depth <= 0)
            {
                parts.Add(s[start..i].Trim());
                start = i + 1;
            }
        }
        parts.Add(s[start..].Trim());
        return parts;
    }

    /// <summary>Measure values for formulas (Calc, IfCondition).</summary>
    internal double? MeasureValue(string name) => Measure(name)?.Value;

    internal string[] Groups(string section) =>
        Opt(section, "Group").Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    // ───────────────────────────── update, layout, draw ─────────────────────────────

    /// <summary>First update and layout, so the widget opens at the skin's real size.</summary>
    public void Prime(Hub hub)
    {
        Update(hub);
        Layout();
    }

    public void Update(Hub hub)
    {
        Hub = hub;
        if (_updateOnce && Tick > 0) return;
        // A skin that wants to step faster than frames are drawn, or runs a script, steps on its own
        // thread at its own pace: a visualizer stays in time with the music however often it's drawn.
        if (hub != null && Background)
        {
            _lastDrawn = Environment.TickCount64;
            EnsureTicker();
            return;
        }
        var now = DateTime.Now;
        if (_lastUpdate != DateTime.MinValue && (now - _lastUpdate).TotalMilliseconds < UpdateMs - 10) return;
        _lastUpdate = now;
        Step(hub!);
    }

    /// <summary>One update of every measure (and the skin's update actions).</summary>
    private void Step(Hub hub)
    {
        lock (_sync)
        {
            Tick++;
            foreach (var m in Measures) m.Update(hub);
            if (Tick == 1) Bang(Opt(RmSkin.Header, "OnRefreshAction"), null);
            Bang(Opt(RmSkin.Header, "OnUpdateAction"), null);
            if (MeasuresMoved()) Touch();
        }
    }

    // ───────────────────────────── knowing when nothing changed ─────────────────────────────

    // Bumped whenever something the skin draws from may have changed: a measure's value or text, an
    // action, an option or variable. A frame drawn at the same stamp would be the same frame.
    private long _stamp = 1, _drawnStamp, _drawnAt, _frameStamp;
    private double[] _seenValues = [];
    private string?[] _seenText = [];

    private void Touch() => Interlocked.Increment(ref _stamp);

    /// <summary>
    /// Whether any measure moved since the last time one did. Changes too small to see (a fading
    /// level creeping towards zero) count once they add up, as they're measured from that time.
    /// </summary>
    private bool MeasuresMoved()
    {
        var n = Measures.Count;
        if (_seenValues.Length != n)
        {
            _seenValues = new double[n];
            _seenText = new string?[n];
            Snapshot();
            return true;
        }
        for (var i = 0; i < n; i++)
        {
            var m = Measures[i];
            var range = Math.Abs(m.Max - m.Min);
            var tolerance = 1e-4 * (double.IsFinite(range) && range > 0 ? range : 1);
            if (!(Math.Abs(m.Value - _seenValues[i]) <= tolerance) || !string.Equals(m.Str, _seenText[i], StringComparison.Ordinal))
            {
                Snapshot();
                return true;
            }
        }
        return false;

        void Snapshot()
        {
            for (var i = 0; i < n; i++)
            {
                _seenValues[i] = Measures[i].Value;
                _seenText[i] = Measures[i].Str;
            }
        }
    }

    /// <summary>
    /// True when the last frame drawn is still exactly right: nothing changed since, no action is
    /// waiting, and it's under a second old (a picture that loads later still shows up).
    /// </summary>
    public bool Unchanged() =>
        !Dirty && _deferred.IsEmpty && Interlocked.Read(ref _stamp) == Interlocked.Read(ref _drawnStamp)
        && Environment.TickCount64 - Interlocked.Read(ref _drawnAt) < 1000;

    private void Drawn(long stamp)
    {
        Interlocked.Exchange(ref _drawnStamp, stamp);
        Interlocked.Exchange(ref _drawnAt, Environment.TickCount64);
    }

    private readonly double _stepMs;
    private bool? _hasScript;

    // ───────────────────────────── stepping on its own thread ─────────────────────────────

    private readonly object _sync = new();
    private readonly int _windowThread = Environment.CurrentManagedThreadId;
    private Thread? _ticker;
    private long _lastDrawn;
    private SKPicture? _picture;
    private readonly List<(SKRect Rect, Action Act)> _hits = [];
    private readonly System.Collections.Concurrent.ConcurrentQueue<(List<string>? Bang, string? Command, RmMeter? Meter)> _deferred = new();

    private bool Background => _stepMs < 33 || (_hasScript ??= Measures.Any(m => m.Kind == "script"));
    private bool OnWindowThread => Environment.CurrentManagedThreadId == _windowThread;

    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    private void EnsureTicker()
    {
        if (_ticker is { IsAlive: true }) return;
        _ticker = new Thread(TickLoop) { IsBackground = true, Name = "Skin " + LibraryName, Priority = ThreadPriority.AboveNormal };
        _ticker.Start();
    }

    /// <summary>Steps at the skin's own pace while it's being drawn; stops a few seconds after it isn't (covered, removed).</summary>
    private void TickLoop()
    {
        timeBeginPeriod(1); // millisecond sleeps, so a 15 ms pace really is 15 ms
        try
        {
            var clock = Stopwatch.StartNew();
            double next = 0;
            while (Environment.TickCount64 - Volatile.Read(ref _lastDrawn) < 3000)
            {
                var now = clock.Elapsed.TotalMilliseconds;
                if (now < next)
                {
                    Thread.Sleep(Math.Max(1, (int)(next - now)));
                    continue;
                }
                // Behind by more than a step (the PC was busy): carry on from now, don't race to catch up.
                next = Math.Max(next + _stepMs, now - _stepMs);
                try { if (Hub is { } hub) Step(hub); }
                catch (Exception ex) { Report("step", ex); }
            }
        }
        finally { timeEndPeriod(1); }
    }

    /// <summary>Actions that reach outside the skin (music, links, other widgets) run on the window's thread.</summary>
    private static readonly HashSet<string> Outside = new(StringComparer.OrdinalIgnoreCase)
    {
        "media", "volume", "open", "activateconfig", "deactivateconfig", "toggleconfig", "refresh", "refreshapp",
        "writekeyvalue", "commandmeasure", "pluginbang",
    };

    private void RunDeferred()
    {
        while (_deferred.TryDequeue(out var d))
        {
            try
            {
                if (d.Bang != null) DoBang(d.Bang, d.Meter);
                else if (d.Command != null) Execute(d.Command);
            }
            catch (Exception ex) { Report("run an action", ex); }
        }
    }

    internal void Layout()
    {
        lock (_sync) LayoutLocked();
    }

    private void LayoutLocked()
    {
        RmMeter? prev = null;
        float right = 0, bottom = 0;
        foreach (var m in Meters)
        {
            try { m.Layout(prev); }
            catch (Exception ex) { Report($"layout {m.Name}", ex); }
            // A meter whose size went wild (a script's numbers ran away) doesn't size the skin.
            if (!m.Hidden && float.IsFinite(m.X + m.W) && float.IsFinite(m.Y + m.H))
            {
                right = Math.Max(right, m.X + m.W);
                bottom = Math.Max(bottom, m.Y + m.H);
            }
            prev = m;
        }
        var sw = Num(RmSkin.Header, "SkinWidth", 0);
        var sh = Num(RmSkin.Header, "SkinHeight", 0);
        if (BackgroundImage() is { } bg && Num(RmSkin.Header, "BackgroundMode", 1) is 0 or 3 && sw <= 0)
        {
            right = Math.Max(right, bg.Width);
            bottom = Math.Max(bottom, bg.Height);
        }
        var w = sw > 0 ? sw : right;
        var h = sh > 0 ? sh : bottom;
        Width = (float)Math.Clamp(Math.Ceiling(double.IsFinite(w) ? w : 10), 10, 4000);
        Height = (float)Math.Clamp(Math.Ceiling(double.IsFinite(h) ? h : 10), 10, 4000);
        var widthText = Width.ToString(CultureInfo.InvariantCulture);
        if (_builtins.GetValueOrDefault("CURRENTCONFIGWIDTH") != widthText || _builtins.GetValueOrDefault("CURRENTCONFIGHEIGHT") != Height.ToString(CultureInfo.InvariantCulture)) Forget();
        _builtins["CURRENTCONFIGWIDTH"] = widthText;
        _builtins["CURRENTCONFIGHEIGHT"] = Height.ToString(CultureInfo.InvariantCulture);
    }

    private SKImage? BackgroundImage()
    {
        var path = Opt(RmSkin.Header, "Background");
        return path.Length == 0 ? null : RmImages.Get(ResolvePath(path), Hub);
    }

    public void Draw(Ui ui, SKRect r)
    {
        _ui = ui;
        _lastDrawn = Environment.TickCount64;
        if (Hub == null || !Background)
        {
            lock (_sync)
            {
                Frame(ui, r, ui.Canvas);
                Drawn(_frameStamp);
            }
            return;
        }
        EnsureTicker();
        // The stepping thread may be mid-step: take the newest state if it's free at once, otherwise
        // show the last frame again rather than hold up the window.
        if (Monitor.TryEnter(_sync, 3))
        {
            try
            {
                RunDeferred();
                using var recorder = new SKPictureRecorder();
                var target = recorder.BeginRecording(new SKRect(-4000, -4000, 8000, 8000));
                Frame(ui, r, target);
                _picture?.Dispose();
                _picture = recorder.EndRecording();
                Drawn(_frameStamp);
            }
            finally { Monitor.Exit(_sync); }
            if (_picture != null) ui.Canvas.DrawPicture(_picture);
            return;
        }
        if (_picture != null) ui.Canvas.DrawPicture(_picture);
        foreach (var (rect, act) in _hits) ui.Hit(rect, act);
    }

    /// <summary>Lays out and draws the skin onto <paramref name="canvas"/>, and sets up its mouse actions.</summary>
    private void Frame(Ui ui, SKRect r, SKCanvas canvas)
    {
        Cursor = ui.Cursor is { } c ? new SKPoint(c.X - r.Left, c.Y - r.Top) : null;
        Layout();
        // Taken after the layout (which may change the skin's size): what the frame is drawn from.
        _frameStamp = Interlocked.Read(ref _stamp);
        canvas.Save();
        canvas.Translate(r.Left, r.Top);
        var skin = new SKRect(0, 0, Width, Height);
        var mode = (int)Num(RmSkin.Header, "BackgroundMode", 1);
        if (mode == 2)
        {
            var fill = Color(RmSkin.Header, "SolidColor", new SKColor(0, 0, 0, 0));
            if (fill.Alpha > 2) RmMeter.FillGradient(canvas, skin, fill, Color(RmSkin.Header, "SolidColor2", fill), (float)Num(RmSkin.Header, "GradientAngle", 0));
        }
        else if (mode is 0 or 3 && BackgroundImage() is { } bg)
            canvas.DrawImage(bg, mode == 3 ? skin : new SKRect(0, 0, bg.Width, bg.Height), new SKSamplingOptions(SKFilterMode.Linear));
        foreach (var m in Meters)
        {
            if (m.Hidden) continue;
            try { m.Draw(canvas); }
            catch (Exception ex) { Report($"draw {m.Name}", ex); }
        }
        canvas.Restore();
        Mouse(ui, r);
    }

    /// <summary>
    /// Draws the skin at (0,0) on <paramref name="canvas"/> for a gallery preview: no mouse actions or
    /// hover, so clicking the preview can't press the skin's buttons.
    /// </summary>
    public void DrawPreview(SKCanvas canvas)
    {
        lock (_sync) DrawPreviewLocked(canvas);
    }

    private void DrawPreviewLocked(SKCanvas canvas)
    {
        var cursor = Cursor;
        Cursor = null;
        Layout();
        foreach (var m in Meters)
        {
            if (m.Hidden) continue;
            try { m.Draw(canvas); }
            catch (Exception ex) { Report($"draw {m.Name}", ex); }
        }
        Cursor = cursor;
    }

    // ───────────────────────────── adjustable width ─────────────────────────────

    /// <summary>
    /// The variable a skin's width comes from: WidthVariable= in its header, or a Width variable
    /// (a visualizer draws its wave or bars across #Width#). Null when its width is fixed.
    /// </summary>
    private string? WidthVariable =>
        Opt(RmSkin.Header, "WidthVariable") is { Length: > 0 } v ? v : _ini.Get("Variables", "Width") != null ? "Width" : null;

    /// <summary>The skin can be made wider or narrower without stretching its drawing.</summary>
    public bool Stretchy => WidthVariable != null;

    /// <summary>Draws the skin at <paramref name="dip"/> wide (null: its own width). Scripts start over at the new size.</summary>
    public void SetWidth(double? dip)
    {
        lock (_sync)
        {
            if (WidthVariable is not { } name) return;
            var text = dip is { } d ? Math.Round(d).ToString(CultureInfo.InvariantCulture) : null;
            _overrides.TryGetValue(name, out var current);
            if (current == text) return;
            if (text == null) _overrides.Remove(name);
            else _overrides[name] = text;
            Forget();
            foreach (var m in Measures) m.Lua = null;
            Dirty = true;
        }
    }

    /// <summary>Who made the skin ([Metadata] Author, or the header's Author).</summary>
    public string Author => Opt("Metadata", "Author") is { Length: > 0 } a ? a : Opt(RmSkin.Header, "Author");

    /// <summary>What the skin says about itself ([Metadata] Information).</summary>
    public string Information => Opt("Metadata", "Information");

    private void Report(string what, Exception ex)
    {
        if (FirstReport(LibraryName + what)) Log.Write($"Skin {LibraryName}: couldn't {what}: {ex.Message}");
    }

    // ───────────────────────────── mouse ─────────────────────────────

    private void Hit(Ui ui, SKRect rect, Action act)
    {
        _hits.Add((rect, act));
        ui.Hit(rect, act);
    }

    private void Mouse(Ui ui, SKRect r)
    {
        _hits.Clear();
        var skin = new SKRect(r.Left, r.Top, r.Left + Width, r.Top + Height);
        var down = Opt(RmSkin.Header, "LeftMouseDownAction");
        var up = Opt(RmSkin.Header, "LeftMouseUpAction");
        if (down.Length > 0 || up.Length > 0)
            Hit(ui, skin, () => { Bang(Opt(RmSkin.Header, "LeftMouseDownAction"), null); Bang(Opt(RmSkin.Header, "LeftMouseUpAction"), null); });
        Hover(RmSkin.Header, new SKRect(0, 0, Width, Height), null);

        foreach (var m in Meters)
        {
            if (m.Hidden) continue;
            var box = new SKRect(m.X, m.Y, m.X + m.W, m.Y + m.H);
            var meter = m;
            if (m.Kind == "button" || Has(m.Name, "LeftMouseUpAction") || Has(m.Name, "LeftMouseDownAction"))
            {
                Hit(ui, new SKRect(box.Left + r.Left, box.Top + r.Top, box.Right + r.Left, box.Bottom + r.Top), () =>
                {
                    Bang(Opt(meter.Name, "LeftMouseDownAction"), meter);
                    Bang(Opt(meter.Name, "LeftMouseUpAction"), meter);
                    if (meter.Kind == "button") Bang(Opt(meter.Name, "ButtonCommand"), meter);
                });
            }
            Hover(m.Name, box, m);
        }
    }

    private void Hover(string section, SKRect box, RmMeter? meter)
    {
        if (!Has(section, "MouseOverAction") && !Has(section, "MouseLeaveAction")) return;
        var inside = Cursor is { } p && box.Contains(p);
        if (inside && _hovered.Add(section)) Bang(Opt(section, "MouseOverAction"), meter);
        else if (!inside && _hovered.Remove(section)) Bang(Opt(section, "MouseLeaveAction"), meter);
    }

    internal bool Hovering(RmMeter m) => Cursor is { } p && new SKRect(m.X, m.Y, m.X + m.W, m.Y + m.H).Contains(p);

    // ───────────────────────────── bangs ─────────────────────────────

    /// <summary>Runs an action string: [!Bang args][!Other] or ["program or link" args].</summary>
    internal void Bang(string actions, RmMeter? meter)
    {
        if (string.IsNullOrWhiteSpace(actions)) return;
        Touch();
        lock (_sync)
        {
            actions = MouseVars(actions, meter);
            foreach (var one in SplitActions(actions))
            {
                try { RunOne(one.Trim(), meter); }
                catch (Exception ex) { Report($"run {one}", ex); }
            }
        }
        Dirty = true;
    }

    private string MouseVars(string s, RmMeter? meter)
    {
        if (s.IndexOf('$') < 0) return s;
        var p = _ui?.Cursor ?? new SKPoint(0, 0);
        var box = meter != null ? new SKRect(meter.X, meter.Y, meter.X + meter.W, meter.Y + meter.H) : new SKRect(0, 0, Width, Height);
        var x = p.X - box.Left;
        var y = p.Y - box.Top;
        var inv = CultureInfo.InvariantCulture;
        return s.Replace("$MouseX:%$", (box.Width > 0 ? x / box.Width * 100 : 0).ToString("0", inv), StringComparison.OrdinalIgnoreCase)
            .Replace("$MouseY:%$", (box.Height > 0 ? y / box.Height * 100 : 0).ToString("0", inv), StringComparison.OrdinalIgnoreCase)
            .Replace("$MouseX$", x.ToString("0", inv), StringComparison.OrdinalIgnoreCase)
            .Replace("$MouseY$", y.ToString("0", inv), StringComparison.OrdinalIgnoreCase);
    }

    internal static IEnumerable<string> SplitActions(string s)
    {
        s = s.Trim();
        if (!s.StartsWith('['))
        {
            yield return s;
            yield break;
        }
        var depth = 0;
        var quote = false;
        var start = -1;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '"') quote = !quote;
            if (quote) continue;
            if (c == '[')
            {
                if (depth == 0) start = i + 1;
                depth++;
            }
            else if (c == ']' && depth > 0)
            {
                depth--;
                if (depth == 0 && start >= 0)
                {
                    yield return s[start..i];
                    start = -1;
                }
            }
        }
    }

    /// <summary>Splits bang arguments on spaces, keeping "quoted" and """triple quoted""" ones whole.</summary>
    internal static List<string> Tokenize(string s)
    {
        var list = new List<string>();
        var i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;
            if (string.CompareOrdinal(s, i, "\"\"\"", 0, 3) == 0)
            {
                var end = s.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
                if (end < 0) end = s.Length;
                list.Add(s[(i + 3)..end]);
                i = Math.Min(s.Length, end + 3);
            }
            else if (s[i] == '"')
            {
                var end = s.IndexOf('"', i + 1);
                if (end < 0) end = s.Length;
                list.Add(s[(i + 1)..end]);
                i = Math.Min(s.Length, end + 1);
            }
            else
            {
                var start = i;
                while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
                list.Add(s[start..i]);
            }
        }
        return list;
    }

    private void RunOne(string cmd, RmMeter? meter)
    {
        if (cmd.Length == 0) return;
        if (cmd[0] != '!')
        {
            if (OnWindowThread) Execute(cmd);
            else _deferred.Enqueue((null, cmd, meter));
            return;
        }
        DoBang(Tokenize(cmd[1..]), meter);
    }

    /// <summary>Runs one bang already split into its name (without "!") and arguments.</summary>
    /// <param name="redraw">Draw again at once (a click); a script's routine changes wait for the next frame.</param>
    internal void DoBang(List<string> args, RmMeter? meter, bool redraw = true)
    {
        if (args.Count == 0) return;
        if (redraw) Dirty = true;
        var bang = args[0].ToLowerInvariant();
        if (!OnWindowThread && Outside.Contains(bang.StartsWith(LegacyBangPrefix) ? bang[LegacyBangPrefix.Length..] : bang))
        {
            _deferred.Enqueue(([.. args], null, meter));
            return;
        }
        if (bang.StartsWith(LegacyBangPrefix)) bang = bang[LegacyBangPrefix.Length..];
        string A(int i) => i < args.Count ? args[i] : "";
        switch (bang)
        {
            case "showmeter": ForMeters(A(1), m => m.HiddenSet = false); break;
            case "hidemeter": ForMeters(A(1), m => m.HiddenSet = true); break;
            case "togglemeter": ForMeters(A(1), m => m.HiddenSet = !m.Hidden); break;
            case "showmetergroup": ForGroup(A(1), m => m.HiddenSet = false); break;
            case "hidemetergroup": ForGroup(A(1), m => m.HiddenSet = true); break;
            case "togglemetergroup": ForGroup(A(1), m => m.HiddenSet = !m.Hidden); break;
            case "setoption":
                if (A(1).Length > 0 && A(2).Length > 0)
                {
                    _ini.Section(A(1))[A(2)] = A(3);
                    Forget(A(2));
                }
                break;
            case "setoptiongroup":
                foreach (var section in _ini.Order.Where(s => Groups(s).Contains(A(1), StringComparer.OrdinalIgnoreCase)).ToList())
                    _ini.Section(section)[A(2)] = A(3);
                Forget(A(2));
                break;
            case "setvariable":
            {
                var value = A(2);
                if (value.StartsWith('(') && value.EndsWith(')') && RmExpr.TryEval(value, out var n))
                    value = n.ToString("0.#####", CultureInfo.InvariantCulture);
                if (A(1).Length > 0)
                {
                    _overrides[A(1)] = value;
                    Forget();
                }
                break;
            }
            case "writekeyvalue":
            {
                var file = A(4).Length > 0 ? A(4) : File;
                if (!Path.IsPathRooted(file)) file = Path.Combine(Folder, file);
                file = Path.GetFullPath(file);
                // Only the skin's own files, inside the imported skins folder.
                if (RmLibrary.IsInside(file) && A(1).Length > 0 && A(2).Length > 0)
                    RmText.WriteKey(file, A(1), A(2), A(3));
                break;
            }
            case "refresh": RmLibrary.Invalidate(Prefix + (A(1).Length > 0 ? A(1) : Config)); break;
            case "refreshapp": RmLibrary.Invalidate("*"); break;
            case "updatemeasure": if (Measure(A(1)) is { } um && Hub != null) um.Update(Hub, force: true); break;
            case "commandmeasure": Measure(A(1))?.Command(A(2)); break;
            case "pluginbang":
            {
                var parts = Tokenize(A(1));
                if (parts.Count > 0) Measure(parts[0])?.Command(string.Join(' ', parts.Skip(1)));
                break;
            }
            case "enablemeasure": ForMeasures(A(1), m => m.Disabled = false); break;
            case "disablemeasure": ForMeasures(A(1), m => m.Disabled = true); break;
            case "togglemeasure": ForMeasures(A(1), m => m.Disabled = !m.Disabled); break;
            case "pausemeasure": ForMeasures(A(1), m => m.Paused = true); break;
            case "unpausemeasure": ForMeasures(A(1), m => m.Paused = false); break;
            case "togglepausemeasure": ForMeasures(A(1), m => m.Paused = !m.Paused); break;
            case "enablemeasuregroup": ForMeasureGroup(A(1), m => m.Disabled = false); break;
            case "disablemeasuregroup": ForMeasureGroup(A(1), m => m.Disabled = true); break;
            case "togglemeasuregroup": ForMeasureGroup(A(1), m => m.Disabled = !m.Disabled); break;
            case "execute": Bang(string.Join(' ', args.Skip(1)), meter); break;
            case "log": Log.Write($"Skin {LibraryName}: {A(1)}"); break;
            case "activateconfig": if (Hub != null) RmLibrary.Activate(Hub, Prefix, A(1), A(2)); break;
            case "deactivateconfig": if (Hub != null) RmLibrary.Deactivate(Hub, Prefix, A(1).Length > 0 ? A(1) : Config); break;
            case "toggleconfig": if (Hub != null) RmLibrary.Toggle(Hub, Prefix, A(1), A(2)); break;
            // HaloBar's own actions.
            case "media": Media(A(1), A(2)); break;
            case "volume": Volume(A(1), A(2)); break;
            case "open": Execute(string.Join(' ', args.Skip(1).Select(a => a.Contains(' ') ? "\"" + a + "\"" : a))); break;
            case "update": case "redraw": case "updatemeter": case "updatemetergroup": case "updatemeasuregroup":
            case "delay": case "draggable": case "keeponscreen": case "clickthrough": case "snapedges":
            case "move": case "setwindowposition": case "zpos": case "settransparency": case "fadeduration":
                break;
            default:
                if (FirstReport("bang " + bang)) Log.Write($"Skins: !{args[0]} isn't supported (skin {LibraryName})");
                break;
        }
    }

    /// <summary>!Media PlayPause | Play | Pause | Next | Previous | SetPosition N (percent).</summary>
    private void Media(string verb, string arg)
    {
        if (Hub == null) return;
        var media = Hub.Media;
        var playing = media.Snapshot?.IsPlaying == true;
        switch (verb.ToLowerInvariant())
        {
            case "playpause": case "toggle": media.TogglePlayPause(); break;
            case "play": if (!playing) media.TogglePlayPause(); break;
            case "pause": case "stop": if (playing) media.TogglePlayPause(); break;
            case "next": media.Next(); break;
            case "previous": case "prev": media.Previous(); break;
            case "setposition":
                if (media.Snapshot is { Duration.TotalSeconds: > 0 } snap && RmText.TryNumber(arg, out var pct))
                    media.Seek(TimeSpan.FromSeconds(Math.Clamp(snap.Duration.TotalSeconds * pct / 100, 0, snap.Duration.TotalSeconds)));
                break;
        }
    }

    /// <summary>!Volume Mute | Up | Down | Set N (0-100).</summary>
    private void Volume(string verb, string arg)
    {
        if (Hub == null) return;
        var v = Hub.Volume;
        switch (verb.ToLowerInvariant())
        {
            case "mute": case "togglemute": v.ToggleMute(); break;
            case "up": v.Nudge(0.05f); break;
            case "down": v.Nudge(-0.05f); break;
            case "set":
                if (RmText.TryNumber(arg, out var n)) v.Nudge((float)(Math.Clamp(n / 100, 0, 1) - v.Volume));
                break;
        }
    }

    private void ForMeters(string name, Action<RmMeter> act)
    {
        if (name == "*") Meters.ForEach(act);
        else if (Meter(name) is { } m) act(m);
    }

    private void ForGroup(string group, Action<RmMeter> act)
    {
        foreach (var m in Meters.Where(m => Groups(m.Name).Contains(group, StringComparer.OrdinalIgnoreCase))) act(m);
    }

    private void ForMeasures(string name, Action<RmMeasure> act)
    {
        if (name == "*") Measures.ForEach(act);
        else if (Measure(name) is { } m) act(m);
    }

    private void ForMeasureGroup(string group, Action<RmMeasure> act)
    {
        foreach (var m in Measures.Where(m => Groups(m.Name).Contains(group, StringComparer.OrdinalIgnoreCase))) act(m);
    }

    /// <summary>A path from the skin: absolute, or relative to the skin's folder.</summary>
    internal string ResolvePath(string path)
    {
        path = path.Trim().Trim('"');
        if (path.Length == 0 || path.StartsWith(RmImages.CoverPrefix, StringComparison.OrdinalIgnoreCase)) return path;
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") return path;
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Folder, path));
    }

    private static readonly HashSet<string> Programs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".com", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".scr", ".hta", ".pif", ".lnk", ".cpl", "",
    };

    /// <summary>Opens a link, folder, file or program from a mouse action.</summary>
    private void Execute(string cmd)
    {
        var parts = Tokenize(cmd);
        if (parts.Count == 0) return;
        var target = parts[0].Trim();
        var args = string.Join(' ', parts.Skip(1).Select(a => a.Contains(' ') ? "\"" + a + "\"" : a));
        if (target.Length == 0) return;
        var link = Regex.IsMatch(target, @"^[a-z][a-z0-9+.-]{1,20}:(?!\\)", RegexOptions.IgnoreCase) && !Regex.IsMatch(target, @"^[a-z]:\\", RegexOptions.IgnoreCase);
        if (!link && Path.IsPathRooted(target))
        {
            var full = Path.GetFullPath(target);
            // Programs that came inside a downloaded skin (helpers like colour pickers) are never started.
            if (full.StartsWith(SkinLibrary.Folder + "\\", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(full) && Programs.Contains(Path.GetExtension(full)))
            {
                if (FirstReport("exec " + full)) Log.Write($"Skins: not starting {full} (programs inside a downloaded skin aren't run)");
                return;
            }
        }
        try { Process.Start(new ProcessStartInfo(target, args) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write($"Skins: couldn't open {target}: {ex.Message}"); }
    }
}

using System.Globalization;
using MoonSharp.Interpreter;

namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// A skin's Lua script (Measure=Script, ScriptFile=…), run in a sandbox (no files, no OS, no loading
/// other code). The script sees the usual objects: SKIN (GetMeasure, GetMeter, GetVariable, Bang,
/// ReplaceVariables, ParseFormula, MakePathAbsolute) and SELF (GetOption, GetNumberOption).
/// Initialize() runs once; Update() each time the measure updates, and what it returns becomes
/// the measure's value (a number) or text (a string).
/// </summary>
internal sealed class RmLua
{
    private readonly RmSkin _s;
    private readonly RmMeasure _m;
    private readonly Script _script;
    private readonly Dictionary<string, Table> _measures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Table> _meters = new(StringComparer.OrdinalIgnoreCase);
    private bool _initialized, _broken;

    public RmLua(RmSkin skin, RmMeasure measure)
    {
        _s = skin;
        _m = measure;
        // Soft sandbox: the language, strings, tables, maths; no io, os, load or require.
        _script = new Script(CoreModules.Preset_SoftSandbox);
        _script.Globals["print"] = DynValue.NewCallback((_, args) =>
        {
            Log.Write($"Skin {_s.LibraryName} script: {string.Join(" ", Enumerable.Range(0, args.Count).Select(i => args[i].ToPrintString()))}");
            return DynValue.Nil;
        });
        RmLuaFormat.Install(_script);
        _script.Globals["SKIN"] = SkinTable();
        _script.Globals["SELF"] = SelfTable();
        var file = _s.ResolvePath(_s.Opt(_m.Name, "ScriptFile"));
        try
        {
            _script.DoString(RmText.ReadFile(file), null, Path.GetFileName(file));
        }
        catch (Exception ex)
        {
            Broken($"couldn't load {Path.GetFileName(file)}: {Message(ex)}");
        }
    }

    private static string Message(Exception ex) => ex is InterpreterException ie ? ie.DecoratedMessage ?? ex.Message : ex.Message;

    private void Broken(string why)
    {
        if (_broken) return;
        _broken = true;
        Log.Write($"Skin {_s.LibraryName}: script {_m.Name} {why}");
    }

    /// <summary>Runs Initialize() the first time, then Update(); returns what Update gave back.</summary>
    public void Update(out double value, out string? text)
    {
        value = 0;
        text = null;
        if (_broken) return;
        try
        {
            if (!_initialized)
            {
                _initialized = true;
                if (_script.Globals.Get("Initialize") is { Type: DataType.Function } init) _script.Call(init);
            }
            if (_script.Globals.Get("Update") is not { Type: DataType.Function } update) return;
            var result = _script.Call(update);
            if (result.Type == DataType.Number) value = result.Number;
            else if (result.Type == DataType.String)
            {
                text = result.String;
                value = RmText.ParseNumber(text);
            }
        }
        catch (Exception ex) { Broken($"stopped: {Message(ex)}"); }
    }

    /// <summary>!CommandMeasure on a script measure: runs a line of Lua, e.g. "Next()".</summary>
    public void Run(string code)
    {
        if (_broken) return;
        try { _script.DoString(code); }
        catch (Exception ex) { Log.Write($"Skin {_s.LibraryName}: script command failed: {Message(ex)}"); }
    }

    /// <summary>[&amp;Measure:Function(args)] inline: the result as text.</summary>
    public string? Evaluate(string expression)
    {
        if (_broken) return null;
        try
        {
            var result = _script.DoString("return " + expression);
            return result.Type == DataType.Number ? result.Number.ToString("0.#####", CultureInfo.InvariantCulture) : result.CastToString();
        }
        catch { return null; }
    }

    // ───────────────────────────── objects the script sees ─────────────────────────────

    /// <summary>A function the script calls as obj:Name(...): the object itself comes first and is skipped.</summary>
    private static DynValue Method(Table self, Func<Func<int, DynValue>, DynValue> body) =>
        DynValue.NewCallback((_, args) =>
        {
            var skip = args.Count > 0 && args[0].Type == DataType.Table && args[0].Table == self ? 1 : 0;
            return body(i => i + skip < args.Count ? args[i + skip] : DynValue.Nil);
        });

    private static string Str(DynValue v, string fallback = "") => v.IsNil() ? fallback : v.CastToString() ?? fallback;
    private static double NumOf(DynValue v, double fallback = 0) => v.Type == DataType.Number ? v.Number : RmText.TryNumber(v.CastToString(), out var n) ? n : fallback;

    private Table SkinTable()
    {
        var t = new Table(_script);
        t["GetMeasure"] = Method(t, a => _s.Measure(Str(a(0))) is { } m ? DynValue.NewTable(MeasureTable(m)) : DynValue.Nil);
        t["GetMeter"] = Method(t, a => _s.Meter(Str(a(0))) is { } m ? DynValue.NewTable(MeterTable(m)) : DynValue.Nil);
        t["GetVariable"] = Method(t, a =>
        {
            var value = _s.Variable(Str(a(0)));
            return value != null ? DynValue.NewString(value) : a(1).IsNil() ? DynValue.Nil : a(1);
        });
        t["ReplaceVariables"] = Method(t, a => DynValue.NewString(_s.Resolve(Str(a(0)))));
        t["ParseFormula"] = Method(t, a => RmExpr.TryEval(_s.Resolve(Str(a(0))), out var v) ? DynValue.NewNumber(v) : DynValue.Nil);
        t["MakePathAbsolute"] = Method(t, a => DynValue.NewString(_s.ResolvePath(Str(a(0)))));
        t["GetX"] = Method(t, _ => DynValue.NewNumber(0));
        t["GetY"] = Method(t, _ => DynValue.NewNumber(0));
        t["GetW"] = Method(t, _ => DynValue.NewNumber(_s.Width));
        t["GetH"] = Method(t, _ => DynValue.NewNumber(_s.Height));
        t["Bang"] = Method(t, a =>
        {
            var parts = new List<string>();
            for (var i = 0; !a(i).IsNil(); i++) parts.Add(Str(a(i)));
            if (parts.Count == 0) return DynValue.Nil;
            // SKIN:Bang("!SetOption", "Meter", "Key", value) — or one string of [!Bang …][…].
            if (parts.Count > 1 && parts[0].StartsWith('!')) _s.DoBang([parts[0][1..], .. parts.Skip(1)], null, redraw: false);
            else _s.Bang(string.Join(' ', parts), null);
            return DynValue.Nil;
        });
        return t;
    }

    private Table SelfTable()
    {
        var t = new Table(_script);
        t["GetName"] = Method(t, _ => DynValue.NewString(_m.Name));
        t["GetOption"] = Method(t, a => DynValue.NewString(_s.Opt(_m.Name, Str(a(0)), Str(a(1)))));
        t["GetNumberOption"] = Method(t, a => DynValue.NewNumber(_s.Num(_m.Name, Str(a(0)), NumOf(a(1)))));
        t["Enable"] = Method(t, _ => { _m.Disabled = false; return DynValue.Nil; });
        t["Disable"] = Method(t, _ => { _m.Disabled = true; return DynValue.Nil; });
        return t;
    }

    private Table MeasureTable(RmMeasure m)
    {
        if (_measures.TryGetValue(m.Name, out var cached)) return cached;
        var t = new Table(_script);
        t["GetValue"] = Method(t, _ => DynValue.NewNumber(m.Value));
        t["GetRelativeValue"] = Method(t, _ => DynValue.NewNumber(m.Percent));
        t["GetStringValue"] = Method(t, _ => DynValue.NewString(m.SectionValue()));
        t["GetMinValue"] = Method(t, _ => DynValue.NewNumber(m.Min));
        t["GetMaxValue"] = Method(t, _ => DynValue.NewNumber(m.Max));
        t["GetName"] = Method(t, _ => DynValue.NewString(m.Name));
        t["GetOption"] = Method(t, a => DynValue.NewString(_s.Opt(m.Name, Str(a(0)), Str(a(1)))));
        t["GetNumberOption"] = Method(t, a => DynValue.NewNumber(_s.Num(m.Name, Str(a(0)), NumOf(a(1)))));
        t["Enable"] = Method(t, _ => { m.Disabled = false; return DynValue.Nil; });
        t["Disable"] = Method(t, _ => { m.Disabled = true; return DynValue.Nil; });
        _measures[m.Name] = t;
        return t;
    }

    private Table MeterTable(RmMeter m)
    {
        if (_meters.TryGetValue(m.Name, out var cached)) return cached;
        var t = new Table(_script);
        t["GetName"] = Method(t, _ => DynValue.NewString(m.Name));
        t["GetX"] = Method(t, _ => DynValue.NewNumber(m.X));
        t["GetY"] = Method(t, _ => DynValue.NewNumber(m.Y));
        t["GetW"] = Method(t, _ => DynValue.NewNumber(m.EffW));
        t["GetH"] = Method(t, _ => DynValue.NewNumber(m.EffH));
        t["GetOption"] = Method(t, a => DynValue.NewString(_s.Opt(m.Name, Str(a(0)), Str(a(1)))));
        t["Show"] = Method(t, _ => { m.HiddenSet = false; return DynValue.Nil; });
        t["Hide"] = Method(t, _ => { m.HiddenSet = true; return DynValue.Nil; });
        t["SetX"] = Method(t, a => { _s.DoBang(["SetOption", m.Name, "X", Str(a(0))], null); return DynValue.Nil; });
        t["SetY"] = Method(t, a => { _s.DoBang(["SetOption", m.Name, "Y", Str(a(0))], null); return DynValue.Nil; });
        t["SetW"] = Method(t, a => { _s.DoBang(["SetOption", m.Name, "W", Str(a(0))], null); return DynValue.Nil; });
        t["SetH"] = Method(t, a => { _s.DoBang(["SetOption", m.Name, "H", Str(a(0))], null); return DynValue.Nil; });
        _meters[m.Name] = t;
        return t;
    }
}

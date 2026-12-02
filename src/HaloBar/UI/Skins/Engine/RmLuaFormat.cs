using System.Globalization;
using System.Text;
using MoonSharp.Interpreter;

namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// A fast string.format for skin scripts. MoonSharp's own is slow (visualizer scripts call it
/// hundreds of times a frame to build a shape's path), so the common C conversions are done here:
/// %d %i %u %c %x %X %o %e %E %f %F %g %G %s %q %% with flags, width and precision. Anything else
/// goes to the original.
/// </summary>
internal static class RmLuaFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static void Install(Script script)
    {
        if (script.Globals.Get("string") is not { Type: DataType.Table } strings) return;
        var original = strings.Table.Get("format");
        strings.Table["format"] = DynValue.NewCallback((ctx, args) =>
        {
            var result = Format(args);
            if (result != null) return DynValue.NewString(result);
            var all = new DynValue[args.Count];
            for (var i = 0; i < args.Count; i++) all[i] = args[i];
            return ctx.GetScript().Call(original, all);
        });
    }

    // Formats that are only text and plain %d (a path built point by point) take a fast road.
    private static readonly Dictionary<string, string[]?> Plain = new(StringComparer.Ordinal);
    [ThreadStatic] private static StringBuilder? _sb;

    /// <summary>"CurveTo %d,%d" → ["CurveTo ", ",", ""]: the text around each plain %d, or null if it has anything else.</summary>
    private static string[]? PlainParts(string fmt)
    {
        lock (Plain) return PlainPartsLocked(fmt);
    }

    private static string[]? PlainPartsLocked(string fmt)
    {
        if (Plain.TryGetValue(fmt, out var parts)) return parts;
        var list = new List<string>();
        var start = 0;
        for (var i = 0; i < fmt.Length; i++)
        {
            if (fmt[i] != '%') continue;
            if (i + 1 < fmt.Length && fmt[i + 1] == 'd')
            {
                list.Add(fmt[start..i]);
                start = i + 2;
                i++;
                continue;
            }
            list = null;
            break;
        }
        list?.Add(fmt[start..]);
        parts = list?.ToArray();
        if (Plain.Count < 512) Plain[fmt] = parts;
        return parts;
    }

    /// <summary>The formatted text, or null to let the original handle something unusual.</summary>
    internal static string? Format(CallbackArguments args)
    {
        if (args.Count == 0 || args[0].Type is not (DataType.String or DataType.Number)) return null;
        var fmt = args[0].CastToString();
        if (PlainParts(fmt) is { } plain && args.Count >= plain.Length)
        {
            var fast = _sb ??= new StringBuilder(64);
            fast.Clear();
            fast.Append(plain[0]);
            for (var k = 1; k < plain.Length; k++)
            {
                var v = args[k];
                if (v.Type != DataType.Number) { fast = null; break; }
                fast.Append((long)Math.Truncate(v.Number)).Append(plain[k]);
            }
            if (fast != null) return fast.ToString();
        }
        var sb = new StringBuilder(fmt.Length + 16);
        var next = 1;
        for (var i = 0; i < fmt.Length; i++)
        {
            var c = fmt[i];
            if (c != '%') { sb.Append(c); continue; }
            if (++i >= fmt.Length) return null;
            if (fmt[i] == '%') { sb.Append('%'); continue; }
            bool left = false, plus = false, space = false, zero = false, alt = false;
            for (; i < fmt.Length && fmt[i] is '-' or '+' or ' ' or '0' or '#'; i++)
            {
                switch (fmt[i])
                {
                    case '-': left = true; break;
                    case '+': plus = true; break;
                    case ' ': space = true; break;
                    case '0': zero = true; break;
                    case '#': alt = true; break;
                }
            }
            var width = 0;
            for (; i < fmt.Length && char.IsDigit(fmt[i]); i++) width = width * 10 + (fmt[i] - '0');
            var precision = -1;
            if (i < fmt.Length && fmt[i] == '.')
            {
                precision = 0;
                for (i++; i < fmt.Length && char.IsDigit(fmt[i]); i++) precision = precision * 10 + (fmt[i] - '0');
            }
            if (i >= fmt.Length || next >= args.Count) return null;
            var arg = args[next++];
            string body;
            var numeric = true;
            switch (fmt[i])
            {
                case 'd': case 'i': case 'u':
                {
                    if (!TryNumber(arg, out var n)) return null;
                    var v = (long)Math.Truncate(n);
                    body = Math.Abs(v).ToString(Inv);
                    if (precision >= 0) body = body.PadLeft(precision, '0');
                    body = Sign(v < 0, plus, space) + body;
                    break;
                }
                case 'x': case 'X': case 'o':
                {
                    if (!TryNumber(arg, out var n)) return null;
                    var v = (long)Math.Truncate(n);
                    body = fmt[i] == 'o' ? Convert.ToString(v, 8) : v.ToString(fmt[i] == 'x' ? "x" : "X", Inv);
                    if (precision >= 0) body = body.PadLeft(precision, '0');
                    if (alt && v != 0) body = (fmt[i] == 'o' ? "0" : fmt[i] == 'x' ? "0x" : "0X") + body;
                    break;
                }
                case 'c':
                    if (!TryNumber(arg, out var code)) return null;
                    body = ((char)(int)code).ToString();
                    numeric = false;
                    break;
                case 'f': case 'F':
                {
                    if (!TryNumber(arg, out var n)) return null;
                    body = Sign(n < 0, plus, space) + Math.Abs(n).ToString("F" + (precision < 0 ? 6 : precision), Inv);
                    break;
                }
                case 'e': case 'E':
                {
                    if (!TryNumber(arg, out var n)) return null;
                    var s = Math.Abs(n).ToString((fmt[i] == 'e' ? "e" : "E") + (precision < 0 ? 6 : precision), Inv);
                    // C writes at least two exponent digits (1.5e+03), .NET three.
                    var at = s.IndexOfAny(['e', 'E']);
                    if (at > 0 && at + 2 < s.Length)
                    {
                        var exp = int.Parse(s[(at + 1)..], Inv);
                        s = s[..(at + 1)] + (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", Inv);
                    }
                    body = Sign(n < 0, plus, space) + s;
                    break;
                }
                case 'g': case 'G':
                {
                    if (!TryNumber(arg, out var n)) return null;
                    var p = precision < 0 ? 6 : Math.Max(1, precision);
                    var s = Math.Abs(n).ToString((fmt[i] == 'g' ? "g" : "G") + p, Inv);
                    body = Sign(n < 0, plus, space) + s;
                    break;
                }
                case 's':
                    body = Text(arg);
                    if (precision >= 0 && body.Length > precision) body = body[..precision];
                    numeric = false;
                    break;
                case 'q':
                    body = "\"" + Text(arg).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\0", "\\0") + "\"";
                    numeric = false;
                    break;
                default:
                    return null;
            }
            if (body.Length < width)
            {
                if (left) body = body.PadRight(width);
                else if (zero && numeric)
                {
                    var signed = body.Length > 0 && body[0] is '-' or '+' or ' ';
                    body = signed ? body[0] + body[1..].PadLeft(width - 1, '0') : body.PadLeft(width, '0');
                }
                else body = body.PadLeft(width);
            }
            sb.Append(body);
        }
        return sb.ToString();
    }

    private static string Sign(bool negative, bool plus, bool space) => negative ? "-" : plus ? "+" : space ? " " : "";

    private static bool TryNumber(DynValue v, out double n)
    {
        if (v.Type == DataType.Number) { n = v.Number; return true; }
        if (v.Type == DataType.String && double.TryParse(v.String.Trim(), NumberStyles.Float, Inv, out n)) return true;
        n = 0;
        return false;
    }

    /// <summary>tostring() as Lua 5.1 writes it: whole numbers without a decimal point.</summary>
    private static string Text(DynValue v) => v.Type switch
    {
        DataType.Number => v.Number == Math.Floor(v.Number) && Math.Abs(v.Number) < 1e15 ? ((long)v.Number).ToString(Inv) : v.Number.ToString("0.##############", Inv),
        DataType.String => v.String,
        DataType.Nil => "nil",
        DataType.Boolean => v.Boolean ? "true" : "false",
        _ => v.ToPrintString(),
    };
}

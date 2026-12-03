using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// the classic format's formula language: numbers, + - * / % and ** (power), comparisons (= &lt;&gt; &lt; &gt; &lt;= &gt;=),
/// &amp;&amp; || !, the ternary ?:, and functions such as Round, Floor, Min, Clamp and Sin. Names are
/// looked up through a callback (Calc measures use measure names and Counter).
/// </summary>
/// <remarks>
/// A skin's formulas are mostly the same text with different numbers in it each frame (a measure's
/// value filled in). So a formula is read once into a small tree with its numbers taken out as slots,
/// kept by its shape, and the next time only the numbers are picked out of the text and the tree run.
/// </remarks>
internal static class RmExpr
{
    public static double Eval(string text, Func<string, double?>? ident = null)
    {
        var (node, slots) = Prepare(text);
        return node(slots, ident);
    }

    public static bool TryEval(string text, out double value, Func<string, double?>? ident = null)
    {
        try
        {
            value = Eval(text, ident);
            if (double.IsNaN(value) || double.IsInfinity(value)) value = 0;
            return true;
        }
        catch
        {
            value = 0;
            return false;
        }
    }

    // ───────────────────────────── compiled formulas ─────────────────────────────

    private delegate double Node(double[] slots, Func<string, double?>? ident);

    private const char Slot = '\u0001';

    /// <summary>A formula's shape (numbers replaced by slots) → its tree, or the error reading it gave.</summary>
    private static readonly ConcurrentDictionary<string, (Node? Node, string? Error)> Compiled = new(StringComparer.Ordinal);

    private static (Node Node, double[] Slots) Prepare(string text)
    {
        if (text.IndexOf(Slot) >= 0) throw new FormatException($"Unexpected '{Slot}'");
        if (Shape(text) is not var (shape, slots)) return (Compile(text), []); // an odd number: read it plainly (and fail as before)
        if (!Compiled.TryGetValue(shape, out var entry))
        {
            try { entry = (Compile(shape), null); }
            catch (FormatException ex) { entry = (null, ex.Message); }
            catch (OverflowException ex) { entry = (null, ex.Message); }
            if (Compiled.Count > 4096) Compiled.Clear(); // texts built on the fly can't pile up
            Compiled[shape] = entry;
        }
        if (entry.Node == null) throw new FormatException(entry.Error);
        return (entry.Node, slots);
    }

    private static Node Compile(string text)
    {
        var p = new Parser(text);
        var node = p.Ternary();
        p.Ws();
        if (!p.AtEnd) throw new FormatException($"Unexpected '{text[p.Pos..]}'");
        return node;
    }

    private static bool IdentStart(char c) => char.IsLetter(c) || c == '_' || c == '$' || c == '@';
    private static bool IdentPart(char c) => char.IsLetterOrDigit(c) || c is '_' or '.' or '$' or '@';

    /// <summary>
    /// The formula with every number replaced by a slot, and the numbers in order; null when a
    /// number can't be read (the plain reading then reports it as before).
    /// </summary>
    private static (string Shape, double[] Slots)? Shape(string s)
    {
        StringBuilder? sb = null;
        List<double>? values = null;
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (IdentStart(c))
            {
                var start = i;
                while (i < s.Length && IdentPart(s[i])) i++;
                sb?.Append(s, start, i - start);
                continue;
            }
            if (char.IsDigit(c) || c == '.')
            {
                if (ReadNumber(s, ref i, out var start) is not { } v) return null;
                sb ??= new StringBuilder(s.Length).Append(s, 0, start);
                (values ??= []).Add(v);
                sb.Append(Slot);
                continue;
            }
            sb?.Append(c);
            i++;
        }
        return sb == null ? (s, []) : (sb.ToString(), values!.ToArray());
    }

    /// <summary>Reads a number exactly as the parser does (0x/0b/0o prefixes, decimals, exponents).</summary>
    private static double? ReadNumber(string s, ref int i, out int start)
    {
        start = i;
        if (s[i] == '0' && i + 1 < s.Length && s[i + 1] is 'x' or 'X' or 'b' or 'B' or 'o' or 'O')
        {
            var radix = char.ToLowerInvariant(s[i + 1]) switch { 'x' => 16, 'b' => 2, _ => 8 };
            i += 2;
            var from = i;
            while (i < s.Length && Uri.IsHexDigit(s[i])) i++;
            try { return Convert.ToInt64(s[from..i], radix); }
            catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException) { return null; }
        }
        while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
        if (i < s.Length && s[i] is 'e' or 'E' && i + 1 < s.Length && (char.IsDigit(s[i + 1]) || (s[i + 1] is '+' or '-' && i + 2 < s.Length && char.IsDigit(s[i + 2]))))
        {
            i += 2;
            while (i < s.Length && char.IsDigit(s[i])) i++;
        }
        return double.TryParse(s.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private sealed class Parser(string s)
    {
        private int _i;
        private int _slot;
        public int Pos => _i;
        public bool AtEnd => _i >= s.Length;

        public void Ws()
        {
            while (_i < s.Length && char.IsWhiteSpace(s[_i])) _i++;
        }

        private bool Peek(string op)
        {
            Ws();
            return string.CompareOrdinal(s, _i, op, 0, op.Length) == 0;
        }

        private bool Eat(string op)
        {
            if (!Peek(op)) return false;
            _i += op.Length;
            return true;
        }

        public Node Ternary()
        {
            var c = Or();
            if (!Eat("?")) return c;
            var a = Ternary();
            if (!Eat(":")) throw new FormatException("Missing ':'");
            var b = Ternary();
            return (k, id) =>
            {
                var cv = c(k, id);
                var av = a(k, id);
                var bv = b(k, id);
                return cv != 0 ? av : bv;
            };
        }

        private Node Or()
        {
            var v = And();
            while (Eat("||")) { var l = v; var r = And(); v = (k, id) => { var lv = l(k, id); var rv = r(k, id); return lv != 0 || rv != 0 ? 1 : 0; }; }
            return v;
        }

        private Node And()
        {
            var v = BitOr();
            while (Eat("&&")) { var l = v; var r = BitOr(); v = (k, id) => { var lv = l(k, id); var rv = r(k, id); return lv != 0 && rv != 0 ? 1 : 0; }; }
            return v;
        }

        private Node BitOr()
        {
            var v = BitAnd();
            while (Peek("|") && !Peek("||")) { _i++; var l = v; var r = BitAnd(); v = (k, id) => (long)l(k, id) | (long)r(k, id); }
            return v;
        }

        private Node BitAnd()
        {
            var v = Compare();
            while (Peek("&") && !Peek("&&")) { _i++; var l = v; var r = Compare(); v = (k, id) => (long)l(k, id) & (long)r(k, id); }
            return v;
        }

        private Node Compare()
        {
            var v = Shift();
            while (true)
            {
                var l = v;
                if (Eat("<=")) { var r = Shift(); v = (k, id) => l(k, id) <= r(k, id) ? 1 : 0; }
                else if (Eat(">=")) { var r = Shift(); v = (k, id) => l(k, id) >= r(k, id) ? 1 : 0; }
                else if (Eat("<>") || Eat("!=")) { var r = Shift(); v = (k, id) => l(k, id) != r(k, id) ? 1 : 0; }
                else if (Eat("==") || Eat("=")) { var r = Shift(); v = (k, id) => l(k, id) == r(k, id) ? 1 : 0; }
                else if (Peek("<") && !Peek("<<")) { _i++; var r = Shift(); v = (k, id) => l(k, id) < r(k, id) ? 1 : 0; }
                else if (Peek(">") && !Peek(">>")) { _i++; var r = Shift(); v = (k, id) => l(k, id) > r(k, id) ? 1 : 0; }
                else return v;
            }
        }

        private Node Shift()
        {
            var v = Add();
            while (true)
            {
                var l = v;
                if (Eat("<<")) { var r = Add(); v = (k, id) => (long)l(k, id) << (int)r(k, id); }
                else if (Eat(">>")) { var r = Add(); v = (k, id) => (long)l(k, id) >> (int)r(k, id); }
                else return v;
            }
        }

        private Node Add()
        {
            var v = Mul();
            while (true)
            {
                var l = v;
                if (Eat("+")) { var r = Mul(); v = (k, id) => l(k, id) + r(k, id); }
                else if (Eat("-")) { var r = Mul(); v = (k, id) => l(k, id) - r(k, id); }
                else return v;
            }
        }

        private Node Mul()
        {
            var v = Unary();
            while (true)
            {
                var l = v;
                if (Peek("*") && !Peek("**")) { _i++; var r = Unary(); v = (k, id) => l(k, id) * r(k, id); }
                else if (Eat("/")) { var r = Unary(); v = (k, id) => { var a = l(k, id); var d = r(k, id); return d == 0 ? 0 : a / d; }; }
                else if (Eat("%")) { var r = Unary(); v = (k, id) => { var a = l(k, id); var d = r(k, id); return d == 0 ? 0 : a % d; }; }
                else return v;
            }
        }

        private Node Unary()
        {
            if (Eat("-")) { var u = Unary(); return (k, id) => -u(k, id); }
            if (Eat("+")) return Unary();
            if (Peek("!") && !Peek("!=")) { _i++; var u = Unary(); return (k, id) => u(k, id) == 0 ? 1 : 0; }
            if (Eat("~")) { var u = Unary(); return (k, id) => ~(long)u(k, id); }
            return Pow();
        }

        private Node Pow()
        {
            var b = Atom();
            if (Eat("**") || Eat("^")) { var e = Unary(); return (k, id) => { var bv = b(k, id); return Math.Pow(bv, e(k, id)); }; }
            return b;
        }

        private Node Atom()
        {
            Ws();
            if (_i >= s.Length) throw new FormatException("Unexpected end");
            var c = s[_i];
            if (c == '(')
            {
                _i++;
                var v = Ternary();
                if (!Eat(")")) throw new FormatException("Missing ')'");
                return v;
            }
            if (c == Slot)
            {
                _i++;
                var n = _slot++;
                return (k, _) => k[n];
            }
            if (char.IsDigit(c) || c == '.')
            {
                // Only when a number couldn't be taken out as a slot: read it here (and fail as before).
                var at = _i;
                if (ReadNumber(s, ref _i, out _) is { } d) return (_, _) => d;
                _i = at;
                return Number();
            }
            if (IdentStart(c))
            {
                var start = _i;
                while (_i < s.Length && IdentPart(s[_i])) _i++;
                var name = s[start.._i];
                if (Peek("("))
                {
                    _i++;
                    var args = new List<Node>();
                    if (!Peek(")"))
                        do args.Add(Ternary()); while (Eat(","));
                    if (!Eat(")")) throw new FormatException("Missing ')'");
                    return Call(name, [.. args]);
                }
                switch (name.ToLowerInvariant())
                {
                    case "pi": return (_, _) => Math.PI;
                    case "e": return (_, _) => Math.E;
                }
                return (_, id) => id?.Invoke(name) ?? 0;
            }
            throw new FormatException($"Unexpected '{c}'");
        }

        private Node Number()
        {
            if (s[_i] == '0' && _i + 1 < s.Length && s[_i + 1] is 'x' or 'X' or 'b' or 'B' or 'o' or 'O')
            {
                var radix = char.ToLowerInvariant(s[_i + 1]) switch { 'x' => 16, 'b' => 2, _ => 8 };
                _i += 2;
                var start = _i;
                while (_i < s.Length && Uri.IsHexDigit(s[_i])) _i++;
                double h = Convert.ToInt64(s[start.._i], radix);
                return (_, _) => h;
            }
            var from = _i;
            while (_i < s.Length && (char.IsDigit(s[_i]) || s[_i] == '.')) _i++;
            if (_i < s.Length && s[_i] is 'e' or 'E' && _i + 1 < s.Length && (char.IsDigit(s[_i + 1]) || (s[_i + 1] is '+' or '-' && _i + 2 < s.Length && char.IsDigit(s[_i + 2]))))
            {
                _i += 2;
                while (_i < s.Length && char.IsDigit(s[_i])) _i++;
            }
            var v = double.Parse(s.AsSpan(from, _i - from), NumberStyles.Float, CultureInfo.InvariantCulture);
            return (_, _) => v;
        }

        private static Node Call(string name, Node[] a)
        {
            Node A(int i) => i < a.Length ? a[i] : (_, _) => 0;
            Node One(Func<double, double> f) { var x = A(0); return (k, id) => f(x(k, id)); }
            double[] All(double[] k, Func<string, double?>? id)
            {
                var values = new double[a.Length];
                for (var i = 0; i < a.Length; i++) values[i] = a[i](k, id);
                return values;
            }
            // Every argument is worked out (in order) even where a function ignores some, as before.
            Node Each(Func<double[], double> f) => (k, id) => f(All(k, id));
            return name.ToLowerInvariant() switch
            {
                "abs" => Each(v => Math.Abs(Arg(v, 0))),
                "acos" => Each(v => Math.Acos(Arg(v, 0))),
                "asin" => Each(v => Math.Asin(Arg(v, 0))),
                "atan" => Each(v => Math.Atan(Arg(v, 0))),
                "atan2" => Each(v => Math.Atan2(Arg(v, 0), Arg(v, 1))),
                "ceil" => Each(v => Math.Ceiling(Arg(v, 0))),
                "cos" => Each(v => Math.Cos(Arg(v, 0))),
                "cosh" => Each(v => Math.Cosh(Arg(v, 0))),
                "exp" => Each(v => Math.Exp(Arg(v, 0))),
                "floor" => Each(v => Math.Floor(Arg(v, 0))),
                "frac" => Each(v => Arg(v, 0) - Math.Truncate(Arg(v, 0))),
                "trunc" or "int" => Each(v => Math.Truncate(Arg(v, 0))),
                "ln" => Each(v => Math.Log(Arg(v, 0))),
                "log" => Each(v => Math.Log10(Arg(v, 0))),
                "log2" => Each(v => Math.Log2(Arg(v, 0))),
                "max" => Each(v => v.Length == 0 ? 0 : v.Max()),
                "min" => Each(v => v.Length == 0 ? 0 : v.Min()),
                "round" => Each(v => Math.Round(Arg(v, 0), (int)Math.Clamp(Arg(v, 1), 0, 15), MidpointRounding.AwayFromZero)),
                "sgn" or "sign" => Each(v => Math.Sign(Arg(v, 0))),
                "sin" => a.Length == 1 ? One(Math.Sin) : Each(v => Math.Sin(Arg(v, 0))),
                "sinh" => Each(v => Math.Sinh(Arg(v, 0))),
                "sqrt" => Each(v => Math.Sqrt(Arg(v, 0))),
                "tan" => Each(v => Math.Tan(Arg(v, 0))),
                "tanh" => Each(v => Math.Tanh(Arg(v, 0))),
                "clamp" => Each(v => Math.Clamp(Arg(v, 0), Math.Min(Arg(v, 1), Arg(v, 2)), Math.Max(Arg(v, 1), Arg(v, 2)))),
                "rad" => Each(v => Arg(v, 0) * Math.PI / 180),
                "deg" => Each(v => Arg(v, 0) * 180 / Math.PI),
                "random" => Each(v => Random.Shared.NextDouble() * (v.Length >= 2 ? Arg(v, 1) - Arg(v, 0) : 1) + (v.Length >= 2 ? Arg(v, 0) : 0)),
                _ => throw new FormatException($"Unknown function {name}"),
            };
        }

        private static double Arg(double[] v, int i) => i < v.Length ? v[i] : 0;
    }
}

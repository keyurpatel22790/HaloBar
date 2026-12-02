using System.Globalization;

namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// the classic format's formula language: numbers, + - * / % and ** (power), comparisons (= &lt;&gt; &lt; &gt; &lt;= &gt;=),
/// &amp;&amp; || !, the ternary ?:, and functions such as Round, Floor, Min, Clamp and Sin. Names are
/// looked up through a callback (Calc measures use measure names and Counter).
/// </summary>
internal static class RmExpr
{
    public static double Eval(string text, Func<string, double?>? ident = null)
    {
        var p = new Parser(text, ident);
        var v = p.Ternary();
        p.Ws();
        if (!p.AtEnd) throw new FormatException($"Unexpected '{text[p.Pos..]}'");
        return v;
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

    private sealed class Parser(string s, Func<string, double?>? ident)
    {
        private int _i;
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

        public double Ternary()
        {
            var c = Or();
            if (!Eat("?")) return c;
            var a = Ternary();
            if (!Eat(":")) throw new FormatException("Missing ':'");
            var b = Ternary();
            return c != 0 ? a : b;
        }

        private double Or()
        {
            var v = And();
            while (Eat("||")) { var r = And(); v = v != 0 || r != 0 ? 1 : 0; }
            return v;
        }

        private double And()
        {
            var v = BitOr();
            while (Eat("&&")) { var r = BitOr(); v = v != 0 && r != 0 ? 1 : 0; }
            return v;
        }

        private double BitOr()
        {
            var v = BitAnd();
            while (Peek("|") && !Peek("||")) { _i++; v = (long)v | (long)BitAnd(); }
            return v;
        }

        private double BitAnd()
        {
            var v = Compare();
            while (Peek("&") && !Peek("&&")) { _i++; v = (long)v & (long)Compare(); }
            return v;
        }

        private double Compare()
        {
            var v = Shift();
            while (true)
            {
                if (Eat("<=")) v = v <= Shift() ? 1 : 0;
                else if (Eat(">=")) v = v >= Shift() ? 1 : 0;
                else if (Eat("<>") || Eat("!=")) v = v != Shift() ? 1 : 0;
                else if (Eat("==") || Eat("=")) v = v == Shift() ? 1 : 0;
                else if (Peek("<") && !Peek("<<")) { _i++; v = v < Shift() ? 1 : 0; }
                else if (Peek(">") && !Peek(">>")) { _i++; v = v > Shift() ? 1 : 0; }
                else return v;
            }
        }

        private double Shift()
        {
            var v = Add();
            while (true)
            {
                if (Eat("<<")) v = (long)v << (int)Add();
                else if (Eat(">>")) v = (long)v >> (int)Add();
                else return v;
            }
        }

        private double Add()
        {
            var v = Mul();
            while (true)
            {
                if (Eat("+")) v += Mul();
                else if (Eat("-")) v -= Mul();
                else return v;
            }
        }

        private double Mul()
        {
            var v = Unary();
            while (true)
            {
                if (Peek("*") && !Peek("**")) { _i++; v *= Unary(); }
                else if (Eat("/")) { var d = Unary(); v = d == 0 ? 0 : v / d; }
                else if (Eat("%")) { var d = Unary(); v = d == 0 ? 0 : v % d; }
                else return v;
            }
        }

        private double Unary()
        {
            if (Eat("-")) return -Unary();
            if (Eat("+")) return Unary();
            if (Peek("!") && !Peek("!=")) { _i++; return Unary() == 0 ? 1 : 0; }
            if (Eat("~")) return ~(long)Unary();
            return Pow();
        }

        private double Pow()
        {
            var b = Atom();
            if (Eat("**") || Eat("^")) return Math.Pow(b, Unary());
            return b;
        }

        private double Atom()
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
            if (char.IsDigit(c) || c == '.') return Number();
            if (char.IsLetter(c) || c == '_' || c == '$' || c == '@')
            {
                var start = _i;
                while (_i < s.Length && (char.IsLetterOrDigit(s[_i]) || s[_i] is '_' or '.' or '$' or '@')) _i++;
                var name = s[start.._i];
                if (Peek("("))
                {
                    _i++;
                    var args = new List<double>();
                    if (!Peek(")"))
                        do args.Add(Ternary()); while (Eat(","));
                    if (!Eat(")")) throw new FormatException("Missing ')'");
                    return Call(name, args);
                }
                switch (name.ToLowerInvariant())
                {
                    case "pi": return Math.PI;
                    case "e": return Math.E;
                }
                return ident?.Invoke(name) ?? 0;
            }
            throw new FormatException($"Unexpected '{c}'");
        }

        private double Number()
        {
            if (s[_i] == '0' && _i + 1 < s.Length && s[_i + 1] is 'x' or 'X' or 'b' or 'B' or 'o' or 'O')
            {
                var radix = char.ToLowerInvariant(s[_i + 1]) switch { 'x' => 16, 'b' => 2, _ => 8 };
                _i += 2;
                var start = _i;
                while (_i < s.Length && Uri.IsHexDigit(s[_i])) _i++;
                return Convert.ToInt64(s[start.._i], radix);
            }
            var from = _i;
            while (_i < s.Length && (char.IsDigit(s[_i]) || s[_i] == '.')) _i++;
            if (_i < s.Length && s[_i] is 'e' or 'E' && _i + 1 < s.Length && (char.IsDigit(s[_i + 1]) || (s[_i + 1] is '+' or '-' && _i + 2 < s.Length && char.IsDigit(s[_i + 2]))))
            {
                _i += 2;
                while (_i < s.Length && char.IsDigit(s[_i])) _i++;
            }
            return double.Parse(s[from.._i], NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static double Call(string name, List<double> a)
        {
            double A(int i) => i < a.Count ? a[i] : 0;
            return name.ToLowerInvariant() switch
            {
                "abs" => Math.Abs(A(0)),
                "acos" => Math.Acos(A(0)),
                "asin" => Math.Asin(A(0)),
                "atan" => Math.Atan(A(0)),
                "atan2" => Math.Atan2(A(0), A(1)),
                "ceil" => Math.Ceiling(A(0)),
                "cos" => Math.Cos(A(0)),
                "cosh" => Math.Cosh(A(0)),
                "exp" => Math.Exp(A(0)),
                "floor" => Math.Floor(A(0)),
                "frac" => A(0) - Math.Truncate(A(0)),
                "trunc" or "int" => Math.Truncate(A(0)),
                "ln" => Math.Log(A(0)),
                "log" => Math.Log10(A(0)),
                "log2" => Math.Log2(A(0)),
                "max" => a.Count == 0 ? 0 : a.Max(),
                "min" => a.Count == 0 ? 0 : a.Min(),
                "round" => Math.Round(A(0), (int)Math.Clamp(A(1), 0, 15), MidpointRounding.AwayFromZero),
                "sgn" or "sign" => Math.Sign(A(0)),
                "sin" => Math.Sin(A(0)),
                "sinh" => Math.Sinh(A(0)),
                "sqrt" => Math.Sqrt(A(0)),
                "tan" => Math.Tan(A(0)),
                "tanh" => Math.Tanh(A(0)),
                "clamp" => Math.Clamp(A(0), Math.Min(A(1), A(2)), Math.Max(A(1), A(2))),
                "rad" => A(0) * Math.PI / 180,
                "deg" => A(0) * 180 / Math.PI,
                "random" => Random.Shared.NextDouble() * (a.Count >= 2 ? A(1) - A(0) : 1) + (a.Count >= 2 ? A(0) : 0),
                _ => throw new FormatException($"Unknown function {name}"),
            };
        }
    }
}

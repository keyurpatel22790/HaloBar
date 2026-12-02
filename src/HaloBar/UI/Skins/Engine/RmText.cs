using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HaloBar.UI.Skins.Engine;

/// <summary>Text helpers for classic skin skins: strftime dates, number scaling, Substitute, PCRE regexes, INI files.</summary>
internal static class RmText
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ───────────────────────────── dates ─────────────────────────────

    /// <summary>C strftime as the classic format's Time measure uses it (%A, %d, %#H for no leading zero, …).</summary>
    public static string Strftime(DateTime t, string fmt)
    {
        var sb = new StringBuilder();
        var culture = CultureInfo.CurrentCulture;
        for (var i = 0; i < fmt.Length; i++)
        {
            if (fmt[i] != '%' || i + 1 >= fmt.Length) { sb.Append(fmt[i]); continue; }
            i++;
            var bare = false;
            if (fmt[i] == '#' && i + 1 < fmt.Length) { bare = true; i++; }
            string Two(int v) => bare ? v.ToString(Inv) : v.ToString("00", Inv);
            var yday = t.DayOfYear - 1;
            var wday = (int)t.DayOfWeek;
            sb.Append(fmt[i] switch
            {
                'a' => t.ToString("ddd", culture),
                'A' => t.ToString("dddd", culture),
                'b' or 'h' => t.ToString("MMM", culture),
                'B' => t.ToString("MMMM", culture),
                'c' => bare ? t.ToString("D", culture) + " " + t.ToString("T", culture) : t.ToString("G", culture),
                'C' => Two(t.Year / 100),
                'd' => Two(t.Day),
                'D' => t.ToString("MM/dd/yy", Inv),
                'e' => t.Day.ToString(Inv).PadLeft(bare ? 0 : 2),
                'F' => t.ToString("yyyy-MM-dd", Inv),
                'g' => Two(ISOWeek.GetYear(t) % 100),
                'G' => ISOWeek.GetYear(t).ToString(Inv),
                'H' => Two(t.Hour),
                'I' => Two(t.Hour % 12 == 0 ? 12 : t.Hour % 12),
                'j' => bare ? t.DayOfYear.ToString(Inv) : t.DayOfYear.ToString("000", Inv),
                'm' => Two(t.Month),
                'M' => Two(t.Minute),
                'n' => "\n",
                'p' => t.Hour < 12 ? AmPm(culture.DateTimeFormat.AMDesignator, "AM") : AmPm(culture.DateTimeFormat.PMDesignator, "PM"),
                'r' => t.ToString("hh:mm:ss tt", Inv),
                'R' => t.ToString("HH:mm", Inv),
                'S' => Two(t.Second),
                't' => "\t",
                'T' => t.ToString("HH:mm:ss", Inv),
                'u' => (wday == 0 ? 7 : wday).ToString(Inv),
                'U' => Two((yday + 7 - wday) / 7),
                'V' => Two(ISOWeek.GetWeekOfYear(t)),
                'w' => wday.ToString(Inv),
                'W' => Two((yday + 7 - (wday + 6) % 7) / 7),
                'x' => bare ? t.ToString("D", culture) : t.ToString("d", culture),
                'X' => t.ToString("T", culture),
                'y' => Two(t.Year % 100),
                'Y' => t.Year.ToString(Inv),
                'z' => t.ToString("zzz", Inv).Replace(":", ""),
                'Z' => TimeZoneInfo.Local.IsDaylightSavingTime(t) ? TimeZoneInfo.Local.DaylightName : TimeZoneInfo.Local.StandardName,
                '%' => "%",
                var other => "%" + other,
            });
        }
        return sb.ToString();
    }

    private static string AmPm(string local, string fallback) => string.IsNullOrEmpty(local) ? fallback : local;

    /// <summary>Uptime's printf-like format: %4!i!d %3!i!:%2!02i! (4 days, 3 hours, 2 minutes, 1 seconds).</summary>
    public static string Uptime(TimeSpan up, string fmt, bool daysIntoHours)
    {
        var parts = new long[] { up.Seconds, up.Minutes, daysIntoHours ? (long)up.TotalHours : up.Hours, up.Days };
        return Regex.Replace(fmt, @"%(\d)!(0?)(\d*)[iIdu]!", m =>
        {
            var n = int.Parse(m.Groups[1].Value, Inv);
            var v = n is >= 1 and <= 4 ? parts[n - 1] : 0;
            var width = m.Groups[3].Value.Length > 0 ? int.Parse(m.Groups[3].Value, Inv) : 0;
            return v.ToString(Inv).PadLeft(width, m.Groups[2].Value == "0" ? '0' : ' ');
        });
    }

    // ───────────────────────────── numbers ─────────────────────────────

    private static readonly string[] Suffixes = [" ", " k", " M", " G", " T", " P"];

    /// <summary>A number as a String meter shows it: AutoScale 1 (1024s), 2 (1000s), 1k/2k (from kilo), and NumOfDecimals.</summary>
    public static string Number(double value, int decimals, string autoScale)
    {
        var auto = autoScale.Trim().ToLowerInvariant();
        if (auto is "" or "0") return value.ToString("F" + Math.Clamp(decimals < 0 ? 0 : decimals, 0, 10), Inv);
        var step = auto.StartsWith('2') ? 1000.0 : 1024.0;
        var index = auto.EndsWith('k') ? 1 : 0;
        var scaled = value / Math.Pow(step, index);
        while (Math.Abs(scaled) >= step && index < Suffixes.Length - 1) { scaled /= step; index++; }
        var d = decimals >= 0 ? decimals : index > 0 ? 1 : 0;
        return scaled.ToString("F" + Math.Clamp(d, 0, 10), Inv) + Suffixes[index];
    }

    public static double ParseNumber(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        return double.TryParse(s.Trim(), NumberStyles.Float, Inv, out var v) ? v : 0;
    }

    public static bool TryNumber(string? s, out double v)
    {
        v = 0;
        return !string.IsNullOrWhiteSpace(s) && double.TryParse(s.Trim(), NumberStyles.Float, Inv, out v);
    }

    // ───────────────────────────── Substitute ─────────────────────────────

    /// <summary>Substitute="a":"b","c":"d" as pairs (quotes optional, single or double).</summary>
    public static List<(string From, string To)> ParseSubstitute(string text)
    {
        var words = new List<string>();
        var seps = new List<char>();
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) break;
            string word;
            if (text[i] is '"' or '\'')
            {
                var q = text[i];
                var end = text.IndexOf(q, i + 1);
                if (end < 0) end = text.Length;
                word = text[(i + 1)..end];
                i = Math.Min(text.Length, end + 1);
            }
            else
            {
                var start = i;
                while (i < text.Length && text[i] is not (':' or ',')) i++;
                word = text[start..i].Trim();
            }
            words.Add(word);
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i < text.Length && text[i] is ':' or ',') { seps.Add(text[i]); i++; }
        }
        var pairs = new List<(string, string)>();
        for (var w = 0; w + 1 < words.Count; w += 2) pairs.Add((words[w], words[w + 1]));
        return pairs;
    }

    public static string Substitute(string value, List<(string From, string To)> pairs, bool regex)
    {
        foreach (var (from, to) in pairs)
        {
            if (regex)
            {
                try
                {
                    var replacement = Regex.Replace(to.Replace("$", "$$"), @"\\(\d)", "$${$1}");
                    value = Regex.Replace(value, Pcre(from), replacement, RegexOptions.None, TimeSpan.FromMilliseconds(200));
                }
                catch { /* a pattern .NET can't read: leave the text as it is */ }
            }
            else if (from.Length == 0)
            {
                if (value.Length == 0) value = to;
            }
            else value = value.Replace(from, to);
        }
        return value;
    }

    // ───────────────────────────── regex ─────────────────────────────

    /// <summary>
    /// A PCRE pattern as .NET reads it. classic skin skins often start with (?siU): U (ungreedy) isn't a
    /// .NET option, so it's dropped and every quantifier's greediness flipped instead.
    /// </summary>
    public static string Pcre(string pattern)
    {
        var ungreedy = false;
        pattern = Regex.Replace(pattern, @"\(\?([a-zA-Z]*)([:)])", m =>
        {
            var flags = m.Groups[1].Value;
            if (!flags.Contains('U')) return m.Value;
            ungreedy = true;
            flags = flags.Replace("U", "");
            if (flags.Length == 0 && m.Groups[2].Value == ")") return "";
            return "(?" + flags + m.Groups[2].Value;
        });
        if (!ungreedy) return pattern;
        var sb = new StringBuilder();
        var inClass = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length) { sb.Append(c).Append(pattern[++i]); continue; }
            if (inClass)
            {
                sb.Append(c);
                if (c == ']') inClass = false;
                continue;
            }
            if (c == '[')
            {
                inClass = true;
                sb.Append(c);
                if (i + 1 < pattern.Length && pattern[i + 1] == '^') sb.Append(pattern[++i]);
                if (i + 1 < pattern.Length && pattern[i + 1] == ']') sb.Append(pattern[++i]);
                continue;
            }
            if (c == '(' && i + 1 < pattern.Length && pattern[i + 1] == '?') { sb.Append("(?"); i++; continue; }
            var quantifier = c is '*' or '+' or '?';
            if (c == '{' && Regex.Match(pattern[i..], @"^\{\d+(,\d*)?\}") is { Success: true } q)
            {
                sb.Append(q.Value);
                i += q.Length - 1;
                quantifier = true;
            }
            else sb.Append(c);
            if (!quantifier) continue;
            if (i + 1 < pattern.Length && pattern[i + 1] == '?') i++;          // lazy in PCRE-U = greedy
            else if (i + 1 < pattern.Length && pattern[i + 1] == '+') { }       // possessive: leave
            else sb.Append('?');
        }
        return sb.ToString();
    }

    // ───────────────────────────── files ─────────────────────────────

    /// <summary>A classic skin text file in whatever it was saved as: UTF-16 (common), UTF-8, or ANSI.</summary>
    public static string ReadFile(string path) => Decode(File.ReadAllBytes(path), out _);

    public static string Decode(byte[] bytes, out Encoding encoding)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) { encoding = new UnicodeEncoding(false, true); return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2); }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) { encoding = new UnicodeEncoding(true, true); return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2); }
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) { encoding = new UTF8Encoding(true); return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3); }
        try
        {
            encoding = new UTF8Encoding(false);
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            encoding = Encoding.Latin1;
            return Encoding.Latin1.GetString(bytes);
        }
    }

    /// <summary>Sets Key=Value in [Section] of an INI file, keeping its encoding (for !WriteKeyValue).</summary>
    public static void WriteKey(string path, string section, string key, string value)
    {
        var bytes = File.Exists(path) ? File.ReadAllBytes(path) : [];
        var lines = Decode(bytes, out var encoding).Replace("\r\n", "\n").Split('\n').ToList();
        var inSection = false;
        var sectionEnd = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (inSection) { sectionEnd = i; break; }
                inSection = line[1..^1].Trim().Equals(section, StringComparison.OrdinalIgnoreCase);
                if (inSection) sectionEnd = lines.Count;
                continue;
            }
            if (!inSection) continue;
            var eq = line.IndexOf('=');
            if (eq > 0 && line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = key + "=" + value;
                Save();
                return;
            }
        }
        if (sectionEnd < 0) { lines.Add("[" + section + "]"); lines.Add(key + "=" + value); }
        else
        {
            var at = sectionEnd;
            while (at > 0 && lines[at - 1].Trim().Length == 0) at--;
            lines.Insert(at, key + "=" + value);
        }
        Save();

        void Save()
        {
            var text = string.Join("\r\n", lines);
            var body = encoding.GetBytes(text);
            var bom = encoding.GetPreamble();
            File.WriteAllBytes(path, [.. bom, .. body]);
        }
    }
}

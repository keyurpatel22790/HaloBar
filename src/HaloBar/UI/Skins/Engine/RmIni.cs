namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// An imported skin file read into ordered sections, with @Include files spliced in where they
/// appear (their sections merge into this one; later keys win), as classic skin does.
/// </summary>
internal sealed class RmIni
{
    public readonly List<string> Order = [];
    public readonly Dictionary<string, Dictionary<string, string>> Sections = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> Files = [];

    public Dictionary<string, string> Section(string name)
    {
        if (!Sections.TryGetValue(name, out var s))
        {
            s = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Sections[name] = s;
            Order.Add(name);
        }
        return s;
    }

    public string? Get(string section, string key) =>
        Sections.TryGetValue(section, out var s) && s.TryGetValue(key, out var v) ? v : null;

    /// <summary>Reads <paramref name="path"/>; <paramref name="expand"/> resolves #variables# in @Include paths.</summary>
    public void Read(string path, Func<string, string> expand, int depth = 0)
    {
        if (depth > 8 || !File.Exists(path) || Files.Contains(path, StringComparer.OrdinalIgnoreCase) && depth > 0) return;
        Files.Add(path);
        string text;
        try { text = RmText.ReadFile(path); }
        catch (Exception ex) { Log.Write($"Skins: couldn't read {path}: {ex.Message}"); return; }
        Parse(text, Path.GetDirectoryName(path) ?? "", expand, depth);
    }

    /// <summary>Reads skin text directly (tests); includes resolve against <paramref name="folder"/>.</summary>
    public void Parse(string text, string folder, Func<string, string> expand, int depth = 0)
    {
        string? section = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == ';') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                section = line[1..^1].Trim();
                Section(section);
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq <= 0 || section == null) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (key.StartsWith("@include", StringComparison.OrdinalIgnoreCase))
            {
                var file = expand(Unquote(value)).Trim();
                if (file.Length == 0) continue;
                if (!Path.IsPathRooted(file)) file = Path.Combine(folder, file);
                Read(Path.GetFullPath(file), expand, depth + 1);
                continue;
            }
            Section(section)[key] = value;
        }
    }

    /// <summary>A value with one pair of enclosing quotes removed (classic skin strips them).</summary>
    public static string Unquote(string value)
    {
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            // "a":"b" (a Substitute list) isn't one quoted value.
            var inner = value[1..^1];
            if (inner.IndexOf(value[0]) < 0 || inner.StartsWith(value[0]) && inner.EndsWith(value[0])) return inner;
        }
        return value;
    }
}

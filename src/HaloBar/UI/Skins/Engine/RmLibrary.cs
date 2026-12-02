using System.IO.Compression;
using System.Reflection;
using HaloBar.Services;

namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// The skin suites the engine runs, in two places:
/// <list type="bullet">
/// <item><b>HaloBar suites</b> (names "hb:Suite\Skin") in Skins\Suites: HaloBar's own format, a folder
/// with suite.ini, an Assets folder and one folder per skin. The built-in suites install from the app,
/// and a .hbskin package (a zipped suite) dropped into Skins installs here. Any suite can be shared
/// back out as a .hbskin.</item>
/// <item><b>Imported classic skin skins</b> (names "rm:Pack\Skin") in Skins\classic skin: a .rmskin the user
/// brings is unpacked here (fonts into Skins\Fonts; plugin DLLs and programs are left out).</item>
/// </list>
/// </summary>
internal static class RmLibrary
{
    public const string Suite = "hb:";
    public const string Imported = "rm:";

    public static string SuitesRoot => Path.Combine(SkinLibrary.Folder, "Suites");
    public static string Root => Path.Combine(SkinLibrary.Folder, "Imported");

    /// <summary>Imported packs used to live in a differently named folder: move them (once).</summary>
    private static void MoveOldFolder()
    {
        try
        {
            var old = Path.Combine(SkinLibrary.Folder, "Rain" + "meter");
            if (!Directory.Exists(old)) return;
            if (Directory.Exists(Root))
            {
                // Copied over before: the old folder goes once nothing holds it open.
                try { Directory.Delete(old, true); } catch { }
                return;
            }
            try { Directory.Move(old, Root); }
            catch (Exception) when (Directory.Exists(old))
            {
                // Something has a file in it open (Explorer, a loaded font): copy now, delete later.
                foreach (var file in Directory.EnumerateFiles(old, "*", SearchOption.AllDirectories))
                {
                    var dest = Path.Combine(Root, Path.GetRelativePath(old, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(file, dest, true);
                }
                try { Directory.Delete(old, true); } catch { }
            }
            var packages = Path.Combine(Root, "_packages");
            if (Directory.Exists(packages))
            {
                var done = Path.Combine(SkinLibrary.Folder, "Packages");
                Directory.CreateDirectory(done);
                foreach (var f in Directory.EnumerateFiles(packages)) File.Move(f, Path.Combine(done, Path.GetFileName(f)), true);
                Directory.Delete(packages, true);
            }
            Log.Write("Skins: moved imported packs to " + Root);
        }
        catch (Exception ex) { Log.Write($"Skins: couldn't move imported packs: {ex.Message}"); }
    }

    public static string RootOf(string prefixed) => prefixed.StartsWith(Suite, StringComparison.OrdinalIgnoreCase) ? SuitesRoot : Root;
    public static bool Handles(string name) => name.StartsWith(Suite, StringComparison.OrdinalIgnoreCase) || name.StartsWith(Imported, StringComparison.OrdinalIgnoreCase);
    private static string Prefix(string name) => name[..3].ToLowerInvariant();
    private static string Bare(string name) => Handles(name) ? name[3..] : name;

    /// <summary>Whether <paramref name="file"/> is inside one of the skin roots (where skins may write settings).</summary>
    public static bool IsInside(string file)
    {
        var full = Path.GetFullPath(file);
        return full.StartsWith(Path.GetFullPath(SuitesRoot) + "\\", StringComparison.OrdinalIgnoreCase)
               || full.StartsWith(Path.GetFullPath(Root) + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static long _importedAt = -10_000, _namesAt = -10_000;
    private static List<string> _names = [];
    private static readonly Dictionary<string, (RmSkin? Skin, DateTime Stamp, long Checked)> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Stale = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".bat", ".cmd", ".com", ".ps1", ".vbs", ".vbe", ".jse", ".wsf", ".msi", ".scr", ".hta", ".pif", ".cpl", ".lua",
    };

    // ───────────────────────────── built-in suites ─────────────────────────────

    private const string BuiltinPrefix = "HaloBar.Skins/";

    /// <summary>
    /// Installs the suites built into HaloBar into Skins\Suites: new ones are copied, and ones whose
    /// built-in Version is newer are refreshed, keeping the user's Assets\Variables.inc (their colours).
    /// </summary>
    public static void InstallBuiltins()
    {
        MoveOldFolder();
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var files = asm.GetManifestResourceNames().Where(n => n.StartsWith(BuiltinPrefix, StringComparison.Ordinal))
                .Select(n => (Resource: n, Path: n[BuiltinPrefix.Length..].Replace('/', '\\'))).ToList();
            foreach (var suite in files.GroupBy(f => f.Path.Split('\\')[0], StringComparer.OrdinalIgnoreCase))
            {
                var target = Path.Combine(SuitesRoot, suite.Key);
                var manifest = suite.FirstOrDefault(f => f.Path.Equals(suite.Key + "\\suite.ini", StringComparison.OrdinalIgnoreCase));
                var shipped = manifest.Resource == null ? 0 : VersionOf(Read(asm, manifest.Resource));
                var installedFile = Path.Combine(target, "suite.ini");
                var installed = File.Exists(installedFile) ? VersionOf(RmText.ReadFile(installedFile)) : -1;
                if (installed >= shipped) continue;
                foreach (var (resource, path) in suite)
                {
                    var dest = Path.Combine(SuitesRoot, path);
                    // A refresh keeps what the user chose (colours, fonts) in Variables.inc.
                    if (installed >= 0 && path.EndsWith("\\Assets\\Variables.inc", StringComparison.OrdinalIgnoreCase) && File.Exists(dest)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    using var stream = asm.GetManifestResourceStream(resource)!;
                    using var file = File.Create(dest);
                    stream.CopyTo(file);
                }
                Invalidate(Suite + suite.Key);
                Log.Write($"Skins: {(installed < 0 ? "installed" : "updated")} the built-in suite {suite.Key} (version {shipped})");
            }
            _namesAt = -10_000;
            // The skins guide, next to the skins, kept current.
            if (asm.GetManifestResourceNames().Contains("HaloBar.SkinsGuide.md"))
            {
                var guide = Read(asm, "HaloBar.SkinsGuide.md");
                var path = Path.Combine(SkinLibrary.Folder, "Skins guide.md");
                if (!File.Exists(path) || File.ReadAllText(path) != guide) File.WriteAllText(path, guide);
            }
        }
        catch (Exception ex) { Log.Write($"Skins: couldn't install the built-in suites: {ex.Message}"); }
    }

    private static string Read(Assembly asm, string resource)
    {
        using var stream = asm.GetManifestResourceStream(resource)!;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return RmText.Decode(memory.ToArray(), out _);
    }

    private static double VersionOf(string suiteIni)
    {
        var ini = new RmIni();
        ini.Parse(suiteIni, "", s => s);
        return RmText.ParseNumber(ini.Get("Suite", "Version"));
    }

    /// <summary>What suite.ini says about a suite (name, author, description, license).</summary>
    public static string? SuiteInfo(string suite, string key)
    {
        var file = Path.Combine(SuitesRoot, suite, "suite.ini");
        if (!File.Exists(file)) return null;
        var ini = new RmIni();
        ini.Parse(RmText.ReadFile(file), "", s => s);
        return ini.Get("Suite", key) is { } v ? RmIni.Unquote(v) : null;
    }

    // ───────────────────────────── packages ─────────────────────────────

    /// <summary>Installs any .hbskin or .rmskin waiting in the Skins folder (checked every few seconds).</summary>
    public static void ImportPending()
    {
        if (Environment.TickCount64 - _importedAt < 3000) return;
        _importedAt = Environment.TickCount64;
        try
        {
            if (!Directory.Exists(SkinLibrary.Folder)) return;
            foreach (var file in Directory.EnumerateFiles(SkinLibrary.Folder, "*.hbskin")) ImportSuite(file);
            foreach (var file in Directory.EnumerateFiles(SkinLibrary.Folder, "*.rmskin")) Import(file);
        }
        catch (Exception ex) { Log.Write($"Skins: import failed: {ex.Message}"); }
    }

    /// <summary>Installs a .hbskin: a zipped suite (suite.ini at its root, or inside one top folder).</summary>
    public static List<string> ImportSuite(string file)
    {
        var suites = new List<string>();
        var root = Path.GetFullPath(SuitesRoot) + "\\";
        try
        {
            using (var zip = OpenPackage(file))
            {
                var entries = zip.Entries.Where(e => !e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\')).ToList();
                var flat = entries.Any(e => e.FullName.Equals("suite.ini", StringComparison.OrdinalIgnoreCase));
                string? flatName = null;
                if (flat)
                {
                    using var reader = new StreamReader(entries.First(e => e.FullName.Equals("suite.ini", StringComparison.OrdinalIgnoreCase)).Open());
                    var ini = new RmIni();
                    ini.Parse(reader.ReadToEnd(), "", s => s);
                    flatName = Safe(RmIni.Unquote(ini.Get("Suite", "Name") ?? "")) is { Length: > 0 } n ? n : Safe(Path.GetFileNameWithoutExtension(file));
                }
                foreach (var entry in entries)
                {
                    var name = entry.FullName.Replace('/', '\\');
                    if (Skipped.Contains(Path.GetExtension(name))) continue;
                    var rel = flat ? flatName + "\\" + name : name;
                    var target = Path.GetFullPath(Path.Combine(root, rel));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    var suite = rel.Split('\\')[0];
                    if (!suites.Contains(suite, StringComparer.OrdinalIgnoreCase)) suites.Add(suite);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, overwrite: true);
                }
            }
            Done(file, suites.Select(s => Suite + s));
            Log.Write($"Skins: installed {Path.GetFileName(file)}: {string.Join(", ", suites)}");
        }
        catch (Exception ex) { Log.Write($"Skins: couldn't install {Path.GetFileName(file)}: {ex.Message}"); }
        return suites;
    }

    private static string Safe(string name) => string.Concat(name.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();

    /// <summary>Unpacks one .rmskin the user brought. Returns the skin suites it contained.</summary>
    public static List<string> Import(string file)
    {
        var suites = new List<string>();
        var count = 0;
        Directory.CreateDirectory(Root);
        var root = Path.GetFullPath(Root) + "\\";
        var fonts = Path.GetFullPath(SkinFonts.Folder) + "\\";
        try
        {
            using (var zip = OpenPackage(file))
            {
                foreach (var entry in zip.Entries)
                {
                    var name = entry.FullName.Replace('/', '\\');
                    if (name.EndsWith('\\') || Skipped.Contains(Path.GetExtension(name))) continue;
                    string target;
                    if (name.StartsWith("Skins\\", StringComparison.OrdinalIgnoreCase))
                    {
                        var rel = name[6..];
                        target = Path.GetFullPath(Path.Combine(root, rel));
                        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                        var suite = rel.Split('\\')[0];
                        if (!suites.Contains(suite, StringComparer.OrdinalIgnoreCase)) suites.Add(suite);
                    }
                    else if (name.StartsWith("Fonts\\", StringComparison.OrdinalIgnoreCase))
                    {
                        target = Path.GetFullPath(Path.Combine(fonts, Path.GetFileName(name)));
                        if (!target.StartsWith(fonts, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    else continue; // Plugins, Layouts, RMSKIN.ini: not used here
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, overwrite: true);
                    count++;
                }
            }
            Done(file, suites.Select(s => Imported + s));
            Log.Write($"Skins: imported {Path.GetFileName(file)}: {string.Join(", ", suites)} ({count} files)");
        }
        catch (Exception ex)
        {
            Log.Write($"Skins: couldn't import {Path.GetFileName(file)}: {ex.Message}");
        }
        return suites;
    }

    /// <summary>Moves an installed package out of the way (Skins\Packages) so it isn't installed again.</summary>
    private static void Done(string file, IEnumerable<string> configs)
    {
        var done = Path.Combine(SkinLibrary.Folder, "Packages");
        Directory.CreateDirectory(done);
        var moved = Path.Combine(done, Path.GetFileName(file));
        if (File.Exists(moved)) File.Delete(moved);
        File.Move(file, moved);
        foreach (var c in configs) Invalidate(c);
        _namesAt = -10_000;
    }

    /// <summary>A package is a zip, sometimes with a small footer after it (.rmskin); open it either way.</summary>
    private static ZipArchive OpenPackage(string file)
    {
        var bytes = File.ReadAllBytes(file);
        try { return new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read); }
        catch (InvalidDataException) when (bytes.Length > 16)
        {
            return new ZipArchive(new MemoryStream(bytes, 0, bytes.Length - 16), ZipArchiveMode.Read);
        }
    }

    /// <summary>Packs a HaloBar suite into &lt;Desktop&gt;\Suite.hbskin for sharing. Returns the file, or null.</summary>
    public static string? Export(string suite)
    {
        try
        {
            var folder = Path.Combine(SuitesRoot, suite);
            if (!Directory.Exists(folder)) return null;
            var dest = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Safe(suite) + ".hbskin");
            if (File.Exists(dest)) File.Delete(dest);
            ZipFile.CreateFromDirectory(folder, dest, CompressionLevel.Optimal, includeBaseDirectory: true);
            Log.Write($"Skins: shared {suite} as {dest}");
            return dest;
        }
        catch (Exception ex)
        {
            Log.Write($"Skins: couldn't share {suite}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Lists the skins again on the next ask (after a suite was added by hand).</summary>
    public static void Rescan() => _namesAt = -10_000;

    // ───────────────────────────── listing ─────────────────────────────

    /// <summary>Every engine skin: "hb:Suite\Skin" and "rm:Pack\Skin" ("…\Variant" when a folder has several .ini files).</summary>
    public static IReadOnlyList<string> Names()
    {
        ImportPending();
        if (Environment.TickCount64 - _namesAt < 3000) return _names;
        _namesAt = Environment.TickCount64;
        var names = new List<string>();
        foreach (var (prefix, root) in new[] { (Suite, SuitesRoot), (Imported, Root) })
        {
            try
            {
                var found = new List<string>();
                if (Directory.Exists(root)) Scan(root, root, 0, found);
                found.Sort(StringComparer.OrdinalIgnoreCase);
                names.AddRange(found.Select(n => prefix + n));
            }
            catch (Exception ex) { Log.Write($"Skins: couldn't list {root}: {ex.Message}"); }
        }
        _names = names;
        return _names;
    }

    private static void Scan(string root, string folder, int depth, List<string> names)
    {
        if (depth > 6) return;
        if (depth > 0)
            foreach (var file in Directory.EnumerateFiles(folder, "*.ini"))
                if (IsSkin(file)) names.Add(NameOf(root, file));
        foreach (var dir in Directory.EnumerateDirectories(folder))
        {
            var leaf = Path.GetFileName(dir);
            if (leaf.StartsWith('@') || leaf.StartsWith('_') || leaf.Equals("Assets", StringComparison.OrdinalIgnoreCase)) continue;
            Scan(root, dir, depth + 1, names);
        }
    }

    private static bool IsSkin(string file)
    {
        if (Path.GetFileName(file).Equals("suite.ini", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var stream = File.OpenRead(file);
            var buffer = new byte[Math.Min(65536, stream.Length)];
            var read = stream.Read(buffer, 0, buffer.Length);
            var text = RmText.Decode(buffer[..read], out _);
            return text.Contains("[" + RmSkin.Header + "]", StringComparison.OrdinalIgnoreCase) || text.Contains("[HaloBar]", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("Meter=", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string NameOf(string root, string file)
    {
        var rel = Path.GetRelativePath(root, file);
        var parts = rel[..^Path.GetExtension(rel).Length].Split('\\').ToList();
        if (parts.Count >= 2 && parts[^1].Equals(parts[^2], StringComparison.OrdinalIgnoreCase)) parts.RemoveAt(parts.Count - 1);
        return string.Join('\\', parts);
    }

    public static string? PathOf(string name)
    {
        var root = RootOf(name);
        var bare = Bare(name);
        var direct = Path.Combine(root, bare + ".ini");
        if (File.Exists(direct)) return direct;
        var leaf = bare.Split('\\')[^1];
        var nested = Path.Combine(root, bare, leaf + ".ini");
        return File.Exists(nested) ? nested : null;
    }

    /// <summary>"hb:Aurora\Clock" → "Aurora · Clock".</summary>
    public static string Label(string name) => string.Join(" · ", Bare(name).Split('\\', StringSplitOptions.RemoveEmptyEntries));

    // ───────────────────────────── loading ─────────────────────────────

    public static RmSkin? Load(string name)
    {
        var now = Environment.TickCount64;
        var stale = Stale.Remove(name);
        Cache.TryGetValue(name, out var hit);
        if (!stale && hit.Checked != 0 && now - hit.Checked < 1000) return hit.Skin;
        var path = PathOf(name);
        if (path == null) return null;
        var stamp = Stamp(hit.Skin?.Files ?? [path]);
        if (!stale && hit.Skin != null && stamp == hit.Stamp)
        {
            Cache[name] = (hit.Skin, stamp, now);
            return hit.Skin;
        }
        RmSkin? skin = null;
        try
        {
            skin = new RmSkin(name, path, RootOf(name));
            stamp = Stamp(skin.Files);
        }
        catch (Exception ex) { Log.Write($"Skins: couldn't load {name}: {ex.Message}"); }
        Cache[name] = (skin, stamp, now);
        return skin;
    }

    private static DateTime Stamp(IEnumerable<string> files)
    {
        var latest = DateTime.MinValue;
        foreach (var f in files)
            if (File.Exists(f) && File.GetLastWriteTimeUtc(f) is var t && t > latest) latest = t;
        return latest;
    }

    /// <summary>!Refresh: reload every skin of a prefixed config ("hb:Aurora"), or "*" for all.</summary>
    public static void Invalidate(string config)
    {
        foreach (var name in Cache.Keys)
            if (config == "*" || name.Equals(config, StringComparison.OrdinalIgnoreCase) || name.StartsWith(config.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                Stale.Add(name);
    }

    // ───────────────────────────── configs on the desktop ─────────────────────────────

    private static string? Resolve(string prefix, string config, string? file)
    {
        config = config.Trim().Trim('\\');
        if (config.Length == 0) return null;
        var root = RootOf(prefix);
        if (!string.IsNullOrWhiteSpace(file))
        {
            var stem = Path.GetFileNameWithoutExtension(file.Trim());
            var name = prefix + (stem.Equals(config.Split('\\')[^1], StringComparison.OrdinalIgnoreCase) ? config : config + "\\" + stem);
            return PathOf(name) != null ? name : null;
        }
        var folder = Path.Combine(root, config);
        if (!Directory.Exists(folder)) return null;
        var first = Directory.EnumerateFiles(folder, "*.ini").Where(IsSkin).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        return first == null ? null : prefix + NameOf(root, first);
    }

    public static void Activate(Hub hub, string prefix, string config, string? file)
    {
        if (Resolve(prefix, config, file) is not { } name) return;
        var id = "skin:" + name;
        if (hub.Settings.DesktopWidgets.Any(p => p.Tile.Equals(id, StringComparison.OrdinalIgnoreCase))) return;
        hub.Settings.DesktopWidgets.Add(new DesktopWidgetPlace { Tile = id });
        hub.Settings.Save();
    }

    public static void Deactivate(Hub hub, string prefix, string config)
    {
        var id = "skin:" + prefix + config.Trim().Trim('\\');
        var removed = hub.Settings.DesktopWidgets.RemoveAll(p =>
            p.Tile.Equals(id, StringComparison.OrdinalIgnoreCase) || p.Tile.StartsWith(id + "\\", StringComparison.OrdinalIgnoreCase));
        if (removed > 0) hub.Settings.Save();
    }

    public static void Toggle(Hub hub, string prefix, string config, string? file)
    {
        if (Resolve(prefix, config, file) is not { } name) return;
        var id = "skin:" + name;
        if (hub.Settings.DesktopWidgets.Any(p => p.Tile.Equals(id, StringComparison.OrdinalIgnoreCase))) Deactivate(hub, prefix, name[3..]);
        else Activate(hub, prefix, config, file);
    }
}

using HaloBar.UI;
using HaloBar.UI.Skins.Engine;
using SkiaSharp;

namespace HaloBar.Tests;

/// <summary>
/// Every built-in suite (src/HaloBar/Skins) loads, sizes itself and draws something, with the sample
/// data skins get when HaloBar isn't running. Set HALOBAR_SKIN_RENDER to a folder to save the pictures.
/// </summary>
[Collection("Skin audio")]
public class BuiltinSkinTests
{
    private static string SkinsFolder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "HaloBar", "Skins"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "src", "HaloBar", "Skins");
    }

    public static IEnumerable<object[]> Skins()
    {
        var root = SkinsFolder();
        foreach (var file in Directory.EnumerateFiles(root, "*.ini", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file);
            if (rel.Contains("Assets") || Path.GetFileName(file).Equals("suite.ini", StringComparison.OrdinalIgnoreCase)) continue;
            yield return [rel];
        }
    }

    [Fact]
    public void SkinSurvivesTwoThreadsAtOnce()
    {
        // A fast skin steps on its own thread while the window lays it out and reads its options.
        var root = SkinsFolder();
        var skin = new RmSkin("hb:Aurora\\System", Path.Combine(root, "Aurora", "System", "System.ini"), root);
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var until = DateTime.Now.AddSeconds(1.5);
        var stepper = new Thread(() =>
        {
            try
            {
                while (DateTime.Now < until)
                    foreach (var m in skin.Measures) { m.Update(null!, force: true); skin.Opt(m.Name, "Drive"); }
            }
            catch (Exception ex) { errors.Add(ex); }
        });
        stepper.Start();
        try
        {
            while (DateTime.Now < until) { skin.Layout(); skin.Opt("MeterCPU", "Shape2"); }
        }
        catch (Exception ex) { errors.Add(ex); }
        stepper.Join();
        Assert.Empty(errors);
    }

    [Fact]
    public void SpectrumSpreadsAcrossAnyWidth()
    {
        var root = SkinsFolder();
        var skin = new RmSkin("hb:Studio\\Spectrum", Path.Combine(root, "Studio", "Spectrum", "Spectrum.ini"), root);
        Assert.True(skin.Stretchy);
        skin.Update(null!);
        skin.Layout();
        Assert.InRange(skin.Width, 470, 500);
        skin.SetWidth(1500);
        skin.Layout();
        Assert.InRange(skin.Width, 1480, 1520);
        // Bars keep their height: wider, not stretched.
        Assert.InRange(skin.Height, 150, 200);
        skin.SetWidth(null);
        skin.Layout();
        Assert.InRange(skin.Width, 470, 500);
    }

    [Fact]
    public void EverySuiteHasAManifestAndAssets()
    {
        foreach (var suite in Directory.EnumerateDirectories(SkinsFolder()))
        {
            Assert.True(File.Exists(Path.Combine(suite, "suite.ini")), $"{suite} has no suite.ini");
            Assert.True(File.Exists(Path.Combine(suite, "Assets", "Variables.inc")), $"{suite} has no Assets\\Variables.inc");
        }
    }

    [Theory]
    [MemberData(nameof(Skins))]
    public void Draws(string relative)
    {
        var root = SkinsFolder();
        var file = Path.Combine(root, relative);
        var parts = relative[..^4].Split('\\').ToList();
        if (parts.Count >= 2 && parts[^1] == parts[^2]) parts.RemoveAt(parts.Count - 1);
        var skin = new RmSkin("hb:" + string.Join('\\', parts), file, root);
        Assert.NotEmpty(skin.Meters);
        skin.Update(null!);
        skin.Layout();
        Assert.InRange(skin.Width, 20, 1400);
        Assert.InRange(skin.Height, 20, 1000);

        using var theme = new Theme("black", "auto", false);
        var ui = new Ui(theme, _ => { }, () => null);
        var w = (int)Math.Ceiling(skin.Width);
        var h = (int)Math.Ceiling(skin.Height);
        using var bmp = new SKBitmap(w, h);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);
        ui.Begin(canvas, null);
        skin.Draw(ui, new SKRect(0, 0, w, h));
        canvas.Flush();
        var drawn = 0;
        for (var y = 0; y < h; y += 2)
            for (var x = 0; x < w; x += 2)
                if (bmp.GetPixel(x, y).Alpha > 40) drawn++;
        Assert.True(drawn > 30, $"{relative} drew almost nothing");

        var output = Environment.GetEnvironmentVariable("HALOBAR_SKIN_RENDER");
        if (string.IsNullOrEmpty(output)) return;
        Directory.CreateDirectory(output);
        using var shown = new SKBitmap(w + 40, h + 40);
        using var c2 = new SKCanvas(shown);
        using var bg = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(w + 40, h + 40),
            [new SKColor(38, 52, 92), new SKColor(84, 52, 96)], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = bg };
        c2.DrawRect(0, 0, w + 40, h + 40, paint);
        c2.DrawBitmap(bmp, 20, 20);
        using var data = shown.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(Path.Combine(output, string.Join('_', parts) + ".png"), data.ToArray());
    }
}

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using HaloBar.Services;
using HaloBar.UI.Skins.Engine;

namespace HaloBar.Tests;

public class SkinEngineFormulaTests
{
    [Theory]
    [InlineData("(340*1.06)", 360.4)]
    [InlineData("1 < 2 ? 5 : 6", 5)]
    [InlineData("(3 = 3) && (2 <> 2) ? 1 : 0", 0)]
    [InlineData("Trunc((200 - 75)/60)", 2)]
    [InlineData("Round(2.567, 1)", 2.6)]
    [InlineData("10 % 3", 1)]
    [InlineData("2 ** 3 + 1", 9)]
    [InlineData("-(4) + Clamp(15, 0, 10)", 6)]
    [InlineData("(1.06-0.1 < 0.5 ? 0.5 : 1.06-0.1)", 0.96)]
    [InlineData("Min(3, 1, 2) + Max(4, 9) + PI*0", 10)]
    public void Evaluates(string formula, double expected) =>
        Assert.Equal(expected, RmExpr.Eval(formula), 6);

    [Fact]
    public void LooksUpNames() =>
        Assert.Equal(100, RmExpr.Eval("MeasureHours*60 + Counter", n => n == "MeasureHours" ? 1.5 : n == "Counter" ? 10 : null), 6);

    [Fact]
    public void RejectsGarbage() => Assert.False(RmExpr.TryEval("(1 +", out _));
}

public class SkinEngineTextTests
{
    private static readonly DateTime When = new(2026, 11, 30, 21, 5, 7);

    [Theory]
    [InlineData("%A, %d.", "Monday, 30.")]
    [InlineData("%d  %B,  %Y.", "30  November,  2026.")]
    [InlineData("%#H:%M", "21:05")]
    [InlineData("%I:%M %p", "09:05 PM")]
    [InlineData("%#d/%#m/%y", "30/11/26")]
    [InlineData("%j %%", "334 %")]
    public void Strftime(string format, string expected)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("en-US");
        try { Assert.Equal(expected, RmText.Strftime(When, format)); }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Uptime() =>
        Assert.Equal("2d 3:04", RmText.Uptime(new TimeSpan(2, 3, 4, 5), "%4!i!d %3!i!:%2!02i!", false));

    [Theory]
    [InlineData(1536, -1, "1", "1.5 k")]
    [InlineData(512, 0, "1", "512 ")]
    [InlineData(2_500_000, 1, "2", "2.5 M")]
    [InlineData(23.6, -1, "0", "24")]
    public void Numbers(double value, int decimals, string auto, string expected) =>
        Assert.Equal(expected, RmText.Number(value, decimals, auto));

    [Fact]
    public void SubstitutePairs()
    {
        var pairs = RmText.ParseSubstitute("\"0\":\"C:\\a\\Play.png\",\"1\":\"Pause\"");
        Assert.Equal(2, pairs.Count);
        Assert.Equal(("1", "Pause"), pairs[1]);
        Assert.Equal("Pause", RmText.Substitute("1", pairs, false));
        Assert.Equal("05", RmText.Substitute("5", RmText.ParseSubstitute("\"^(.)$\":\"0\\1\""), true));
        Assert.Equal("N/A", RmText.Substitute("", RmText.ParseSubstitute("\"\":\"N/A\""), false));
    }

    [Fact]
    public void UngreedyRegex()
    {
        var pattern = RmText.Pcre("(?siU)<t>(.*)</t>.*<icon>(.*)</icon>");
        var m = Regex.Match("<T>Sunny</T><x/><t>Late</t><icon>32</icon><icon>9</icon>", pattern);
        Assert.True(m.Success);
        Assert.Equal("Sunny", m.Groups[1].Value);
        Assert.Equal("32", m.Groups[2].Value);
        Assert.Equal(@"a.*b[*]c\*", RmText.Pcre("(?U)a.*?b[*]c\\*").Replace("(?)", ""));
    }

    [Fact]
    public void WritesKeysKeepingUtf16()
    {
        var file = Path.Combine(Path.GetTempPath(), $"rm-{Guid.NewGuid():N}.inc");
        try
        {
            File.WriteAllText(file, "[Variables]\r\nScale=1\r\nColor=255,255,255\r\n", Encoding.Unicode);
            RmText.WriteKey(file, "Variables", "Scale", "1.5");
            RmText.WriteKey(file, "Variables", "Player", "Spotify");
            var bytes = File.ReadAllBytes(file);
            Assert.Equal(0xFF, bytes[0]);
            Assert.Equal(0xFE, bytes[1]);
            var text = RmText.ReadFile(file);
            Assert.Contains("Scale=1.5", text);
            Assert.Contains("Player=Spotify", text);
            Assert.Contains("Color=255,255,255", text);
        }
        finally { File.Delete(file); }
    }
}

public class SkinEngineSkinTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"rm-skins-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* temp */ }
    }

    private RmSkin Make(string config, string text, string? variables = null)
    {
        var folder = Path.Combine(_root, config);
        Directory.CreateDirectory(folder);
        var suite = Path.Combine(_root, config.Split('\\')[0], "@Resources");
        Directory.CreateDirectory(suite);
        if (variables != null) File.WriteAllText(Path.Combine(suite, "Variables.inc"), variables, Encoding.Unicode);
        var file = Path.Combine(folder, config.Split('\\')[^1] + ".ini");
        File.WriteAllText(file, text);
        return new RmSkin(config, file, _root);
    }

    private const string Clock = """
        [HaloBar]
        Update=1000
        BackgroundMode=2
        SolidColor=0,0,0,1
        DynamicWindowSize=1

        [Variables]
        @include=#@#Variables.inc
        Scale=1.06

        [MeasureTime]
        Measure=Time
        Format="%#Format#:%M"

        [MeasureDay]
        Measure=Time
        Format=%A

        [Meter24hClock]
        Meter=String
        MeasureName=MeasureTime
        StringAlign=Center
        FontFace=Quicksand
        FontColor=#TextColor#
        FontSize=(14*#Scale#)
        X=(340*#Scale#)
        Y=(120*#Scale#)
        Text="- %1 -"
        Hidden=#Hidden#

        [Meter12hClock]
        Meter=String
        MeasureName=MeasureTime
        StringAlign=Center
        FontSize=(14*#Scale#)
        X=(340*#Scale#)
        Y=(120*#Scale#)
        Hidden=#Hidden2#

        [MeterDay]
        Meter=String
        MeasureName=MeasureDay
        StringAlign=Center
        StringCase=Upper
        FontFace=Anurati
        FontColor=#TextColor#
        FontSize=(40*#Scale#)
        X=(340*#Scale#)
        Y=(0*#Scale#)
        Text="%1"
        InlineSetting=CharacterSpacing | 10 | 10
        """;

    [Fact]
    public void ReadsIncludesVariablesAndFormulas()
    {
        var skin = Make("Mond\\Clock", Clock, "[Variables]\r\nFormat=H\r\nHidden=0\r\nHidden2=1\r\nTextColor=255,255,255\r\n");
        Assert.Equal(2, skin.Measures.Count);
        Assert.Equal(3, skin.Meters.Count);
        skin.Update(null!);
        skin.Layout();
        Assert.Equal(DateTime.Now.ToString("HH"), skin.Measure("MeasureTime")!.Str![..2]);
        var day = skin.Meter("MeterDay")!;
        var clock = skin.Meter("Meter24hClock")!;
        Assert.False(clock.Hidden);
        Assert.True(skin.Meter("Meter12hClock")!.Hidden);
        Assert.Equal(360.4f, day.AX, 3);
        Assert.Equal(127.2f, clock.AY, 3);
        // Centred: the box straddles X.
        Assert.Equal(day.AX - day.W / 2, day.X, 3);
        Assert.True(day.W > 100);
        Assert.True(skin.Width >= day.X + day.W - 1);
        Assert.True(skin.Height >= clock.Y + clock.H - 1);
        Assert.Equal("Mond · Clock", skin.Name);
    }

    [Fact]
    public void RelativePositionsAndActions()
    {
        var skin = Make("Test\\Rel", """
            [HaloBar]
            Update=1000
            [MeasureOne]
            Measure=Calc
            Formula=1
            IfCondition=MeasureOne = 1
            IfTrueAction=[!HideMeter MeterHide][!SetOption MeterB Text "changed"][!SetVariable Gap "7"]
            [MeterA]
            Meter=String
            Text=Hello
            FontSize=10
            X=10
            Y=5
            [MeterB]
            Meter=String
            Text=World
            FontSize=10
            X=#Gap#R
            Y=0r
            [MeterHide]
            Meter=Image
            W=20
            H=20
            X=0
            Y=0R
            [MeterShape]
            Meter=Shape
            X=0
            Y=50
            Shape=Rectangle 0,0,(30*2),10,2 | Fill Color 255,0,0 | StrokeWidth 0
            """);
        skin.Update(null!);
        skin.Layout();
        var a = skin.Meter("MeterA")!;
        var b = skin.Meter("MeterB")!;
        Assert.Equal(a.AX + a.W + 7, b.AX, 3);
        Assert.Equal(a.AY, b.AY, 3);
        Assert.True(skin.Meter("MeterHide")!.Hidden);
        Assert.Equal(60, skin.Meter("MeterShape")!.W, 1);
        Assert.Equal("changed", skin.Opt("MeterB", "Text"));
    }

    [Fact]
    public void SectionVariablesAndCalc()
    {
        var skin = Make("Test\\Calc", """
            [HaloBar]
            [MeasureHours]
            Measure=Time
            Format=%H
            [MeasureTotal]
            Measure=Calc
            Formula=MeasureHours*3600
            [MeasureLabel]
            Measure=String
            String=[MeasureTotal:0]s
            [MeterText]
            Meter=String
            MeasureName=MeasureTotal
            Text=%1 / [MeasureHours]
            """);
        skin.Update(null!);
        skin.Update(null!);
        var hours = DateTime.Now.Hour;
        Assert.Equal(hours * 3600, skin.Measure("MeasureTotal")!.Value);
        Assert.Equal(hours.ToString("00"), skin.SectionVars("[MeasureHours]"));
        Assert.Equal($"{hours * 3600}", skin.Measure("MeasureTotal")!.Text(0));
    }

    [Fact]
    public void LuaScriptsRunSandboxed()
    {
        var skin = Make("Test\\Lua", """
            [HaloBar]
            [Variables]
            Start=5
            [MeasureLua]
            Measure=Script
            ScriptFile=#@#s.lua
            [MeasureSandbox]
            Measure=Script
            ScriptFile=#@#box.lua
            [MeterText]
            Meter=String
            MeasureName=MeasureLua
            Text=start
            """);
        var resources = Path.Combine(_root, "Test", "@Resources");
        File.WriteAllText(Path.Combine(resources, "s.lua"), """
            function Initialize() n = math.floor(SKIN:GetVariable("Start", 1)) end
            function Update()
              n = n + 1
              SKIN:Bang("!SetOption", "MeterText", "Text", "n=" .. n .. " " .. SKIN:GetMeasure("MeasureLua"):GetName())
              return n
            end
            """);
        File.WriteAllText(Path.Combine(resources, "box.lua"), """
            function Update() return (io == nil and (os == nil or (os.execute == nil and os.remove == nil and os.exit == nil)) and dofile == nil and require == nil) and "sandboxed" or "open" end
            """);
        skin.Update(null!);
        Assert.Equal(6, skin.Measure("MeasureLua")!.Value);
        Assert.Equal("n=6 MeasureLua", skin.Opt("MeterText", "Text"));
        Assert.Equal("sandboxed", skin.Measure("MeasureSandbox")!.Str);
    }

    [Theory]
    [InlineData("return ('%d,%d'):format(3.7, -2)", "3,-2")]
    [InlineData("return ('%05.1f|%-4s|%x|%3d|%%'):format(3.14159, 'ab', 255, 7)", "003.1|ab  |ff|  7|%")]
    [InlineData("return string.format('%s %s %s', 1.5, 2, true)", "1.5 2 true")]
    [InlineData("return ('%e'):format(1500)", "1.500000e+03")]
    [InlineData("return ('CurveTo %d,%d,%d,%d'):format(12, 250.6, 9, -3.2)", "CurveTo 12,250,9,-3")]
    [InlineData("return ('%+.2f %X %o'):format(2, 255, 8)", "+2.00 FF 10")]
    public void LuaStringFormat(string code, string expected)
    {
        var script = new MoonSharp.Interpreter.Script(MoonSharp.Interpreter.CoreModules.Preset_SoftSandbox);
        RmLuaFormat.Install(script);
        Assert.Equal(expected, script.DoString(code).CastToString());
    }

    [Fact]
    public void AudioBandsHearBassAndTreble()
    {
        RmAudio.Testing = true;
        try
        {
            const int rate = 48000;
            var mono = new float[8192];
            for (var i = 0; i < mono.Length; i++)
            {
                var t = i / (double)rate;
                mono[i] = (float)(0.8 * Math.Sin(2 * Math.PI * 55 * t) + 0.05 * Math.Sin(2 * Math.PI * 3000 * t));
            }
            RmAudio.Feed(mono, rate);
            // 257 log bands up to 10 kHz, as a common visualizer asks.
            // (A skin asking for 10 Hz gets bands from 30 Hz: music has nothing lower.)
            int BandOf(double hz) => (int)(257 * Math.Log(hz / 30) / Math.Log(10000 / 30.0));
            double B(int i) => RmAudio.Band(i, 257, 10, 10000, 25, 8192);
            Assert.True(B(BandOf(55)) > 0.9, $"bass {B(BandOf(55))}");
            Assert.True(B(BandOf(3000)) > 0.25, $"treble {B(BandOf(3000))}");
            Assert.True(B(BandOf(800)) < 0.15, $"silence between them {B(BandOf(800))}");
            // The narrow bass bands around the note all read it (none fall flat).
            for (var i = BandOf(50); i <= BandOf(60); i++) Assert.True(B(i) > 0.6, $"bass band {i}: {B(i)}");
        }
        finally { RmAudio.Testing = false; }
    }

    [Fact]
    public void WeatherBridgeFeedsOldWeatherComSkins()
    {
        var w = new WeatherSnapshot("Ahmedabad", 25.4, 2, true, 30, 18, false, DateTime.Now);
        var xml = RmWeb.WeatherXml(w);
        var m = Regex.Match(xml, RmText.Pcre("(?siU)<head>.*<ut>(.*)</ut>.*<dnam>(.*),.*</dnam>.*<tmp>(.*)</tmp>.*<t>(.*)</t>.*<icon>(.*)</icon>"));
        Assert.True(m.Success);
        Assert.Equal("C", m.Groups[1].Value);
        Assert.Equal("Ahmedabad", m.Groups[2].Value);
        Assert.Equal("25", m.Groups[3].Value);
        Assert.Equal("Partly Cloudy", m.Groups[4].Value);
        Assert.Equal("30", m.Groups[5].Value);
    }

    [Fact]
    public void SplitsActions()
    {
        var parts = RmSkin.SplitActions("[!SetOption M Text \"[a]\"][\"https://x.y/?a=[b]\"] ").ToList();
        Assert.Equal(["!SetOption M Text \"[a]\"", "\"https://x.y/?a=[b]\""], parts);
        Assert.Equal(["!CommandMeasure", "MeasurePlayer", "Set Position"], RmSkin.Tokenize("!CommandMeasure MeasurePlayer \"Set Position\""));
    }
}

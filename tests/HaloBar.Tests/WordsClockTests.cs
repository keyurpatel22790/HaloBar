using System.Text.RegularExpressions;
using HaloBar.UI.Skins.Engine;

namespace HaloBar.Tests;

/// <summary>The Studio · Words clock's own formulas, worked out for every minute of an hour.</summary>
public class WordsClockTests
{
    private static string Formula(string ini, string section) =>
        Regex.Match(ini, $@"\[{section}\][^\[]*?Formula=([^\r\n]+)").Groups[1].Value;

    private static string Ini()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "src", "HaloBar", "Skins", "Studio", "Words", "Words.ini"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir.FullName, "src", "HaloBar", "Skins", "Studio", "Words", "Words.ini"));
    }

    [Theory]
    [InlineData(8, 10, "", 10, 8)]
    [InlineData(8, 12, "just after ", 10, 8)]
    [InlineData(8, 13, "nearly ", 15, 8)]
    [InlineData(8, 2, "just after ", 0, 8)]
    [InlineData(8, 58, "nearly ", 0, 9)]
    [InlineData(8, 33, "nearly ", 35, 9)]
    [InlineData(23, 59, "nearly ", 0, 12)]
    public void SaysHowCloseItIs(int hour, int minute, string near, int five, int hourWord)
    {
        var ini = Ini();
        double? Ident(string n) => n switch { "MeasureMinute" => minute, "MeasureHour" => hour, _ => null };
        var nearValue = RmExpr.Eval(Formula(ini, "MeasureNear"), Ident);
        Assert.Equal(near, nearValue switch { 1 => "nearly ", 2 => "just after ", _ => "" });
        Assert.Equal(five, RmExpr.Eval(Formula(ini, "MeasureFive"), Ident));
        Assert.Equal(hourWord, RmExpr.Eval(Formula(ini, "MeasureHourWord"), Ident));
    }

    [Fact]
    public void NeverMoreThanTwoMinutesOff()
    {
        var ini = Ini();
        for (var minute = 0; minute < 60; minute++)
        {
            var m = minute;
            double? Ident(string n) => n == "MeasureMinute" ? m : n == "MeasureHour" ? 8 : null;
            var five = RmExpr.Eval(Formula(ini, "MeasureFive"), Ident);
            var gap = (minute - five + 60) % 60;
            if (gap > 30) gap -= 60;
            Assert.InRange(gap, -2, 2);
            var near = RmExpr.Eval(Formula(ini, "MeasureNear"), Ident);
            Assert.Equal(gap < 0 ? 1 : gap > 0 ? 2 : 0, near);
        }
    }
}

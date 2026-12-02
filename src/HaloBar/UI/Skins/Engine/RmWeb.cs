using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HaloBar.Services;

namespace HaloBar.UI.Skins.Engine;

/// <summary>A WebParser parent's state: the last fetch's captures, and when to fetch again.</summary>
internal sealed class RmWebState
{
    public volatile string[]? Captures;
    public volatile bool Busy, Done, Failed;
    /// <summary>When to fetch again: UpdateRate × the skin's Update, in real time (a covered widget doesn't update).</summary>
    public DateTime NextAt = DateTime.MinValue;
    public volatile string? Downloaded;
    public string? DownloadSource;
}

/// <summary>
/// the classic format's WebParser plugin: fetch a URL every UpdateRate updates, match RegExp (PCRE, with the
/// usual (?siU) flags), and hand capture N to child measures (Url=[Parent], StringIndex=N), with
/// Download=1 saving images locally. The retired weather.com XML feed many old weather skins use is
/// answered from HaloBar's own weather instead, so those skins still show the local forecast.
/// </summary>
internal static class RmWeb
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) HaloBar-Skins/1.0");
        return client;
    }

    public static string CacheFolder => Path.Combine(RmLibrary.Root, "_cache");

    public static void Update(RmMeasure m, RmSkin s, Hub hub)
    {
        var raw = RmIni.Unquote(s.Raw(m.Name, "Url") ?? "").Trim();
        var expanded = s.ExpandVars(raw).Trim();
        var decode = s.Num(m.Name, "DecodeCharacterReference", 0) != 0;

        // A child: Url=[ParentMeasure] reads the parent's captures.
        if (expanded.Length > 2 && expanded[0] == '[' && expanded[^1] == ']'
            && s.Measure(expanded[1..^1]) is { Plugin: "webparser" } parent && parent != m)
        {
            var caps = parent.Web?.Captures;
            var index = (int)s.Num(m.Name, "StringIndex", 1);
            var text = caps != null && index >= 1 && index <= caps.Length ? caps[index - 1] : "";
            var rx = s.Opt(m.Name, "RegExp");
            if (rx.Length > 0 && text.Length > 0)
            {
                try
                {
                    var match = Regex.Match(text, RmText.Pcre(rx), RegexOptions.None, TimeSpan.FromSeconds(2));
                    var index2 = (int)s.Num(m.Name, "StringIndex2", 1);
                    text = match.Success && index2 < match.Groups.Count ? match.Groups[index2].Value : "";
                }
                catch { text = ""; }
            }
            if (decode || s.Num(parent.Name, "DecodeCharacterReference", 0) != 0) text = WebUtility.HtmlDecode(text);
            if (s.Num(m.Name, "Download", 0) != 0) text = Download(m, text);
            m.Str = text;
            m.Value = RmText.ParseNumber(text);
            return;
        }

        var st = m.Web ??= new RmWebState();
        if (st.Done)
        {
            st.Done = false;
            s.Bang(s.Opt(m.Name, st.Failed ? "OnConnectErrorAction" : "FinishAction"), null);
        }
        if (!st.Busy && DateTime.Now >= st.NextAt)
        {
            st.NextAt = DateTime.Now.AddMilliseconds(Math.Max(1, s.Num(m.Name, "UpdateRate", 600)) * s.UpdateMs);
            var url = s.Resolve(raw).Trim();
            if (url.Length > 0)
                Fetch(st, url, s.Opt(m.Name, "RegExp"), decode, SkinPreview.Weather(hub), s.Opt(m.Name, "Header"));
        }
        var own = (int)s.Num(m.Name, "StringIndex", 0);
        var captures = st.Captures;
        var value = own >= 1 && captures != null && own <= captures.Length ? captures[own - 1] : "";
        if (s.Num(m.Name, "Download", 0) != 0) value = Download(m, own > 0 ? value : s.Resolve(raw).Trim());
        m.Str = value;
        m.Value = RmText.ParseNumber(value);
    }

    private static void Fetch(RmWebState st, string url, string regex, bool decode, WeatherSnapshot? weather, string header)
    {
        st.Busy = true;
        Task.Run(async () =>
        {
            try
            {
                string text;
                if (IsWeatherFeed(url))
                {
                    if (weather == null) throw new InvalidOperationException("weather not ready yet");
                    text = WeatherXml(weather);
                }
                else if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(url))
                    text = RmText.ReadFile(url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? new Uri(url).LocalPath : url);
                else
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    if (header.Length > 0 && header.IndexOf(':') is var colon && colon > 0)
                        request.Headers.TryAddWithoutValidation(header[..colon].Trim(), header[(colon + 1)..].Trim());
                    using var response = await Http.SendAsync(request).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
                string[] captures;
                if (regex.Length == 0) captures = [text];
                else
                {
                    var match = Regex.Match(text, RmText.Pcre(regex), RegexOptions.None, TimeSpan.FromSeconds(3));
                    captures = match.Success ? match.Groups.Cast<Group>().Skip(1).Select(g => g.Value).ToArray() : [];
                }
                if (decode) captures = captures.Select(WebUtility.HtmlDecode).ToArray()!;
                if (st.Captures == null || st.Failed)
                    Log.Write($"Skins web: {Shorten(url)}: {(captures.Length == 0 ? "RegExp found nothing" : $"{captures.Length} values")}");
                st.Captures = captures;
                st.Failed = false;
            }
            catch (Exception ex)
            {
                st.Failed = true;
                var soon = DateTime.Now.AddSeconds(30);                  // try again soon
                if (st.NextAt > soon) st.NextAt = soon;
                Log.Write($"Skins web: {Shorten(url)}: {ex.Message}");
            }
            finally
            {
                st.Busy = false;
                st.Done = true;
            }
        });
    }

    private static string Shorten(string url) => url.Length > 80 ? url[..80] + "…" : url;

    /// <summary>Download=1: the text is a URL; save it once and give the local file's path.</summary>
    private static string Download(RmMeasure m, string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return "";
        var st = m.Web ??= new RmWebState();
        var ext = Path.GetExtension(uri.AbsolutePath);
        if (ext.Length is 0 or > 5) ext = ".png";
        var file = Path.Combine(CacheFolder, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url)))[..16] + ext);
        if (File.Exists(file)) return file;
        if (st.DownloadSource != url)
        {
            st.DownloadSource = url;
            Task.Run(async () =>
            {
                try
                {
                    Directory.CreateDirectory(CacheFolder);
                    var bytes = await Http.GetByteArrayAsync(uri).ConfigureAwait(false);
                    await File.WriteAllBytesAsync(file, bytes).ConfigureAwait(false);
                }
                catch (Exception ex) { Log.Write($"Skins web: download {Shorten(url)}: {ex.Message}"); }
            });
        }
        return "";
    }

    // ───────────────────────────── weather.com bridge ─────────────────────────────

    private static bool IsWeatherFeed(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Host.Contains("wxdata.weather.com", StringComparison.OrdinalIgnoreCase)
                                                           || u.Host.Contains("xoap.weather.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>weather.com's 0–47 icon codes for an Open-Meteo (WMO) weather code.</summary>
    internal static int IconCode(int wmo, bool day) => wmo switch
    {
        0 => day ? 32 : 31,
        1 => day ? 34 : 33,
        2 => day ? 30 : 29,
        3 => 26,
        45 or 48 => 20,
        51 or 53 or 55 => 9,
        56 or 57 => 8,
        61 => 11,
        63 => 12,
        65 => 40,
        66 or 67 => 10,
        71 => 14,
        73 => 16,
        75 => 42,
        77 => 13,
        80 or 81 => day ? 39 : 45,
        82 => 40,
        85 or 86 => day ? 41 : 46,
        95 => 4,
        96 or 99 => 3,
        _ => day ? 30 : 29,
    };

    internal static string ConditionText(int wmo, bool day) => wmo switch
    {
        0 => day ? "Sunny" : "Clear",
        1 => day ? "Mostly Sunny" : "Mostly Clear",
        2 => "Partly Cloudy",
        3 => "Cloudy",
        45 or 48 => "Fog",
        51 or 53 or 55 => "Drizzle",
        56 or 57 => "Freezing Drizzle",
        61 => "Light Rain",
        63 => "Rain",
        65 => "Heavy Rain",
        66 or 67 => "Freezing Rain",
        71 => "Light Snow",
        73 => "Snow",
        75 => "Heavy Snow",
        77 => "Snow Flurries",
        80 or 81 => "Showers",
        82 => "Heavy Rain",
        85 or 86 => "Snow Showers",
        95 => "Thunderstorms",
        96 or 99 => "T-Storms",
        _ => "Partly Cloudy",
    };

    /// <summary>The current conditions in the retired weather.com XML layout (today only: HaloBar has no multi-day forecast).</summary>
    internal static string WeatherXml(WeatherSnapshot w)
    {
        var inv = CultureInfo.InvariantCulture;
        var now = DateTime.Now;
        string T(double v) => Math.Round(v).ToString(inv);
        string Clock(DateTime? t) => t?.ToString("h:mm tt", inv) ?? "N/A";
        var icon = IconCode(w.Code, w.IsDay).ToString(inv);
        var text = WebUtility.HtmlEncode(ConditionText(w.Code, w.IsDay));
        var place = WebUtility.HtmlEncode(w.Place.Contains(',') ? w.Place : w.Place + ", ");
        var unit = w.Fahrenheit ? "F" : "C";
        var uv = Math.Round(w.Uv).ToString(inv);
        var day = now.ToString("dddd", inv);
        var date = now.ToString("MMM d", inv);
        var part = $"<icon>{icon}</icon><t>{text}</t><wind><s>N/A</s><gust>N/A</gust><d>N/A</d><t>N/A</t></wind><bt>{text}</bt><ppcp>0</ppcp><hmid>N/A</hmid>";
        return $"""
            <?xml version="1.0" encoding="ISO-8859-1"?>
            <weather ver="2.0">
            <head><locale>en_US</locale><form>MEDIUM</form><ut>{unit}</ut><ud>{(w.Fahrenheit ? "mi" : "km")}</ud><us>{(w.Fahrenheit ? "mph" : "km/h")}</us><up>{(w.Fahrenheit ? "in" : "mb")}</up><ur>{(w.Fahrenheit ? "in" : "mm")}</ur></head>
            <loc id="HALOBAR"><dnam>{place}</dnam><tm>{now.ToString("h:mm tt", inv)}</tm><lat>0</lat><lon>0</lon><sunr>{Clock(w.Sunrise)}</sunr><suns>{Clock(w.Sunset)}</suns><zone>0</zone></loc>
            <cc><lsup>{w.Updated.ToString("M/d/yy h:mm tt", inv)} Local Time</lsup><obst>{WebUtility.HtmlEncode(w.Place)}</obst><tmp>{T(w.Temperature)}</tmp><flik>{T(w.Temperature)}</flik><t>{text}</t><icon>{icon}</icon><bar><r>N/A</r><d>N/A</d></bar><wind><s>N/A</s><gust>N/A</gust><d>N/A</d><t>N/A</t></wind><hmid>N/A</hmid><vis>N/A</vis><uv><i>{uv}</i><t>{(w.Uv < 3 ? "Low" : w.Uv < 6 ? "Moderate" : w.Uv < 8 ? "High" : "Very High")}</t></uv><dewp>N/A</dewp><moon><icon>0</icon><t>N/A</t></moon></cc>
            <dayf><lsup>{w.Updated.ToString("M/d/yy h:mm tt", inv)} Local Time</lsup><day d="0" t="{day}" dt="{date}"><hi>{T(w.High)}</hi><low>{T(w.Low)}</low><sunr>{Clock(w.Sunrise)}</sunr><suns>{Clock(w.Sunset)}</suns><part p="d">{part}</part><part p="n">{part}</part></day></dayf>
            </weather>
            """;
    }
}

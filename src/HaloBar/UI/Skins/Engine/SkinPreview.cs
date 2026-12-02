using HaloBar.Services;

namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// Where measures get live data: HaloBar's services when a hub is there, and believable sample data
/// when it isn't (tests and skin previews), so every skin can be drawn and checked without the app.
/// </summary>
internal static class SkinPreview
{
    public readonly record struct PowerFacts(bool HasBattery, int Percent, bool Charging, bool PluggedIn, TimeSpan? TimeLeft);

    private static double Wave(double period, double phase = 0) => 0.5 + 0.5 * Math.Sin(Environment.TickCount64 / 1000.0 * 2 * Math.PI / period + phase);

    public static StatsSnapshot Stats(Hub? hub)
    {
        if (hub == null) return SampleStats();
        // CPU, GPU and network are only sampled while something asks for them: a skin showing them counts.
        hub.Stats.Touch();
        return hub.Stats.Snapshot;
    }

    private static StatsSnapshot SampleStats() => new StatsSnapshot(
        (float)(0.28 + 0.18 * Wave(9)), (float)(0.18 + 0.12 * Wave(13, 1)), 0.58f, 9.3, 16,
        900_000 + 600_000 * Wave(7, 2), 120_000 + 80_000 * Wave(5, 3)) { CpuTemp = 54, GpuTemp = 47 };

    public static MediaSnapshot? Media(Hub? hub) => hub != null ? hub.Media.Snapshot : new MediaSnapshot(
        "Midnight Drive", "Neon Coast", "Spotify", true, TimeSpan.FromSeconds(84), TimeSpan.FromSeconds(220),
        DateTimeOffset.Now, null, null, true, true, true);

    public static WeatherSnapshot? Weather(Hub? hub) => hub != null ? hub.Weather.Snapshot :
        new WeatherSnapshot("Lisbon", 24, 2, true, 27, 17, false, DateTime.Now)
        {
            Sunrise = DateTime.Today.AddHours(7).AddMinutes(12),
            Sunset = DateTime.Today.AddHours(18).AddMinutes(41),
            Uv = 5,
        };

    public static PowerFacts Power(Hub? hub) => hub == null
        ? new PowerFacts(true, 76, false, false, TimeSpan.FromMinutes(214))
        : new PowerFacts(hub.Power.HasBattery, hub.Power.Percent, hub.Power.Charging, hub.Power.PluggedIn, hub.Power.TimeLeft);

    public static float Volume(Hub? hub) => hub?.Volume.Volume ?? 0.62f;
    public static bool Muted(Hub? hub) => hub?.Volume.Muted ?? false;
    public static float Peak(Hub? hub) => hub?.Volume.Peak ?? (float)(0.35 + 0.4 * Wave(1.3));
}

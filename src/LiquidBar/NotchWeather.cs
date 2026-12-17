using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace LiquidBar;

/// <summary>
/// Current weather for the island (the resting pill and the Today tab), fetched at most every
/// 20 minutes from the same free services the weather widget uses: a rough location from the
/// IP address (geojs.io), then Open-Meteo.
/// </summary>
internal static class NotchWeather
{
    public sealed record Now(string Icon, string Text, double Temp, double Hi, double Lo, string City);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static Now? _last;
    private static DateTime _at = DateTime.MinValue;
    private static Task<Now?>? _pending;

    /// <summary>The latest reading without waiting (null until the first fetch lands).</summary>
    public static Now? Last => _last;

    public static Task<Now?> GetAsync()
    {
        if (_last != null && (DateTime.UtcNow - _at).TotalMinutes < 20) return Task.FromResult<Now?>(_last);
        return _pending ??= Fetch();
    }

    private static async Task<Now?> Fetch()
    {
        try
        {
            using var geo = JsonDocument.Parse(await Http.GetStringAsync("https://get.geojs.io/v1/ip/geo.json"));
            var g = geo.RootElement;
            string lat = g.GetProperty("latitude").GetString() ?? "0", lon = g.GetProperty("longitude").GetString() ?? "0";
            string city = g.TryGetProperty("city", out var c) ? c.GetString() ?? "" : "";
            bool metric = RegionInfo.CurrentRegion.IsMetric;
            string url = $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&current=temperature_2m,weather_code,is_day" +
                         $"&daily=temperature_2m_max,temperature_2m_min&forecast_days=1&timezone=auto{(metric ? "" : "&temperature_unit=fahrenheit")}";
            using var wx = JsonDocument.Parse(await Http.GetStringAsync(url));
            var cur = wx.RootElement.GetProperty("current");
            var daily = wx.RootElement.GetProperty("daily");
            var (icon, text) = Describe(cur.GetProperty("weather_code").GetInt32(), cur.GetProperty("is_day").GetInt32() == 1);
            _last = new Now(icon, text, cur.GetProperty("temperature_2m").GetDouble(),
                daily.GetProperty("temperature_2m_max")[0].GetDouble(), daily.GetProperty("temperature_2m_min")[0].GetDouble(), city);
            _at = DateTime.UtcNow;
        }
        catch
        {
            _at = DateTime.UtcNow.AddMinutes(-17);   // try again in a few minutes
        }
        finally { _pending = null; }
        return _last;
    }

    /// <summary>Symbol (Segoe UI Symbol) and words for an Open-Meteo weather code.</summary>
    public static (string Icon, string Text) Describe(int code, bool day) => code switch
    {
        0 => (day ? "☀" : "☾", "Clear"),
        1 or 2 => (day ? "⛅" : "☁", code == 1 ? "Mostly clear" : "Partly cloudy"),
        3 => ("☁", "Cloudy"),
        45 or 48 => ("☁", "Fog"),
        >= 51 and <= 67 => ("☂", code < 61 ? "Drizzle" : "Rain"),
        >= 71 and <= 77 => ("❄", "Snow"),
        >= 80 and <= 82 => ("☂", "Showers"),
        85 or 86 => ("❄", "Snow showers"),
        >= 95 => ("⚡", "Thunderstorm"),
        _ => ("☁", "Weather"),
    };
}

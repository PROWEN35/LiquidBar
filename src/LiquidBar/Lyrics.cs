using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace LiquidBar;

/// <summary>
/// Time-synced lyrics from LRCLIB (lrclib.net, free, no account). Only the song's title,
/// artist and length are sent. Results are kept in memory per track.
/// </summary>
internal static class Lyrics
{
    public sealed record Line(double At, string Text);

    private static readonly HttpClient Http = CreateClient();
    private static readonly Dictionary<string, List<Line>?> Cache = new();
    private static readonly Regex Stamp = new(@"^\[(\d+):(\d+(?:\.\d+)?)\]\s*(.*)$", RegexOptions.Compiled);

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        // LRCLIB asks clients to say who they are.
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"LiquidBar ({App.RepoUrl})");
        return c;
    }

    /// <summary>Synced lines for a song, or null when none are known.</summary>
    public static async Task<List<Line>?> GetAsync(string title, string artist, double duration)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) return null;
        string key = $"{title}|{artist}";
        if (Cache.TryGetValue(key, out var known)) return known;
        List<Line>? lines = null;
        try
        {
            string url = "https://lrclib.net/api/get?track_name=" + Uri.EscapeDataString(title) + "&artist_name=" + Uri.EscapeDataString(artist);
            if (duration > 0) url += "&duration=" + Math.Round(duration).ToString(CultureInfo.InvariantCulture);
            using var resp = await Http.GetAsync(url);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("syncedLyrics", out var synced) && synced.ValueKind == JsonValueKind.String)
                    lines = Parse(synced.GetString()!);
            }
        }
        catch { /* offline or not found: no lyrics */ }
        Cache[key] = lines;
        return lines;
    }

    private static List<Line>? Parse(string lrc)
    {
        var lines = new List<Line>();
        foreach (var raw in lrc.Split('\n'))
        {
            var m = Stamp.Match(raw.Trim());
            if (!m.Success) continue;
            double at = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60 + double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            lines.Add(new Line(at, m.Groups[3].Value.Trim()));
        }
        lines.Sort((a, b) => a.At.CompareTo(b.At));
        return lines.Count > 0 ? lines : null;
    }

    /// <summary>The line being sung at <paramref name="position"/> seconds ("" between lines).</summary>
    public static string At(List<Line> lines, double position)
    {
        string text = "";
        foreach (var l in lines)
        {
            if (l.At > position + 0.15) break;
            text = l.Text;
        }
        return text;
    }
}

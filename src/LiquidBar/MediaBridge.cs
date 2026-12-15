using System;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace LiquidBar;

internal sealed record MediaInfo(
    bool Active,
    string Title,
    string Artist,
    string Album,
    bool Playing,
    bool CanNext,
    bool CanPrevious,
    double Position,
    double Duration,
    byte[]? Thumbnail,
    string? ThumbnailDataUrl,
    string TrackKey)
{
    public static readonly MediaInfo None = new(false, "", "", "", false, false, false, 0, 0, null, null, "");
}

/// <summary>
/// Now-playing info and transport controls from Windows' media sessions (Spotify,
/// browsers, Media Player…). Used by the Music Island and by widgets with the
/// "media" permission.
/// </summary>
internal sealed class MediaBridge
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private string? _thumbKey;
    private byte[]? _thumbBytes;
    private string? _thumbData;

    public MediaInfo Last { get; private set; } = MediaInfo.None;

    private async Task<GlobalSystemMediaTransportControlsSessionManager> Manager() =>
        _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

    public async Task<MediaInfo> GetAsync()
    {
        try
        {
            var session = (await Manager()).GetCurrentSession();
            if (session == null) return Last = MediaInfo.None;

            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();

            string key = $"{props.Title}|{props.Artist}|{props.AlbumTitle}";
            if (key != _thumbKey)
            {
                _thumbKey = key;
                _thumbBytes = await ReadThumbnail(props.Thumbnail);
                _thumbData = _thumbBytes == null ? null : "data:image/png;base64," + Convert.ToBase64String(_thumbBytes);
            }

            bool playing = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            double duration = Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds);
            double position = timeline.Position.TotalSeconds;
            if (playing) position += (DateTimeOffset.Now - timeline.LastUpdatedTime).TotalSeconds;

            return Last = new MediaInfo(true, props.Title ?? "", props.Artist ?? "", props.AlbumTitle ?? "", playing,
                playback.Controls.IsNextEnabled, playback.Controls.IsPreviousEnabled,
                Math.Clamp(position, 0, duration), duration, _thumbBytes, _thumbData, key);
        }
        catch
        {
            return Last = MediaInfo.None;
        }
    }

    public static string ToJson(MediaInfo m)
    {
        float volume = AudioVolume.Get();
        if (!m.Active) return JsonSerializer.Serialize(new { type = "media", active = false, volume, muted = AudioVolume.GetMute() });
        return JsonSerializer.Serialize(new
        {
            type = "media",
            active = true,
            title = m.Title,
            artist = m.Artist,
            album = m.Album,
            playing = m.Playing,
            canNext = m.CanNext,
            canPrevious = m.CanPrevious,
            position = m.Position,
            duration = m.Duration,
            thumbnail = m.ThumbnailDataUrl,
            volume,
            muted = AudioVolume.GetMute(),
        });
    }

    private static async Task<byte[]?> ReadThumbnail(IRandomAccessStreamReference? reference)
    {
        if (reference == null) return null;
        try
        {
            using var stream = await reference.OpenReadAsync();
            if (stream.Size == 0 || stream.Size > 4 * 1024 * 1024) return null;
            var buffer = new byte[stream.Size];
            using (var reader = new DataReader(stream))
            {
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(buffer);
            }
            return buffer;
        }
        catch
        {
            return null;
        }
    }

    public async Task SeekAsync(double seconds)
    {
        try
        {
            var session = (await Manager()).GetCurrentSession();
            if (session == null) return;
            var timeline = session.GetTimelineProperties();
            var target = timeline.StartTime + TimeSpan.FromSeconds(Math.Max(0, seconds));
            await session.TryChangePlaybackPositionAsync(target.Ticks);
        }
        catch { }
    }

    public async Task CommandAsync(string? action)
    {
        try
        {
            var session = (await Manager()).GetCurrentSession();
            if (session == null) return;
            switch (action)
            {
                case "playpause": await session.TryTogglePlayPauseAsync(); break;
                case "next": await session.TrySkipNextAsync(); break;
                case "previous": await session.TrySkipPreviousAsync(); break;
            }
        }
        catch { }
    }
}

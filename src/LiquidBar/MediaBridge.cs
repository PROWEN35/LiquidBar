using System;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace LiquidBar;

/// <summary>
/// Now-playing info and transport controls from Windows' media sessions (Spotify,
/// browsers, Media Player…). Sent to widgets with the "media" permission.
/// </summary>
internal sealed class MediaBridge
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private string? _thumbKey;
    private string? _thumbData;

    private async Task<GlobalSystemMediaTransportControlsSessionManager> Manager() =>
        _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

    public async Task<string> SnapshotJsonAsync()
    {
        try
        {
            var session = (await Manager()).GetCurrentSession();
            if (session == null) return JsonSerializer.Serialize(new { type = "media", active = false });

            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();

            string key = $"{props.Title}|{props.Artist}|{props.AlbumTitle}";
            if (key != _thumbKey)
            {
                _thumbKey = key;
                _thumbData = await ReadThumbnail(props.Thumbnail);
            }

            double duration = (timeline.EndTime - timeline.StartTime).TotalSeconds;
            double position = timeline.Position.TotalSeconds;
            if (playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                position += (DateTimeOffset.Now - timeline.LastUpdatedTime).TotalSeconds;

            return JsonSerializer.Serialize(new
            {
                type = "media",
                active = true,
                app = session.SourceAppUserModelId,
                title = props.Title,
                artist = props.Artist,
                album = props.AlbumTitle,
                playing = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                canNext = playback.Controls.IsNextEnabled,
                canPrevious = playback.Controls.IsPreviousEnabled,
                position = Math.Clamp(position, 0, Math.Max(duration, 0)),
                duration = Math.Max(duration, 0),
                thumbnail = _thumbData,
            });
        }
        catch
        {
            return JsonSerializer.Serialize(new { type = "media", active = false });
        }
    }

    private static async Task<string?> ReadThumbnail(IRandomAccessStreamReference? reference)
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
            var type = string.IsNullOrEmpty(stream.ContentType) ? "image/png" : stream.ContentType;
            return $"data:{type};base64,{Convert.ToBase64String(buffer)}";
        }
        catch
        {
            return null;
        }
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

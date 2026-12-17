using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Win10MediaOsd;

internal sealed record MediaInfo(
    bool HasSession,
    string Title,
    string Artist,
    string AppName,
    bool IsPlaying,
    bool CanPrevious,
    bool CanNext,
    bool ThumbnailUpdated,
    Bitmap? Thumbnail)
{
    public static readonly MediaInfo Empty = new(false, string.Empty, string.Empty, string.Empty, false, false, false, true, null);
}

/// <summary>
/// Event-driven WinRT SMTC (GlobalSystemMediaTransportControls) listener.
/// Zero polling: reacts only to session, metadata, and playback state events,
/// deduplicates unchanged updates, and avoids cloning bitmaps on play/pause.
/// </summary>
internal sealed class MediaSessionService : IDisposable
{
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private string _lastArtKey = string.Empty;
    private bool _disposed;

    public MediaInfo Current { get; private set; } = MediaInfo.Empty;
    public event Action<MediaInfo>? MediaChanged;

    public async Task InitializeAsync()
    {
        if (_disposed) return;

        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_disposed) return;

            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            AttachToSession(_manager.GetCurrentSession());
            await RefreshAsync();
        }
        catch
        {
            // SMTC unavailable; widget will still function for volume OSD.
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        GlobalSystemMediaTransportControlsSession? session = _currentSession;
        if (session is null) return;

        try
        {
            await session.TryTogglePlayPauseAsync();
        }
        catch { }
    }

    public async Task NextTrackAsync()
    {
        GlobalSystemMediaTransportControlsSession? session = _currentSession;
        if (session is null) return;

        try
        {
            await session.TrySkipNextAsync();
        }
        catch { }
    }

    public async Task PreviousTrackAsync()
    {
        GlobalSystemMediaTransportControlsSession? session = _currentSession;
        if (session is null) return;

        try
        {
            await session.TrySkipPreviousAsync();
        }
        catch { }
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        if (_disposed) return;
        AttachToSession(sender.GetCurrentSession());
        _ = RefreshAsync();
    }

    private void AttachToSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (_currentSession is not null)
        {
            try
            {
                _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                _currentSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            }
            catch { }
        }

        _currentSession = session;

        if (_currentSession is not null)
        {
            try
            {
                _currentSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
                _currentSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
            }
            catch { }
        }
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        if (_disposed) return;
        _ = RefreshAsync();
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        if (_disposed) return;
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        await _refreshLock.WaitAsync();
        try
        {
            if (_disposed) return;

            GlobalSystemMediaTransportControlsSession? session = _currentSession;
            if (session is null)
            {
                if (!Current.HasSession) return;
                _lastArtKey = string.Empty;
                Publish(MediaInfo.Empty);
                return;
            }

            GlobalSystemMediaTransportControlsSessionPlaybackInfo playback = session.GetPlaybackInfo();
            bool isPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            bool canPrev = playback.Controls.IsPreviousEnabled;
            bool canNext = playback.Controls.IsNextEnabled;

            GlobalSystemMediaTransportControlsSessionMediaProperties? props = null;
            try
            {
                props = await session.TryGetMediaPropertiesAsync();
            }
            catch
            {
                // Session may have just closed.
            }

            if (_disposed) return;

            if (props is null)
            {
                if (!Current.HasSession) return;
                _lastArtKey = string.Empty;
                Publish(MediaInfo.Empty);
                return;
            }

            string title = props.Title?.Trim() ?? string.Empty;
            string artist = props.Artist?.Trim() ?? string.Empty;
            string appName = FormatAppName(session.SourceAppUserModelId);
            if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(artist))
            {
                title = appName;
            }

            string artKey = $"{session.SourceAppUserModelId}|{title}|{artist}";
            bool artChanged = !string.Equals(artKey, _lastArtKey, StringComparison.Ordinal);

            if (!artChanged &&
                Current.HasSession &&
                Current.IsPlaying == isPlaying &&
                Current.CanPrevious == canPrev &&
                Current.CanNext == canNext &&
                string.Equals(Current.Title, title, StringComparison.Ordinal) &&
                string.Equals(Current.Artist, artist, StringComparison.Ordinal) &&
                string.Equals(Current.AppName, appName, StringComparison.Ordinal))
            {
                return;
            }

            Bitmap? decodedThumb = null;
            if (artChanged)
            {
                _lastArtKey = artKey;
                decodedThumb = await DecodeThumbnailAsync(props.Thumbnail);
                if (_disposed)
                {
                    decodedThumb?.Dispose();
                    return;
                }
            }

            Publish(new MediaInfo(
                HasSession: true,
                Title: title,
                Artist: artist,
                AppName: appName,
                IsPlaying: isPlaying,
                CanPrevious: canPrev,
                CanNext: canNext,
                ThumbnailUpdated: artChanged,
                Thumbnail: decodedThumb));
        }
        catch
        {
            // Ignore transient WinRT COM errors when media apps close.
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private void Publish(MediaInfo info)
    {
        Current = info;
        MediaChanged?.Invoke(info);
    }

    private static async Task<Bitmap?> DecodeThumbnailAsync(IRandomAccessStreamReference? thumbRef)
    {
        if (thumbRef is null) return null;

        try
        {
            using IRandomAccessStreamWithContentType winrtStream = await thumbRef.OpenReadAsync();
            using Stream netStream = winrtStream.AsStreamForRead();
            using Image raw = Image.FromStream(netStream, useEmbeddedColorManagement: false, validateImageData: false);

            const int targetSize = 192;
            var result = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppPArgb);
            using Graphics g = Graphics.FromImage(result);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            int srcMin = Math.Min(raw.Width, raw.Height);
            int srcX = (raw.Width - srcMin) / 2;
            int srcY = (raw.Height - srcMin) / 2;
            g.DrawImage(
                raw,
                new Rectangle(0, 0, targetSize, targetSize),
                new Rectangle(srcX, srcY, srcMin, srcMin),
                GraphicsUnit.Pixel);

            return result;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatAppName(string? aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return string.Empty;

        string name = aumid;
        int bangIndex = name.IndexOf('!');
        if (bangIndex >= 0)
        {
            string beforeBang = name[..bangIndex];
            int dotIndex = beforeBang.IndexOf('.');
            name = dotIndex > 0 ? beforeBang[..dotIndex] : beforeBang;
        }

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        int lastDot = name.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < name.Length - 1)
        {
            name = name[(lastDot + 1)..];
        }

        if (name.Length == 0) return string.Empty;
        return char.ToUpperInvariant(name[0]) + name[1..];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        AttachToSession(null);
        if (_manager is not null)
        {
            try { _manager.CurrentSessionChanged -= OnCurrentSessionChanged; } catch { }
            _manager = null;
        }

        _refreshLock.Dispose();
    }
}

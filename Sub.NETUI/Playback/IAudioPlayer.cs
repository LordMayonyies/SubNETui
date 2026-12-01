using Sub.NETUI.Subsonic;

namespace Sub.NETUI.Playback;

public interface IAudioPlayer : IDisposable
{
    event EventHandler? TrackEnded;

    /// <summary>Raised when the player moves on to the stream queued with <see cref="PreloadAsync"/> by itself.</summary>
    event EventHandler<Uri>? PreloadedTrackStarted
    {
        add { }
        remove { }
    }

    /// <summary>Raised when the stream that is playing cannot be loaded and nothing is queued after it.</summary>
    event EventHandler<Uri>? TrackFailed
    {
        add { }
        remove { }
    }

    bool IsPlaying { get; }

    bool IsPaused { get; }

    /// <summary>The format Navidrome should transcode the song to, or <c>null</c> to stream the original file.</summary>
    string? GetStreamFormat(Song song) => null;

    Task PlayAsync(Uri streamUri, TimeSpan startPosition = default, CancellationToken cancellationToken = default);

    /// <summary>Queues the stream that follows the current one so it starts without a gap; <c>null</c> clears it.</summary>
    Task PreloadAsync(Uri? streamUri, CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task TogglePauseAsync(CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);

    Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default);

    Task<(TimeSpan? Position, TimeSpan? Duration)> GetProgressAsync(CancellationToken cancellationToken = default);
}
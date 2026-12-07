namespace KHost.Plugins.Spotify.Control;

/// <summary>Drives the Spotify desktop app on this machine. Nothing here chooses its level: the
/// room's Spotify volume is set in Spotify, and a fade or mute only ever comes back to it.</summary>
public interface ISpotifyController
{
    /// <summary>What this backend cannot do, logged once at startup. Not a host warning: the host
    /// flashes those, and a standing limitation is nothing a host can act on.</summary>
    string? Limitation { get; }

    /// <summary>Raised when Spotify moved without being asked: the host pressed pause in its own
    /// window, or a track ended. Silence means "no news", never "nothing changed".</summary>
    event EventHandler? PlaybackChanged;

    /// <summary>Begins watching, where the platform offers a way to be told. Defaulted to nothing
    /// so a backend that can only be asked need not pretend otherwise.</summary>
    Task StartWatchingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>What Spotify is doing right now, or null when this backend cannot see. Asked rather
    /// than remembered: a host who set break music on before the first singer stays on.</summary>
    Task<SpotifyState?> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Begins playback, loading <paramref name="contextUri"/> first when one is given.
    /// False when Spotify could not be reached, so the console does not sit showing Playing.</summary>
    Task<bool> StartAsync(string? contextUri, bool shuffle, CancellationToken cancellationToken = default);

    Task PauseAsync(CancellationToken cancellationToken = default);
    Task ResumeAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    Task SkipAsync(CancellationToken cancellationToken = default);

    /// <summary>Takes Spotify to silence over <paramref name="fade"/> and leaves it playing.</summary>
    /// <returns>False where this cannot reach Spotify's level. Defaulted to that: a backend only
    /// sends commands, and the fading layer above it is what mutes.</returns>
    Task<bool> MuteAsync(TimeSpan fade, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Brings back the level a <see cref="MuteAsync"/> took away, over <paramref name="fade"/>.</summary>
    Task UnmuteAsync(TimeSpan fade, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

using KHost.Plugins.Spotify.Control;

namespace KHost.Plugins.Spotify.Tests;

/// <summary>Records the calls in order. Hand-rolled rather than substituted so a test can assert
/// what was sent to Spotify and, just as importantly, that nothing else was.</summary>
public sealed class FakeSpotifyController : ISpotifyController
{
    public List<string> Calls { get; } = [];

    public string? Limitation { get; set; }

    public event EventHandler? PlaybackChanged;

    /// <summary>Stands in for Spotify moving without being asked.</summary>
    public void RaisePlaybackChanged() => PlaybackChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Kept off <see cref="Calls"/> on purpose: that list is what tests assert commands
    /// against, and a watch is not a command a host issued.</summary>
    public bool WatchStarted { get; private set; }

    public Task StartWatchingAsync(CancellationToken cancellationToken = default)
    {
        WatchStarted = true;

        return Task.CompletedTask;
    }

    public bool CanStart { get; set; } = true;

    /// <summary>Whether start and resume leave <see cref="State"/> playing. Off by default: the
    /// stall tests stand up a Spotify on which play does not take.</summary>
    public bool PlaysWhenAsked { get; set; }

    private void PlayIfAsked()
    {
        if (PlaysWhenAsked && State is not null)
            State = State with { Playback = SpotifyPlayback.Playing };
    }

    public string? StartedContextUri { get; private set; }
    public bool StartedWithShuffle { get; private set; }

    /// <summary>What the backend reports. Null stands for a backend that cannot see.</summary>
    public SpotifyState? State { get; set; } = SpotifyState.Stopped;

    /// <summary>Reads to hand out before falling back to <see cref="State"/>, so a test can stand
    /// a transport up that answers with the old track first, until a skip lands.</summary>
    public Queue<SpotifyState?> QueuedStates { get; } = new();

    public Task<SpotifyState?> GetStateAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add("state");

        return Task.FromResult(QueuedStates.Count > 0 ? QueuedStates.Dequeue() : State);
    }

    public Task<bool> StartAsync(string? contextUri, bool shuffle, CancellationToken cancellationToken = default)
    {
        StartedContextUri = contextUri;
        StartedWithShuffle = shuffle;

        Calls.Add("start");

        if (CanStart)
            PlayIfAsked();

        return Task.FromResult(CanStart);
    }

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add("pause");
        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add("resume");
        PlayIfAsked();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add("stop");
        return Task.CompletedTask;
    }

    public Task SkipAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add("skip");
        return Task.CompletedTask;
    }

    /// <summary>Whether a mute is taken. Off by default, as on every real backend: muting is the
    /// fader's job, not the backend's.</summary>
    public bool CanMute { get; set; }

    public Task<bool> MuteAsync(TimeSpan fade, CancellationToken cancellationToken = default)
    {
        Calls.Add($"mute {fade.TotalMilliseconds:0}");
        return Task.FromResult(CanMute);
    }

    public Task UnmuteAsync(TimeSpan fade, CancellationToken cancellationToken = default)
    {
        Calls.Add($"unmute {fade.TotalMilliseconds:0}");
        return Task.CompletedTask;
    }
}

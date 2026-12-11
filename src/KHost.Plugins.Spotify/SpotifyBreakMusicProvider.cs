using KHost.Abstractions.Exceptions;
using KHost.Abstractions.Messaging;
using KHost.Abstractions.Messaging.Messages;
using KHost.Abstractions.Models;
using KHost.Abstractions.Services;
using KHost.Plugins.Spotify.Control;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KHost.Plugins.Spotify;

/// <summary>Break music out of the Spotify desktop app on this machine. The host carries none of
/// this audio, so nothing here routes it to a screen or Cast. Spotify's level is only ever faded
/// away from and back to wherever the host set it.</summary>
public sealed class SpotifyBreakMusicProvider : IBreakMusicProvider, IDisposable
{
    /// <summary>Up to a second and a half, which is longer than Spotify has needed to turn a
    /// track over here and short enough that a refused skip does not hold the console.</summary>
    private static readonly TimeSpan SkipSettleInterval = TimeSpan.FromMilliseconds(150);
    private const int SkipSettleAttempts = 10;

    /// <summary>A Spotify that refuses a track reports Playing for about half a second and then
    /// Paused at 0:00, so the first read is taken past that flicker.</summary>
    internal static readonly TimeSpan PlayConfirmSettle = TimeSpan.FromMilliseconds(1500);
    internal static readonly TimeSpan PlayConfirmInterval = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan PlayConfirmLimit = TimeSpan.FromSeconds(4);

    private readonly ILogger<SpotifyBreakMusicProvider> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly IMessageBroker? _broker;
    private readonly ISpotifyController _controller;
    private readonly IPluginContext _context;
    private readonly IOptionsMonitor<SpotifySettings> _settings;
    private readonly IDisposable? _settingsSubscription;
    private string? _warnedPlaylist;

    /// <summary>A mute landed and neither an unmute nor a stop has followed.</summary>
    private volatile bool _muted;

    /// <summary>Long enough for a stop and the restore behind it, which waits up to two seconds
    /// for Spotify to go quiet on Windows.</summary>
    private static readonly TimeSpan DisposeStopLimit = TimeSpan.FromSeconds(5);

    public SpotifyBreakMusicProvider(
        ILogger<SpotifyBreakMusicProvider> logger, IPluginContext context, IOptionsMonitor<SpotifySettings> settings,
        IMessageBroker broker, IFlashService flash, IBreakMusicSettings breakMusic)
        : this(logger, context, settings, controller: null, broker, flash, breakMusic: breakMusic)
    {
    }

    /// <param name="controller">A stand-in for the platform backend; null picks the one for this OS.</param>
    /// <param name="fader">Null picks this OS's own when the backend is too, and fades nothing
    /// around a stand-in backend.</param>
    internal SpotifyBreakMusicProvider(
        ILogger<SpotifyBreakMusicProvider> logger,
        IPluginContext context,
        IOptionsMonitor<SpotifySettings> settings,
        ISpotifyController? controller,
        IMessageBroker? broker = null,
        IFlashService? flash = null,
        ISpotifyFader? fader = null,
        TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        IBreakMusicSettings? breakMusic = null)
    {
        _logger = logger;
        _broker = broker;
        _delay = delay ?? Task.Delay;
        _context = context;
        _settings = settings;

        var platform = controller
            ?? SpotifyControllerFactory.ForCurrentPlatform(logger, () => Settings.LaunchIfNotRunning);

        if (controller is null)
            fader ??= SpotifyControllerFactory.FaderForCurrentPlatform(logger);

        if (fader is not null)
        {
            platform = new FadingSpotifyController(
                platform, fader, () => breakMusic?.FadeDuration ?? TimeSpan.Zero, flash);
        }

        platform = new StallRecoveringSpotifyController(
            platform, time ?? TimeProvider.System, logger, () => Settings.RecoverStalledPlayback);

        _controller = platform;

        WarnIfPlaylistUnusable();
        _settingsSubscription = settings.OnChange((_, _) => WarnIfPlaylistUnusable());

        // Logged, not added as a warning: the host flashes every warning, and nothing here is
        // anything a host can act on, least of all while another provider is selected.
        if (_controller.Limitation is { } limitation)
            _logger.LogInformation("Spotify break music: {Limitation}", limitation);

        // Relayed onto the broker, which is how the SDK says a provider reports moving on its own.
        // The host re-reads on it, so this carries no payload of its own.
        _controller.PlaybackChanged += (_, _) => _broker?.Announce(new BreakMusicTrackChanged(SourceName));

        // Fire and forget: the console must not wait on another app to finish starting, and a
        // watch that never binds only costs the live display, not the host's ability to ask.
        _ = _controller.StartWatchingAsync();
    }

    /// <summary>Read on each use, never copied at construction: a save lands in CurrentValue
    /// without a restart.</summary>
    private SpotifySettings Settings => _settings.CurrentValue;

    /// <summary>Once per distinct bad value, so an unrelated save does not repeat the warning.</summary>
    private void WarnIfPlaylistUnusable()
    {
        var playlist = Settings.PlaylistUri;
        var unusable = !string.IsNullOrWhiteSpace(playlist) && SpotifyUri.Normalize(playlist) is null;

        if (!unusable)
        {
            _warnedPlaylist = null;
            return;
        }

        if (playlist == _warnedPlaylist)
            return;

        _warnedPlaylist = playlist;
        _context.AddWarning(
            $"'{playlist}' is not a Spotify playlist, album or artist link, so break "
            + "music will resume whatever Spotify already has loaded instead.");
    }

    /// <summary>Whatever Spotify says, so the host need not have started it to know about it.</summary>
    public async Task<BreakMusicPlayback?> ReadPlaybackAsync(CancellationToken cancellationToken = default)
    {
        var state = await _controller.GetStateAsync(cancellationToken);

        if (state is null)
            return null;

        CurrentTrack = ToTrack(state) ?? CurrentTrack;

        return state.Playback switch
        {
            SpotifyPlayback.Playing => BreakMusicPlayback.Playing,
            SpotifyPlayback.Paused => BreakMusicPlayback.Paused,
            _ => BreakMusicPlayback.Stopped,
        };
    }

    public string DisplayName => "Spotify";

    public string SourceName => nameof(SpotifyBreakMusicProvider);

    /// <summary>A property cannot go and ask, so this is refreshed by the transport calls rather
    /// than polled, naming what is on without putting a timer on Spotify for a whole shift.</summary>
    public BreakMusicTrack? CurrentTrack { get; private set; }

    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        // Asked before anything is sent: a host who put Spotify on themselves while waiting for a
        // first singer is already doing what was wanted, and the console should say so.
        var before = await _controller.GetStateAsync(cancellationToken);

        if (before?.Playback == SpotifyPlayback.Playing)
        {
            _logger.LogInformation("Spotify was already playing; leaving it as the host set it");
            CurrentTrack = ToTrack(before);

            return true;
        }

        var settings = Settings;

        if (!await _controller.StartAsync(SpotifyUri.Normalize(settings.PlaylistUri), settings.Shuffle, cancellationToken))
        {
            _logger.LogWarning("Spotify refused to start break music");

            throw new KHostException(
                "Spotify couldn't be started. Check that Spotify is installed and reachable, "
                + "then try again.",
                "Check that Spotify is installed and reachable, then try again.",
                "KH-SPOTIFY-START-FAILED");
        }

        await ConfirmPlayingAsync(cancellationToken);

        _logger.LogInformation("Break music playing from Spotify");

        return true;
    }

    /// <summary>Spotify accepts play from every route, its own button included, and then pauses
    /// at 0:00 when it cannot play the track; without this the console shows Playing over silence.</summary>
    /// <exception cref="KHostException">Spotify is readable and did not stay playing.</exception>
    private async Task ConfirmPlayingAsync(CancellationToken cancellationToken)
    {
        var state = await ReadAfterPlayAsync(cancellationToken);

        CurrentTrack = ToTrack(state) ?? CurrentTrack;

        // Unreadable is not refused: a backend that cannot see has nothing to confirm with.
        if (state is null || state.Playback == SpotifyPlayback.Playing)
            return;

        _logger.LogWarning(
            "Spotify was asked to play {Title} but is {Playback}; Spotify itself is not playing it",
            state.Title, state.Playback);

        // A Spotify that has never played anything and was given no playlist has nothing to play,
        // which pressing play in Spotify will not fix either.
        if (string.IsNullOrWhiteSpace(state.Title) && SpotifyUri.Normalize(Settings.PlaylistUri) is null)
        {
            throw new KHostException(
                "Spotify has nothing to play.",
                "Set a playlist in the Spotify plugin's settings, or play something in Spotify once.",
                "KH-SPOTIFY-NOTHING-LOADED");
        }

        throw new KHostException(
            "Spotify was asked to play but stayed paused.",
            "Press play in Spotify itself. If it says it can't play this right now, the fault is in "
            + "Spotify or its audio output, not KHost.",
            "KH-SPOTIFY-NOT-PLAYING");
    }

    /// <summary>The first Playing read past the settle, or the last read once the limit passes.</summary>
    private async Task<SpotifyState?> ReadAfterPlayAsync(CancellationToken cancellationToken)
    {
        await _delay(PlayConfirmSettle, cancellationToken);

        for (var waited = PlayConfirmSettle; ; waited += PlayConfirmInterval)
        {
            var state = await _controller.GetStateAsync(cancellationToken);

            if (state is null || state.Playback == SpotifyPlayback.Playing || waited >= PlayConfirmLimit)
                return state;

            await _delay(PlayConfirmInterval, cancellationToken);
        }
    }

    internal static BreakMusicTrack? ToTrack(SpotifyState? state)
        => string.IsNullOrWhiteSpace(state?.Title)
            ? null
            : new BreakMusicTrack { Title = state.Title, Artist = state.Artist ?? string.Empty };

    public Task PauseAsync(CancellationToken cancellationToken = default)
        => _controller.PauseAsync(cancellationToken);

    /// <summary>Starts the playlist instead when Spotify has no track: a freshly launched client
    /// reports itself paused with nothing loaded, and accepts a resume that then plays nothing.</summary>
    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        var state = await _controller.GetStateAsync(cancellationToken);

        // Unreadable is not empty: a backend that cannot see still has only the resume to try.
        if (state is not null && string.IsNullOrWhiteSpace(state.Title))
        {
            await StartAsync(cancellationToken);
            return;
        }

        await _controller.ResumeAsync(cancellationToken);

        await ConfirmPlayingAsync(cancellationToken);
    }

    /// <summary><paramref name="fadeDuration"/> is ignored: the fade is KHost's App Setting,
    /// read live, and the level is put back once stopped so Spotify is never left muted.</summary>
    /// <remarks>While muted, nothing is faded: Spotify is stopped, then put back at the level
    /// from before the mute.</remarks>
    public async Task StopAsync(TimeSpan? fadeDuration = null, CancellationToken cancellationToken = default)
    {
        await _controller.StopAsync(cancellationToken);

        _muted = false;
    }

    /// <summary>Skipping is the one command that changes what is playing, so this reads the track
    /// back afterwards instead of trusting the console's last render of it.</summary>
    public async Task SkipAsync(CancellationToken cancellationToken = default)
    {
        // Read rather than taken from CurrentTrack: Spotify moves on by itself as tracks end, so
        // a settle compared against the last shown track would stop on the one being left.
        var before = (await _controller.GetStateAsync(cancellationToken))?.Title;

        await _controller.SkipAsync(cancellationToken);

        CurrentTrack = ToTrack(await ReadSettledStateAsync(before, cancellationToken));
    }

    /// <summary>Polled rather than slept a fixed delay, so a quick machine is not held to the worst
    /// case; giving up returns the last read rather than the stale title being skipped past.</summary>
    private async Task<SpotifyState?> ReadSettledStateAsync(string? previousTitle, CancellationToken cancellationToken)
    {
        SpotifyState? state = null;

        for (var attempt = 0; attempt < SkipSettleAttempts; attempt++)
        {
            await Task.Delay(SkipSettleInterval, cancellationToken);

            state = await _controller.GetStateAsync(cancellationToken);

            if (state?.Title is not { Length: > 0 } title || title != previousTitle)
                return state;
        }

        return state;
    }

    /// <summary>Takes Spotify's own level to silence over <paramref name="fadeDuration"/> and
    /// leaves it playing. False on Linux, or wherever its level cannot be reached: the host then
    /// stops it for the song instead.</summary>
    public async Task<bool> MuteAsync(TimeSpan fadeDuration, CancellationToken cancellationToken = default)
    {
        var muted = await _controller.MuteAsync(fadeDuration, cancellationToken);

        _muted = muted;

        if (muted)
            _logger.LogInformation("Break music muted in Spotify; it keeps playing, silent");
        else
            _logger.LogInformation("Spotify could not be muted, so the host stops it instead");

        return muted;
    }

    /// <summary>Back to the level from before the mute, from wherever the track has got to.</summary>
    public async Task UnmuteAsync(TimeSpan fadeDuration, CancellationToken cancellationToken = default)
    {
        await _controller.UnmuteAsync(fadeDuration, cancellationToken);

        _muted = false;
    }

    /// <summary>Deliberately nothing: Spotify's level belongs to whoever set it there, not to a
    /// slider the host can move behind the room's back.</summary>
    public Task SetVolumeAsync(float volume, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>The host stops muted music when it closes. If it never did, Spotify is stopped
    /// and its level put back here, so it is not left turned down to nothing.</summary>
    public void Dispose()
    {
        _settingsSubscription?.Dispose();

        if (_muted)
            StopMutedForDispose();
    }

    /// <summary>Best effort, and capped: a Spotify that will not answer must not hold a shutdown.</summary>
    private void StopMutedForDispose()
    {
        try
        {
            if (!Task.Run(() => StopAsync()).Wait(DisposeStopLimit))
                _logger.LogWarning("Spotify did not stop within {Limit} while muted; its level may still be down", DisposeStopLimit);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not put Spotify's level back while muted; it may still be down");
        }
    }

}

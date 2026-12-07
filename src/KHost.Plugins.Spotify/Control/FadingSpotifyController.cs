using KHost.Abstractions.Exceptions;
using KHost.Abstractions.Models;
using KHost.Abstractions.Services;

namespace KHost.Plugins.Spotify.Control;

/// <summary>Fades the platform backend's commands through Spotify's own level, taking nothing
/// away when the level cannot be reached: every command still goes through, just unfaded.</summary>
internal sealed class FadingSpotifyController : ISpotifyController
{
    private readonly ISpotifyController _inner;
    private readonly ISpotifyFader _fader;
    private readonly Func<TimeSpan> _fade;
    private readonly IFlashService? _flash;

    /// <summary>Whether the last fade this end made left Spotify at silence.</summary>
    private volatile bool _silenced;

    /// <summary>Set while a mute holds Spotify silent and playing through a song. Nothing but
    /// <see cref="UnmuteAsync"/> or <see cref="StopAsync"/> may bring the level up meanwhile.</summary>
    private volatile bool _muted;

    /// <summary>A mute took the level down and it has not come back yet. Owed even with fades
    /// off: fades off means no ramp, never "leave Spotify at nothing".</summary>
    private volatile bool _levelOwed;

    /// <summary>Once per run of failures: told once that fades are not landing, not again on
    /// every command until one does.</summary>
    private bool _failureFlashed;

    public FadingSpotifyController(
        ISpotifyController inner, ISpotifyFader fader, Func<TimeSpan> fade, IFlashService? flash = null)
    {
        _inner = inner;
        _fader = fader;
        _fade = fade;
        _flash = flash;

        _inner.PlaybackChanged += (_, _) => PlaybackChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Asked each time: the host changes the length while it runs.</summary>
    private TimeSpan Fade => _fade() is var fade && fade > TimeSpan.Zero ? fade : TimeSpan.Zero;

    /// <summary>A platform that cannot fade at all is said once at startup, rather than flashed
    /// at the host on every start.</summary>
    public string? Limitation => _fader.IsAvailable || Fade == TimeSpan.Zero
        ? _inner.Limitation
        : string.Join(" ", new[]
        {
            _inner.Limitation,
            "Break music is not faded on this platform: it starts and stops at full volume.",
        }.Where(text => !string.IsNullOrWhiteSpace(text)));

    public event EventHandler? PlaybackChanged;

    /// <summary>Zero is the host turning fades off, which is not a failure to report.</summary>
    private bool CanFade => _fader.IsAvailable && Fade > TimeSpan.Zero;

    /// <summary>Also brings back a level an unfinished fade still owes: a KHost closed or killed
    /// mid-fade leaves Spotify low, and it may play on at that level before any command arrives.</summary>
    public async Task StartWatchingAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _inner.StartWatchingAsync(cancellationToken);
        }
        finally
        {
            // Not flashed: nobody asked for anything yet, and the first command reports a fault.
            if (CanFade && await _fader.RestoreOnceHeardAsync(Fade, cancellationToken) == FadeOutcome.Landed)
                _silenced = false;
        }
    }

    public Task<SpotifyState?> GetStateAsync(CancellationToken cancellationToken = default)
        => _inner.GetStateAsync(cancellationToken);

    /// <summary>Silenced before the backend starts it, and brought up once it plays.</summary>
    public async Task<bool> StartAsync(string? contextUri, bool shuffle, CancellationToken cancellationToken = default)
    {
        // Waited for rather than fired off: a playlist that loads while the level is still up is
        // heard as a burst of it before the fade in has begun.
        var silence = await FadeOutAsync(TimeSpan.Zero, cancellationToken);

        if (!await _inner.StartAsync(contextUri, shuffle, cancellationToken))
        {
            // Nothing started, so the silence just set would be permanent.
            if (silence == FadeOutcome.Landed)
                await RestoreAsync(TimeSpan.Zero, cancellationToken);

            return false;
        }

        await ComeBackUpAsync(silence, cancellationToken);

        return true;
    }

    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        await SilenceAsync(Fade, cancellationToken);
        await _inner.PauseAsync(cancellationToken);
    }

    /// <summary>Silenced first even when already silent: the fade out reads the room, so a host
    /// who turned Spotify up while it sat paused has that level come back, not the old one.</summary>
    /// <remarks>While muted (stall recovery pressing play) the level is left alone.</remarks>
    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        if (_muted)
        {
            await _inner.ResumeAsync(cancellationToken);
            return;
        }

        var silence = await FadeOutAsync(TimeSpan.Zero, cancellationToken);

        await _inner.ResumeAsync(cancellationToken);

        await ComeBackUpAsync(silence, cancellationToken);
    }

    /// <summary>The level is put back once stopped, or Spotify is left muted for whoever reaches
    /// for it next.</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_muted)
        {
            await StopMutedAsync(cancellationToken);
            return;
        }

        var faded = await SilenceAsync(Fade, cancellationToken);

        await _inner.StopAsync(cancellationToken);

        // A level a mute still owes comes back even with fades off.
        if ((faded && CanFade || _levelOwed && _fader.IsAvailable)
            && Note(await _fader.RestoreOnceQuietAsync(cancellationToken)))
        {
            _silenced = false;
            _levelOwed = false;
        }
    }

    /// <summary>Not faded while the music is up: a skip is meant to be heard as one. Out of a fade
    /// out the backend resumes a paused client, which would otherwise play to a silent room.</summary>
    public async Task SkipAsync(CancellationToken cancellationToken = default)
    {
        await _inner.SkipAsync(cancellationToken);

        // Muted, a skip (stall recovery's) moves on still silent.
        if (_silenced && !_muted)
            await RestoreAsync(Fade, cancellationToken);
    }

    /// <summary>Takes Spotify to silence over <paramref name="fade"/> and sends it nothing, so it
    /// keeps playing. False where its level cannot be reached, or the fade did not land.</summary>
    /// <remarks>The host's own length, not the App Setting: a fade of zero still mutes, at once.</remarks>
    public async Task<bool> MuteAsync(TimeSpan fade, CancellationToken cancellationToken = default)
    {
        if (!_fader.IsAvailable)
            return false;

        // Before the fade, not after: a stall nudge during it must not bring the level back up.
        _muted = true;

        FadeOutcome outcome;

        try
        {
            outcome = await _fader.SilenceAsync(fade, cancellationToken);
        }
        catch
        {
            // Cut off part way: not muted, but the level may be on its way down and is owed.
            _muted = false;
            _levelOwed = true;
            throw;
        }

        if (Note(outcome))
        {
            _silenced = true;
            _levelOwed = true;
            return true;
        }

        _muted = false;

        // Failed or cut off part way, the level may be anywhere on its way down. It goes back
        // now, so the host's stop that follows starts from where the room had it.
        if (outcome is FadeOutcome.Failed or FadeOutcome.Superseded
            && Note(await _fader.RestoreAsync(TimeSpan.Zero, cancellationToken)))
        {
            _silenced = false;
        }

        return false;
    }

    /// <summary>Brings the level from before the mute back over <paramref name="fade"/>, from
    /// wherever the music has got to.</summary>
    /// <exception cref="KHostException">The level did not come back. The host then stops and
    /// starts afresh, and that stop still owes the level.</exception>
    public async Task UnmuteAsync(TimeSpan fade, CancellationToken cancellationToken = default)
    {
        if (!_muted)
            return;

        var outcome = await _fader.RestoreAsync(fade, cancellationToken);

        if (!Note(outcome))
        {
            throw new KHostException(
                $"Spotify's level could not be brought back after a song ({outcome}).",
                "Check Spotify's volume. KHost will try to start break music again.",
                "KH-SPOTIFY-UNMUTE-FAILED");
        }

        _muted = false;
        _levelOwed = false;
        _silenced = false;
    }

    /// <summary>Already silent, so no fade holds the stop up. The level put back is the one from
    /// before the mute, never the 0 Spotify reads now, and fades being off does not skip it.</summary>
    private async Task StopMutedAsync(CancellationToken cancellationToken)
    {
        _muted = false;

        await _inner.StopAsync(cancellationToken);

        if (Note(await _fader.RestoreOnceQuietAsync(cancellationToken)))
        {
            _levelOwed = false;
            _silenced = false;
        }
    }

    private async Task<bool> SilenceAsync(TimeSpan duration, CancellationToken cancellationToken)
        => await FadeOutAsync(duration, cancellationToken) == FadeOutcome.Landed;

    /// <summary>Null where nothing is faded at all.</summary>
    private async Task<FadeOutcome?> FadeOutAsync(TimeSpan duration, CancellationToken cancellationToken)
    {
        if (!CanFade)
            return null;

        var outcome = await _fader.SilenceAsync(duration, cancellationToken);

        if (Note(outcome))
            _silenced = true;

        return outcome;
    }

    /// <summary>Nothing to fade means Spotify had no audio open, which is how a relaunched one looks:
    /// it may come back at a level an unfinished fade left, so that is waited for and put back.</summary>
    private async Task ComeBackUpAsync(FadeOutcome? silence, CancellationToken cancellationToken)
    {
        // Null is fades off; a level a mute still owes comes back anyway, at once.
        if (silence == FadeOutcome.Landed || (silence is null && _levelOwed))
        {
            await RestoreAsync(Fade, cancellationToken);
        }
        else if (silence == FadeOutcome.NothingToFade
            && Note(await _fader.RestoreOnceHeardAsync(Fade, cancellationToken)))
        {
            _silenced = false;
            _levelOwed = false;
        }
    }

    private async Task RestoreAsync(TimeSpan duration, CancellationToken cancellationToken)
    {
        if (!CanFade && !(_levelOwed && _fader.IsAvailable))
            return;

        if (Note(await _fader.RestoreAsync(duration, cancellationToken)))
        {
            _silenced = false;
            _levelOwed = false;
            _muted = false;
        }
    }

    private bool Note(FadeOutcome outcome)
    {
        if (outcome == FadeOutcome.Landed)
        {
            _failureFlashed = false;
            return true;
        }

        if (outcome == FadeOutcome.Failed && !_failureFlashed)
        {
            _failureFlashed = true;
            _flash?.Show(
                "Spotify: break music could not be faded, so it is starting and stopping at full volume. "
                + "The log says why.",
                FlashType.Warning);
        }

        return false;
    }
}

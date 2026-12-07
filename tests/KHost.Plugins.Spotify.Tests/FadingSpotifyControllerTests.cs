using KHost.Abstractions.Exceptions;
using KHost.Abstractions.Models;
using KHost.Abstractions.Services;
using KHost.Plugins.Spotify.Control;

namespace KHost.Plugins.Spotify.Tests;

/// <summary>The order is the point: each list is what the room hears, fade and command interleaved.</summary>
public class FadingSpotifyControllerTests
{
    private static readonly TimeSpan Fade = TimeSpan.FromMilliseconds(1500);

    private readonly FakeSpotifyController _inner = new();
    private readonly FakeSpotifyFader _fader;
    private readonly IFlashService _flash = Substitute.For<IFlashService>();

    public FadingSpotifyControllerTests() => _fader = new FakeSpotifyFader(_inner.Calls);

    private FadingSpotifyController Build(TimeSpan? fade = null)
        => new(_inner, _fader, () => fade ?? Fade, _flash);

    // The host edits the length while it runs; a copy taken at construction would keep the old one.
    [Fact]
    public async Task AFadeLengthChangedAfterConstruction_IsUsedByTheNextFade()
    {
        var fade = TimeSpan.FromMilliseconds(400);
        var controller = new FadingSpotifyController(_inner, _fader, () => fade, _flash);

        await controller.PauseAsync();
        Assert.Contains("silence 400", _inner.Calls);

        fade = TimeSpan.FromMilliseconds(900);
        _inner.Calls.Clear();
        await controller.PauseAsync();

        Assert.Contains("silence 900", _inner.Calls);
        Assert.DoesNotContain("silence 400", _inner.Calls);
    }

    // ── what each command does with a fader that works ─────────────────────────────────

    // Down at once to cover the playlist loading, up over the fade once it plays.
    [Fact]
    public async Task StartAsync_SilencesFirstStartsThenComesUpOverTheFade()
    {
        Assert.True(await Build().StartAsync("spotify:playlist:x", shuffle: true));

        Assert.Equal(["silence 0", "start", "restore 1500"], _inner.Calls);
    }

    // Nothing started, so the silence just set would be permanent.
    [Fact]
    public async Task StartAsync_TheBackendRefuses_PutsTheLevelBackAtOnce()
    {
        _inner.CanStart = false;

        Assert.False(await Build().StartAsync(null, shuffle: false));

        Assert.Equal(["silence 0", "start", "restore 0"], _inner.Calls);
    }

    [Fact]
    public async Task PauseAsync_FadesOutThenPauses()
    {
        await Build().PauseAsync();

        Assert.Equal(["silence 1500", "pause"], _inner.Calls);
    }

    // Silenced first so the fade out reads the room: a host who turned Spotify up while it sat
    // paused has that level come back.
    [Fact]
    public async Task ResumeAsync_FadesIn()
    {
        await Build().ResumeAsync();

        Assert.Equal(["silence 0", "resume", "restore 1500"], _inner.Calls);
    }

    // The way back has to happen or Spotify is left muted for whoever reaches for it next, but
    // only once its last buffer has played, or that buffer is heard at full level.
    [Fact]
    public async Task StopAsync_FadesOutStopsThenPutsTheLevelBackOnceQuiet()
    {
        await Build().StopAsync();

        Assert.Equal(["silence 1500", "stop", "restore once quiet"], _inner.Calls);
    }

    [Fact]
    public async Task SkipAsync_WhileTheMusicIsUp_IsAPlainSkip()
    {
        var controller = Build();
        await controller.StartAsync(null, shuffle: false);
        _inner.Calls.Clear();

        await controller.SkipAsync();

        Assert.Equal(["skip"], _inner.Calls);
    }

    // The backend's next track resumes a paused client, and the level is still where the fade
    // out left it, so without this the new song plays to a silent room.
    [Fact]
    public async Task SkipAsync_WhileFadedOut_ComesBackUp()
    {
        var controller = Build();
        await controller.PauseAsync();
        _inner.Calls.Clear();

        await controller.SkipAsync();

        Assert.Equal(["skip", "restore 1500"], _inner.Calls);
    }

    [Fact]
    public async Task SkipAsync_AfterAResume_IsAPlainSkipAgain()
    {
        var controller = Build();
        await controller.PauseAsync();
        await controller.ResumeAsync();
        _inner.Calls.Clear();

        await controller.SkipAsync();

        Assert.Equal(["skip"], _inner.Calls);
    }

    // A fade out that never landed left nothing silent to bring back.
    [Fact]
    public async Task SkipAsync_AfterAFadeOutThatFailed_IsAPlainSkip()
    {
        var controller = Build();
        _fader.Outcome = FadeOutcome.Failed;
        await controller.PauseAsync();
        _inner.Calls.Clear();

        await controller.SkipAsync();

        Assert.Equal(["skip"], _inner.Calls);
    }

    // Nothing to silence is how a relaunched Spotify looks: it may be back at a level an
    // unfinished fade left, which only the fader can tell.
    [Fact]
    public async Task StartAsync_SpotifyHadNoAudioOpen_BringsBackAnyLevelOwedOnceItIsHeard()
    {
        _fader.Outcomes.Enqueue(FadeOutcome.NothingToFade);

        Assert.True(await Build().StartAsync(null, shuffle: false));

        Assert.Equal(["silence 0", "start", "restore once heard 1500"], _inner.Calls);
    }

    [Fact]
    public async Task ResumeAsync_SpotifyHadNoAudioOpen_BringsBackAnyLevelOwedOnceItIsHeard()
    {
        _fader.Outcomes.Enqueue(FadeOutcome.NothingToFade);

        await Build().ResumeAsync();

        Assert.Equal(["silence 0", "resume", "restore once heard 1500"], _inner.Calls);
    }

    // A level brought back that way is up, so a skip after it is a plain skip.
    [Fact]
    public async Task SkipAsync_AfterALevelOwedWasBroughtBack_IsAPlainSkip()
    {
        var controller = Build();
        await controller.PauseAsync();
        _fader.Outcomes.Enqueue(FadeOutcome.NothingToFade);
        await controller.ResumeAsync();
        _inner.Calls.Clear();

        await controller.SkipAsync();

        Assert.Equal(["skip"], _inner.Calls);
    }

    // ── a fader that fails, or is not there, costs the fade and nothing else ────────────

    [Fact]
    public async Task StopAsync_TheFadeOutFails_StillStopsAndDoesNotRestoreALevelItNeverLeft()
    {
        _fader.Outcome = FadeOutcome.Failed;

        await Build().StopAsync();

        Assert.Equal(["silence 1500", "stop"], _inner.Calls);
    }

    [Fact]
    public async Task StartAsync_TheSilenceFails_StartsAtFullLevelWithNoFadeIn()
    {
        _fader.Outcome = FadeOutcome.Failed;

        Assert.True(await Build().StartAsync(null, shuffle: false));

        Assert.Equal(["silence 0", "start"], _inner.Calls);
    }

    [Fact]
    public async Task AFailingFader_IsFlashedOnceNotOnEveryCommand()
    {
        _fader.Outcome = FadeOutcome.Failed;

        var controller = Build();
        await controller.StartAsync(null, shuffle: false);
        await controller.PauseAsync();
        await controller.ResumeAsync();

        _flash.Received(1).Show(Arg.Is<string>(text => text.StartsWith("Spotify:")), FlashType.Warning);
    }

    // Once per run of failures: a fade that lands in between means the next failure is news.
    [Fact]
    public async Task AFaderThatRecoversAndFailsAgain_IsFlashedAgain()
    {
        _fader.Outcomes.Enqueue(FadeOutcome.Failed);
        _fader.Outcomes.Enqueue(FadeOutcome.Landed);
        _fader.Outcomes.Enqueue(FadeOutcome.Failed);

        var controller = Build();
        await controller.PauseAsync();
        await controller.PauseAsync();
        await controller.PauseAsync();

        _flash.Received(2).Show(Arg.Any<string>(), FlashType.Warning);
    }

    // A Spotify that is not running, or a fade a newer one replaced, is not something to tell
    // the host about.
    [Theory]
    [InlineData(nameof(FadeOutcome.NothingToFade))]
    [InlineData(nameof(FadeOutcome.Superseded))]
    public async Task AFadeWithNothingToDo_IsNotFlashed(string outcome)
    {
        _fader.Outcome = Enum.Parse<FadeOutcome>(outcome);

        await Build().StartAsync(null, shuffle: false);

        _flash.DidNotReceiveWithAnyArgs().Show(default!, default);
    }

    [Fact]
    public async Task WithNoFaderOnThisPlatform_EveryCommandGoesStraightThrough()
    {
        _fader.IsAvailable = false;

        var controller = Build();
        await controller.StartAsync("spotify:playlist:x", shuffle: true);
        await controller.PauseAsync();
        await controller.ResumeAsync();
        await controller.SkipAsync();
        await controller.StopAsync();

        Assert.Equal(["start", "pause", "resume", "skip", "stop"], _inner.Calls);
        _flash.DidNotReceiveWithAnyArgs().Show(default!, default);
    }

    // Said once at startup instead of flashed at every start.
    [Fact]
    public void WithNoFaderOnThisPlatform_TheLimitationSaysSo()
    {
        _fader.IsAvailable = false;
        _inner.Limitation = "The media keys reach whichever app owns media focus.";

        var limitation = Build().Limitation;

        Assert.StartsWith("The media keys reach whichever app owns media focus.", limitation);
        Assert.Contains("not faded", limitation);
    }

    [Fact]
    public void WithAFader_TheLimitationIsTheBackendsOwn()
    {
        _inner.Limitation = "Spotify cannot be watched on this platform.";

        Assert.Equal("Spotify cannot be watched on this platform.", Build().Limitation);
    }

    // Zero is the host turning fading off: Spotify's level is not touched at all, not even to
    // silence it for an instant.
    [Fact]
    public async Task AFadeOfZero_NeverTouchesTheLevel()
    {
        var controller = Build(TimeSpan.Zero);
        await controller.StartAsync(null, shuffle: false);
        await controller.PauseAsync();
        await controller.StopAsync();

        Assert.Equal(["start", "pause", "stop"], _inner.Calls);
        Assert.Null(controller.Limitation);
    }

    // A negative length is treated as off, so an unfadeable platform has nothing to announce.
    [Fact]
    public void ANegativeFade_CountsAsOff()
    {
        _fader.IsAvailable = false;

        Assert.Null(Build(TimeSpan.FromMilliseconds(-5)).Limitation);
    }

    // ── keeping it playing, silent, through a song ─────────────────────────────────────

    private static readonly TimeSpan MuteFade = TimeSpan.FromMilliseconds(800);

    // Down over the length the host asked for, and nothing sent to Spotify: it keeps playing.
    [Fact]
    public async Task MuteAsync_SilencesOverTheLengthAskedAndKeepsPlaying()
    {
        Assert.True(await Build().MuteAsync(MuteFade));

        Assert.Equal(["silence 800"], _inner.Calls);
    }

    [Fact]
    public async Task MuteAsync_WithNoFaderOnThisPlatform_SaysNoAndTouchesNothing()
    {
        _fader.IsAvailable = false;

        Assert.False(await Build().MuteAsync(MuteFade));

        Assert.Empty(_inner.Calls);
    }

    // Fades off means "no ramp", not "cannot be silenced": the host still wants the room quiet.
    [Fact]
    public async Task MuteAsync_WithFadesOff_StillMutesAtOnce()
    {
        Assert.True(await Build(TimeSpan.Zero).MuteAsync(TimeSpan.Zero));

        Assert.Equal(["silence 0"], _inner.Calls);
    }

    // A Spotify with no audio open has no level to take down, so the host stops it instead.
    [Fact]
    public async Task MuteAsync_SpotifyHasNoAudioOpen_SaysNo()
    {
        _fader.Outcome = FadeOutcome.NothingToFade;

        Assert.False(await Build().MuteAsync(MuteFade));

        Assert.Equal(["silence 800"], _inner.Calls);
    }

    // A fade that failed or was cut off may have left the level anywhere on the way down; it
    // goes back before the host is told no and stops the music its usual way.
    [Theory]
    [InlineData(nameof(FadeOutcome.Failed))]
    [InlineData(nameof(FadeOutcome.Superseded))]
    public async Task MuteAsync_TheFadeDoesNotLand_SaysNoAndPutsTheLevelBack(string outcome)
    {
        _fader.Outcomes.Enqueue(Enum.Parse<FadeOutcome>(outcome));

        Assert.False(await Build(TimeSpan.Zero).MuteAsync(MuteFade));

        Assert.Equal(["silence 800", "restore 0"], _inner.Calls);
    }

    // Cut off part way, the level is somewhere on its way down: the host's stop owes it back,
    // even with fades off.
    [Fact]
    public async Task MuteAsync_CancelledPartWay_TheStopAfterPutsTheLevelBack()
    {
        var controller = Build(TimeSpan.Zero);
        _fader.Throws = new OperationCanceledException();

        await Assert.ThrowsAsync<OperationCanceledException>(() => controller.MuteAsync(MuteFade));

        _fader.Throws = null;
        _inner.Calls.Clear();
        await controller.StopAsync();

        Assert.Equal(["stop", "restore once quiet"], _inner.Calls);
    }

    // A cancelled mute is not a mute: stall recovery's play fades in as usual afterwards.
    [Fact]
    public async Task MuteAsync_CancelledPartWay_IsNotLeftMuted()
    {
        var controller = Build();
        _fader.Throws = new OperationCanceledException();
        await Assert.ThrowsAsync<OperationCanceledException>(() => controller.MuteAsync(MuteFade));
        _fader.Throws = null;
        _inner.Calls.Clear();

        await controller.ResumeAsync();

        Assert.Equal(["silence 0", "resume", "restore 1500"], _inner.Calls);
    }

    // A mute that did not land holds nothing: stall recovery's play fades in as usual.
    [Fact]
    public async Task MuteAsync_TheFadeDoesNotLand_IsNotLeftMuted()
    {
        var controller = Build();
        _fader.Outcomes.Enqueue(FadeOutcome.Failed);
        await controller.MuteAsync(MuteFade);
        _inner.Calls.Clear();

        await controller.ResumeAsync();

        Assert.Equal(["silence 0", "resume", "restore 1500"], _inner.Calls);
    }

    // Once the level is back nothing is owed: with fades off, a later start leaves it alone.
    [Fact]
    public async Task UnmuteAsync_ThenAStartWithFadesOff_LeavesTheLevelAlone()
    {
        var controller = Build(TimeSpan.Zero);
        await controller.MuteAsync(TimeSpan.Zero);
        await controller.UnmuteAsync(TimeSpan.Zero);
        _inner.Calls.Clear();

        await controller.StartAsync(null, shuffle: false);

        Assert.Equal(["start"], _inner.Calls);
    }

    [Fact]
    public async Task UnmuteAsync_ComesBackUpOverTheLengthAsked()
    {
        var controller = Build();
        await controller.MuteAsync(MuteFade);
        _inner.Calls.Clear();

        await controller.UnmuteAsync(TimeSpan.FromMilliseconds(900));

        Assert.Equal(["restore 900"], _inner.Calls);
    }

    // Only a mute that landed has a level to bring back.
    [Fact]
    public async Task UnmuteAsync_WhenNothingWasMuted_TouchesNothing()
    {
        await Build().UnmuteAsync(MuteFade);

        Assert.Empty(_inner.Calls);
    }

    // The host logs the throw, then stops and starts afresh; the stop still owes the level.
    [Fact]
    public async Task UnmuteAsync_TheLevelDoesNotComeBack_ThrowsAndTheStopStillPutsItBack()
    {
        var controller = Build();
        await controller.MuteAsync(MuteFade);
        _fader.Outcomes.Enqueue(FadeOutcome.Failed);

        await Assert.ThrowsAsync<KHostException>(() => controller.UnmuteAsync(MuteFade));

        _inner.Calls.Clear();
        await controller.StopAsync();

        Assert.Equal(["stop", "restore once quiet"], _inner.Calls);
    }

    // Already silent, so no second fade holds the stop up: stopped, then the level from before
    // the mute put back, never the 0 it reads now.
    [Fact]
    public async Task StopAsync_WhileMuted_StopsThenPutsTheLevelBack()
    {
        var controller = Build();
        await controller.MuteAsync(MuteFade);
        _inner.Calls.Clear();

        await controller.StopAsync();

        Assert.Equal(["stop", "restore once quiet"], _inner.Calls);
    }

    // Fades off would otherwise skip the restore and leave Spotify at nothing.
    [Fact]
    public async Task StopAsync_WhileMuted_WithFadesOff_StillPutsTheLevelBack()
    {
        var controller = Build(TimeSpan.Zero);
        await controller.MuteAsync(TimeSpan.Zero);
        _inner.Calls.Clear();

        await controller.StopAsync();

        Assert.Equal(["stop", "restore once quiet"], _inner.Calls);
    }

    // A level a stop could not put back is still owed, even with fades off.
    [Fact]
    public async Task StopAsync_WhileMuted_TheLevelDoesNotComeBack_TheNextStartPutsItBack()
    {
        var controller = Build(TimeSpan.Zero);
        await controller.MuteAsync(TimeSpan.Zero);
        _fader.Outcomes.Enqueue(FadeOutcome.Failed);
        await controller.StopAsync();
        _inner.Calls.Clear();

        await controller.StartAsync(null, shuffle: false);

        Assert.Equal(["start", "restore 0"], _inner.Calls);
    }

    // Once a start has put an owed level back, nothing is owed: with fades off the next stop
    // leaves the level alone again.
    [Fact]
    public async Task AStartThatPutTheOwedLevelBack_LeavesNothingOwed()
    {
        var controller = Build(TimeSpan.Zero);
        await controller.MuteAsync(TimeSpan.Zero);
        _fader.Outcomes.Enqueue(FadeOutcome.Failed);
        await controller.StopAsync();
        await controller.StartAsync(null, shuffle: false);
        _inner.Calls.Clear();

        await controller.StopAsync();

        Assert.Equal(["stop"], _inner.Calls);
    }

    // A relaunched Spotify has no audio to silence; the level it is given back once heard
    // settles what the mute owed, so a later stop whose fade fails restores nothing.
    [Fact]
    public async Task ALevelOwedBroughtBackOnceHeard_LeavesNothingOwed()
    {
        var controller = Build();
        _fader.Outcomes.Enqueue(FadeOutcome.Landed);          // the mute
        _fader.Outcomes.Enqueue(FadeOutcome.Failed);          // the stop's restore
        _fader.Outcomes.Enqueue(FadeOutcome.NothingToFade);   // the start's silence
        _fader.Outcomes.Enqueue(FadeOutcome.Landed);          // restored once heard
        _fader.Outcomes.Enqueue(FadeOutcome.Failed);          // the next stop's fade out
        await controller.MuteAsync(MuteFade);
        await controller.StopAsync();
        await controller.StartAsync(null, shuffle: false);
        _inner.Calls.Clear();

        await controller.StopAsync();

        Assert.Equal(["silence 1500", "stop"], _inner.Calls);
    }

    // The host never starts muted music, but a start would end the mute: the next stop fades.
    [Fact]
    public async Task StartAsync_WhileMuted_EndsTheMute()
    {
        var controller = Build();
        await controller.MuteAsync(MuteFade);
        await controller.StartAsync(null, shuffle: false);
        _inner.Calls.Clear();

        await controller.StopAsync();

        Assert.Equal(["silence 1500", "stop", "restore once quiet"], _inner.Calls);
    }

    [Fact]
    public async Task StopAsync_AfterAnUnmute_IsTheUsualFadedStop()
    {
        var controller = Build();
        await controller.MuteAsync(MuteFade);
        await controller.UnmuteAsync(MuteFade);
        _inner.Calls.Clear();

        await controller.StopAsync();

        Assert.Equal(["silence 1500", "stop", "restore once quiet"], _inner.Calls);
    }

    [Fact]
    public async Task StopAsync_AfterAStopWhileMuted_IsTheUsualFadedStop()
    {
        var controller = Build();
        await controller.MuteAsync(MuteFade);
        await controller.StopAsync();
        _inner.Calls.Clear();

        await controller.StopAsync();

        Assert.Equal(["silence 1500", "stop", "restore once quiet"], _inner.Calls);
    }

    // Stall recovery presses play; while muted that must not bring the music up over a singer.
    [Fact]
    public async Task ResumeAsync_WhileMuted_StaysSilent()
    {
        var controller = Build();
        await controller.MuteAsync(MuteFade);
        _inner.Calls.Clear();

        await controller.ResumeAsync();

        Assert.Equal(["resume"], _inner.Calls);
    }

    // Stall recovery's other press; a skip out of a fade out would otherwise come back up.
    [Fact]
    public async Task SkipAsync_WhileMuted_StaysSilent()
    {
        var controller = Build();
        await controller.MuteAsync(MuteFade);
        _inner.Calls.Clear();

        await controller.SkipAsync();

        Assert.Equal(["skip"], _inner.Calls);
    }

    // After the unmute the usual rules are back: a resume fades in again.
    [Fact]
    public async Task ResumeAsync_AfterAnUnmute_FadesInAgain()
    {
        var controller = Build();
        await controller.MuteAsync(MuteFade);
        await controller.UnmuteAsync(MuteFade);
        _inner.Calls.Clear();

        await controller.ResumeAsync();

        Assert.Equal(["silence 0", "resume", "restore 1500"], _inner.Calls);
    }

    // ── what passes straight through ───────────────────────────────────────────────────

    [Fact]
    public void TheBackendsOwnWatch_ReachesTheSubscriber()
    {
        var controller = Build();
        var raised = 0;
        controller.PlaybackChanged += (_, _) => raised++;

        _inner.RaisePlaybackChanged();

        Assert.Equal(1, raised);
    }

    // A KHost stopped mid-fade left Spotify low, and it may be playing on at that level.
    [Fact]
    public async Task StartingTheWatch_BringsBackAnyLevelOwed()
    {
        await Build().StartWatchingAsync();

        Assert.Equal(["restore once heard 1500"], _inner.Calls);
    }

    [Fact]
    public async Task StartingTheWatch_WithFadingOff_LeavesTheLevelAlone()
    {
        await Build(TimeSpan.Zero).StartWatchingAsync();

        Assert.Empty(_inner.Calls);
    }

    [Fact]
    public async Task StartingTheWatch_AFailedRestore_IsNotFlashed()
    {
        _fader.Outcome = FadeOutcome.Failed;

        await Build().StartWatchingAsync();

        _flash.DidNotReceiveWithAnyArgs().Show(default!, default);
    }

    [Fact]
    public async Task StartingTheWatch_ReachesTheBackend()
    {
        await Build().StartWatchingAsync();

        Assert.True(_inner.WatchStarted);
    }

    [Fact]
    public async Task State_ComesFromTheBackend()
    {
        _inner.State = new SpotifyState(SpotifyPlayback.Playing, "Blue Monday", "New Order");

        Assert.Equal("Blue Monday", (await Build().GetStateAsync())?.Title);
    }
}

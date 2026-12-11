using KHost.Abstractions.Exceptions;
using KHost.Abstractions.Models;
using KHost.Abstractions.Services;
using KHost.Plugins.Spotify;
using KHost.Plugins.Spotify.Control;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using System.Diagnostics;

namespace KHost.Plugins.Spotify.Tests;

public class SpotifyBreakMusicProviderTests
{
    private readonly FakeSpotifyController _controller = new() { PlaysWhenAsked = true };
    private readonly IPluginContext _context = Substitute.For<IPluginContext>();
    private readonly IFlashService _flash = Substitute.For<IFlashService>();
    private readonly ListLogger<SpotifyBreakMusicProvider> _log = new();

    /// <summary>Virtual time the provider has waited, so a test can move Spotify along with it.</summary>
    private TimeSpan _waited;
    private Action<TimeSpan>? _onWaited;

    private SpotifyBreakMusicProvider Build(SpotifySettings? settings = null)
        => Build(settings, fader: null);

    private readonly IBreakMusicSettings _breakMusic = Substitute.For<IBreakMusicSettings>();

    private readonly IOptionsMonitor<SpotifySettings> _monitor = Substitute.For<IOptionsMonitor<SpotifySettings>>();
    private Action<SpotifySettings, string?>? _settingsChanged;
    private readonly IDisposable _subscription = Substitute.For<IDisposable>();

    /// <summary>A host save: every later read answers with the new values.</summary>
    private void Save(SpotifySettings settings)
        => _monitor.CurrentValue.Returns(settings);

    private SpotifyBreakMusicProvider Build(SpotifySettings? settings, FakeSpotifyFader? fader, TimeProvider? time = null)
    {
        Save(settings ?? new SpotifySettings());
        _monitor.OnChange(Arg.Do<Action<SpotifySettings, string?>>(handler => _settingsChanged = handler)).Returns(_subscription);

        return new SpotifyBreakMusicProvider(
            _log, _context, _monitor, _controller, broker: null, _flash, fader, time,
            delay: (span, _) =>
            {
                _waited += span;
                _onWaited?.Invoke(_waited);
                return Task.CompletedTask;
            },
            breakMusic: _breakMusic);
    }

    // A property cannot go and ask, so it stays empty until a command has been through.
    [Fact]
    public void CurrentTrack_BeforeAnyCommand_IsNull()
        => Assert.Null(Build().CurrentTrack);

    [Fact]
    public async Task CurrentTrack_AfterStarting_NamesWhatSpotifyReports()
    {
        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Blue Monday", "New Order");

        var provider = Build();
        await provider.StartAsync();

        Assert.Equal("Blue Monday", provider.CurrentTrack!.Title);
        Assert.Equal("New Order", provider.CurrentTrack.Artist);
    }

    // The host put break music on themselves while waiting for a first singer. Starting again
    // must not send a command: on Windows that is one key, and it would stop the room's music.
    [Fact]
    public async Task StartAsync_SpotifyAlreadyPlaying_LeavesItAloneAndReportsSuccess()
    {
        _controller.State = new SpotifyState(SpotifyPlayback.Playing, "Blue Monday", "New Order");

        var provider = Build();

        Assert.True(await provider.StartAsync());
        Assert.DoesNotContain("start", _controller.Calls);
        Assert.Equal("Blue Monday", provider.CurrentTrack!.Title);
    }

    // Skipping is the one command that changes what is playing. Without reading back, the console
    // re-renders on the host's announcement and names the track that was just skipped past.
    [Fact]
    public async Task SkipAsync_Always_NamesTheTrackSkippedTo()
    {
        _controller.State = new SpotifyState(SpotifyPlayback.Playing, "Just like Heaven", "The Cure");

        var provider = Build();
        await provider.StartAsync();

        _controller.State = new SpotifyState(SpotifyPlayback.Playing, "Walk Like an Egyptian", "The Bangles");
        await provider.SkipAsync();

        Assert.Equal("Walk Like an Egyptian", provider.CurrentTrack!.Title);
        Assert.Equal("The Bangles", provider.CurrentTrack.Artist);
    }

    // A media key is asked for and answered later: the transport keeps reporting the old track for
    // a moment after the skip lands. Taking the first read would name the track skipped past.
    [Fact]
    public async Task SkipAsync_TransportStillReportsTheOldTrack_WaitsForItToTurnOver()
    {
        var old = new SpotifyState(SpotifyPlayback.Playing, "Just like Heaven", "The Cure");
        _controller.State = old;

        var provider = Build();
        await provider.StartAsync();

        // Two more reads of the old track before it turns over.
        _controller.QueuedStates.Enqueue(old);
        _controller.QueuedStates.Enqueue(old);
        _controller.State = new SpotifyState(SpotifyPlayback.Playing, "Walk Like an Egyptian", "The Bangles");

        await provider.SkipAsync();

        Assert.Equal("Walk Like an Egyptian", provider.CurrentTrack!.Title);
    }

    // A skip Spotify refuses never turns the track over, and the console cannot be held waiting
    // for one that is not coming.
    [Fact]
    public async Task SkipAsync_TrackNeverTurnsOver_GivesUpAndKeepsWhatIsPlaying()
    {
        var same = new SpotifyState(SpotifyPlayback.Playing, "Just like Heaven", "The Cure");
        _controller.State = same;

        var provider = Build();
        await provider.StartAsync();
        await provider.SkipAsync();

        Assert.Equal("Just like Heaven", provider.CurrentTrack!.Title);
    }

    [Fact]
    public async Task StartAsync_SpotifyPaused_StartsItAsBefore()
    {
        _controller.State = new SpotifyState(SpotifyPlayback.Paused);

        await Build().StartAsync();

        Assert.Contains("start", _controller.Calls);
    }

    // A backend that cannot see must not be treated as "already playing", or break music never
    // starts at all on that platform.
    [Fact]
    public async Task StartAsync_StateUnreadable_StartsItAnyway()
    {
        _controller.State = null;

        await Build().StartAsync();

        Assert.Contains("start", _controller.Calls);
    }

    [Fact]
    public async Task StartAsync_SpotifyCouldNotBeReached_ThrowsKHostException()
    {
        _controller.CanStart = false;

        var ex = await Assert.ThrowsAsync<KHostException>(() => Build().StartAsync());

        Assert.Equal(
            "Spotify couldn't be started. Check that Spotify is installed and reachable, then try again.",
            ex.WhatHappened);
        Assert.Equal("KH-SPOTIFY-START-FAILED", ex.ReferenceCode);
    }

    // A host pressing play twice while Spotify is still unreachable should hear the reason twice —
    // it is a reply to their own action, not a one-time notice.
    [Fact]
    public async Task StartAsync_SpotifyCouldNotBeReached_EachCallThrows()
    {
        _controller.CanStart = false;

        var provider = Build();

        await Assert.ThrowsAsync<KHostException>(() => provider.StartAsync());
        await Assert.ThrowsAsync<KHostException>(() => provider.StartAsync());
    }

    [Fact]
    public async Task StartAsync_SpotifyCouldNotBeReached_DoesNotFlash()
    {
        _controller.CanStart = false;

        var provider = Build();

        await Assert.ThrowsAsync<KHostException>(() => provider.StartAsync());

        _flash.DidNotReceiveWithAnyArgs().Show(default!, default);
    }

    [Fact]
    public async Task StartAsync_SpotifyStarted_IsTrue()
        => Assert.True(await Build().StartAsync());

    [Fact]
    public async Task StartAsync_APlaylistLinkIsConfigured_PlaysThatContext()
    {
        var provider = Build(new SpotifySettings
        {
            PlaylistUri = "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M?si=abc",
        });

        await provider.StartAsync();

        Assert.Equal("spotify:playlist:37i9dQZF1DXcBWIGoYBM5M", _controller.StartedContextUri);
    }

    [Fact]
    public async Task StartAsync_NoPlaylistConfigured_ResumesWhateverSpotifyHasLoaded()
    {
        await Build().StartAsync();

        Assert.Null(_controller.StartedContextUri);
    }

    [Fact]
    public async Task StartAsync_ShuffleIsOff_DoesNotShuffle()
    {
        await Build(new SpotifySettings { Shuffle = false }).StartAsync();

        Assert.False(_controller.StartedWithShuffle);
    }

    [Fact]
    public async Task StartAsync_APlaylistThatIsNotAPlayableContext_FallsBackToResuming()
    {
        var provider = Build(new SpotifySettings { PlaylistUri = "https://example.com/nope" });

        await provider.StartAsync();

        Assert.Null(_controller.StartedContextUri);
    }

    [Fact]
    public void Constructor_APlaylistThatIsNotAPlayableContext_TellsTheHost()
    {
        Build(new SpotifySettings { PlaylistUri = "https://example.com/nope" });

        _context.Received(1).AddWarning(Arg.Is<string>(message => message.Contains("https://example.com/nope")));
    }

    [Fact]
    public void Constructor_APlaylistThatPlays_SaysNothingAboutIt()
    {
        Build(new SpotifySettings { PlaylistUri = "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M" });

        _context.DidNotReceive().AddWarning(Arg.Any<string>());
    }

    // The host flashes every warning, even while another provider is selected, and a backend's
    // standing limitation is nothing a host can act on.
    [Fact]
    public void Constructor_TheBackendCannotDoEverything_LogsItWithoutWarningTheHost()
    {
        _controller.Limitation = "The media keys reach whichever app owns media focus.";

        Build();

        _context.DidNotReceive().AddWarning(Arg.Any<string>());
        Assert.Contains(_log.Entries, entry => entry.Message.Contains("The media keys reach whichever app owns media focus."));
    }

    // Seen live on Windows: Spotify takes play from its session, its media key and its own button,
    // shows "can't play this right now", and sits paused at 0:00.
    [Fact]
    public async Task StartAsync_SpotifyAcceptsPlayButStaysPaused_ThrowsSoTheConsoleDoesNotShowPlaying()
    {
        _controller.PlaysWhenAsked = false;
        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Goth", "Lebanon Hanover", 0, 207000);

        var ex = await Assert.ThrowsAsync<KHostException>(() => Build().StartAsync());

        Assert.Equal("KH-SPOTIFY-NOT-PLAYING", ex.ReferenceCode);
        Assert.Equal("Spotify was asked to play but stayed paused.", ex.WhatHappened);
    }

    // The refusal reads Playing for about half a second before Paused; a read inside that flicker
    // would report success over silence.
    [Fact]
    public async Task StartAsync_SpotifyFlickersToPlayingThenPauses_ThrowsAnyway()
    {
        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Goth");
        _onWaited = waited =>
        {
            if (waited >= TimeSpan.FromMilliseconds(600))
                _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Goth");
        };

        await Assert.ThrowsAsync<KHostException>(() => Build().StartAsync());
    }

    [Fact]
    public async Task StartAsync_SpotifyTakesAFewSecondsToPlay_WaitsForItAndSucceeds()
    {
        _controller.PlaysWhenAsked = false;
        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Goth");
        _onWaited = waited =>
        {
            if (waited >= TimeSpan.FromSeconds(3))
                _controller.State = new SpotifyState(SpotifyPlayback.Playing, "Goth");
        };

        Assert.True(await Build().StartAsync());
        Assert.Equal(TimeSpan.FromSeconds(3), _waited);
    }

    // Seen live on Windows with a fresh install: Spotify has never played anything, and no playlist
    // is set, so there is nothing for play to start and "press play in Spotify" would not help.
    [Fact]
    public async Task StartAsync_NothingLoadedAndNoPlaylist_SaysThereIsNothingToPlay()
    {
        _controller.PlaysWhenAsked = false;
        _controller.State = new SpotifyState(SpotifyPlayback.Paused, null);

        var ex = await Assert.ThrowsAsync<KHostException>(() => Build().StartAsync());

        Assert.Equal("KH-SPOTIFY-NOTHING-LOADED", ex.ReferenceCode);
    }

    // With a playlist set, an empty Spotify that stays paused is the playlist failing to play.
    [Fact]
    public async Task StartAsync_NothingLoadedButAPlaylistIsSet_SaysItStayedPaused()
    {
        _controller.PlaysWhenAsked = false;
        _controller.State = new SpotifyState(SpotifyPlayback.Paused, null);

        var ex = await Assert.ThrowsAsync<KHostException>(
            () => Build(new SpotifySettings { PlaylistUri = "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M" }).StartAsync());

        Assert.Equal("KH-SPOTIFY-NOT-PLAYING", ex.ReferenceCode);
    }

    // Spotify that never plays must not hold the console past the limit.
    [Fact]
    public async Task StartAsync_SpotifyNeverPlays_GivesUpAtTheLimit()
    {
        _controller.PlaysWhenAsked = false;
        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Goth");

        await Assert.ThrowsAsync<KHostException>(() => Build().StartAsync());

        Assert.Equal(SpotifyBreakMusicProvider.PlayConfirmLimit, _waited);
    }

    // The host's Play button resumes whenever break music reads as paused, which is the second
    // press in the smoke test that also left the console silent.
    [Fact]
    public async Task ResumeAsync_SpotifyStaysPaused_Throws()
    {
        _controller.PlaysWhenAsked = false;
        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Goth", "Lebanon Hanover");

        var ex = await Assert.ThrowsAsync<KHostException>(() => Build().ResumeAsync());

        Assert.Equal("KH-SPOTIFY-NOT-PLAYING", ex.ReferenceCode);
    }

    [Fact]
    public async Task PauseAsync_PausesSpotify()
    {
        await Build().PauseAsync();

        Assert.Equal(["pause"], _controller.Calls);
    }

    [Fact]
    public async Task ResumeAsync_SpotifyPausedOnATrack_ResumesSpotify()
    {
        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Blue Monday", "New Order");

        await Build().ResumeAsync();

        Assert.Equal(["state", "resume", "state"], _controller.Calls);
    }

    // A freshly launched Spotify reports paused with no track, and accepts a resume that plays
    // nothing; the host's Play button resumes whenever break music reads as paused.
    [Fact]
    public async Task ResumeAsync_SpotifyHasNothingLoaded_StartsTheConfiguredPlaylist()
    {
        _controller.State = new SpotifyState(SpotifyPlayback.Paused);

        var provider = Build(new SpotifySettings { PlaylistUri = "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M" });
        await provider.ResumeAsync();

        Assert.Contains("start", _controller.Calls);
        Assert.DoesNotContain("resume", _controller.Calls);
        Assert.Equal("spotify:playlist:37i9dQZF1DXcBWIGoYBM5M", _controller.StartedContextUri);
    }

    [Fact]
    public async Task ResumeAsync_StateUnreadable_ResumesSpotify()
    {
        _controller.State = null;

        await Build().ResumeAsync();

        Assert.Equal(["state", "resume", "state"], _controller.Calls);
    }

    // Reads bracket the skip: one for what it is leaving, one for what it landed on. The point of
    // asserting the whole list is that nothing else, no play, pause or stop, goes with it.
    [Fact]
    public async Task SkipAsync_SkipsToTheNextTrackAndReadsBackWhatItLandedOn()
    {
        await Build().SkipAsync();

        Assert.Equal(["state", "skip", "state"], _controller.Calls);
    }

    // Spotify moves on by itself as tracks end, so the console's own idea of what is playing may
    // already be behind. Settling against it would stop on the track the skip was leaving.
    [Fact]
    public async Task SkipAsync_ConsoleIsBehindWhatSpotifyMovedToAlone_StillNamesWhatItSkippedTo()
    {
        _controller.State = new SpotifyState(SpotifyPlayback.Playing, "Call Me", "Blondie");

        var provider = Build();
        await provider.StartAsync();

        // Spotify moved on with nothing asked of it; the console still shows Call Me.
        _controller.State = new SpotifyState(SpotifyPlayback.Playing, "How Soon Is Now?", "The Smiths");
        _controller.QueuedStates.Enqueue(_controller.State);          // the pre-skip read
        _controller.QueuedStates.Enqueue(_controller.State);          // still turning over
        _controller.State = new SpotifyState(SpotifyPlayback.Playing, "Manic Monday", "The Bangles");

        await provider.SkipAsync();

        Assert.Equal("Manic Monday", provider.CurrentTrack!.Title);
    }

    /// <summary>Spotify's level is the host's own setting, in an app they can see. KHost pushes
    /// the venue volume everywhere it can, and this one has to decline rather than move a slider,
    /// faded or otherwise.</summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(0.35f)]
    [InlineData(1f)]
    public async Task SetVolumeAsync_AnyLevel_LeavesSpotifyAlone(float volume)
    {
        var provider = Build(settings: null, new FakeSpotifyFader(_controller.Calls));
        _controller.Calls.Clear();

        await provider.SetVolumeAsync(volume);

        Assert.Empty(_controller.Calls);
    }

    // The fade is KHost's App Setting; its StopAsync hint would hold the singer at the microphone.
    [Fact]
    public async Task StopAsync_AFadeAsked_FadesOverThePluginsOwnLengthAndPutsTheLevelBack()
    {
        _breakMusic.FadeDuration.Returns(TimeSpan.FromMilliseconds(1200));
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls));
        _controller.Calls.Clear();

        await provider.StopAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(["silence 1200", "stop", "restore once quiet"], _controller.Calls);
    }

    // The host edits the length while it runs; the provider must not have kept the value it was built with.
    [Fact]
    public async Task AFadeLengthChangedAfterBuilding_IsUsedByTheNextStop()
    {
        _breakMusic.FadeDuration.Returns(TimeSpan.FromMilliseconds(1200));
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls));

        _breakMusic.FadeDuration.Returns(TimeSpan.FromMilliseconds(700));
        _controller.Calls.Clear();
        await provider.StopAsync();

        Assert.Equal(["silence 700", "stop", "restore once quiet"], _controller.Calls);
    }

    [Fact]
    public async Task AFadeOfZero_NeverTouchesSpotifysLevel()
    {
        _breakMusic.FadeDuration.Returns(TimeSpan.Zero);
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls));

        await provider.StartAsync();
        await provider.PauseAsync();
        await provider.StopAsync();

        Assert.DoesNotContain(_controller.Calls, call => call.StartsWith("silence") || call.StartsWith("restore"));
    }

    [Fact]
    public async Task AStallSpotifyReports_IsNudgedWhenTheVenueAsksForIt()
    {
        var time = new FakeTimeProvider();
        Build(new SpotifySettings(), fader: null, time);

        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Free Fallin'", "Tom Petty", 179000, 180000);
        _controller.RaisePlaybackChanged();

        Assert.Contains("resume", _controller.Calls);
    }

    [Fact]
    public void AStallSpotifyReports_IsLeftAloneWhenTheVenueTurnedRecoveryOff()
    {
        Build(new SpotifySettings { RecoverStalledPlayback = false }, fader: null, new FakeTimeProvider());

        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Free Fallin'", "Tom Petty", 179000, 180000);
        _controller.RaisePlaybackChanged();

        Assert.DoesNotContain("resume", _controller.Calls);
    }

[Fact]
    public async Task StartAsync_ThePlaylistWasSavedAfterConstruction_PlaysTheNewOne()
    {
        var provider = Build(new SpotifySettings { PlaylistUri = "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M" });

        Save(new SpotifySettings { PlaylistUri = "spotify:album:4aawyAB9vmqN3uQ7FjRGTy" });
        await provider.StartAsync();

        Assert.Equal("spotify:album:4aawyAB9vmqN3uQ7FjRGTy", _controller.StartedContextUri);
    }

    [Fact]
    public async Task StartAsync_ShuffleWasSavedAfterConstruction_UsesTheNewValue()
    {
        var provider = Build(new SpotifySettings { Shuffle = true });

        Save(new SpotifySettings { Shuffle = false });
        await provider.StartAsync();

        Assert.False(_controller.StartedWithShuffle);
    }

    [Fact]
    public void AStall_RecoveryWasTurnedOnAfterConstruction_IsNudged()
    {
        Build(new SpotifySettings { RecoverStalledPlayback = false }, fader: null, new FakeTimeProvider());
        Save(new SpotifySettings { RecoverStalledPlayback = true });

        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Free Fallin'", "Tom Petty", 179000, 180000);
        _controller.RaisePlaybackChanged();

        Assert.Contains("resume", _controller.Calls);
    }

    [Fact]
    public void AStall_RecoveryWasTurnedOffAfterConstruction_IsLeftAlone()
    {
        Build(new SpotifySettings { RecoverStalledPlayback = true }, fader: null, new FakeTimeProvider());
        Save(new SpotifySettings { RecoverStalledPlayback = false });

        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Free Fallin'", "Tom Petty", 179000, 180000);
        _controller.RaisePlaybackChanged();

        Assert.DoesNotContain("resume", _controller.Calls);
    }

    [Fact]
    public void ASaveNamingAnUnplayablePlaylist_WarnsTheHost()
    {
        Build();
        Save(new SpotifySettings { PlaylistUri = "https://example.com/nope" });

        _settingsChanged!(_monitor.CurrentValue, null);

        _context.Received(1).AddWarning(Arg.Is<string>(message => message.Contains("https://example.com/nope")));
    }

    [Fact]
    public void ASaveThatLeavesTheSameBadPlaylist_DoesNotWarnAgain()
    {
        Build(new SpotifySettings { PlaylistUri = "https://example.com/nope" });

        _settingsChanged!(_monitor.CurrentValue, null);
        _settingsChanged!(_monitor.CurrentValue, null);

        _context.Received(1).AddWarning(Arg.Any<string>());
    }

    [Fact]
    public void ASaveThatFixesThenBreaksThePlaylist_WarnsAgain()
    {
        Build(new SpotifySettings { PlaylistUri = "https://example.com/nope" });

        Save(new SpotifySettings { PlaylistUri = "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M" });
        _settingsChanged!(_monitor.CurrentValue, null);
        Save(new SpotifySettings { PlaylistUri = "https://example.com/nope" });
        _settingsChanged!(_monitor.CurrentValue, null);

        _context.Received(2).AddWarning(Arg.Any<string>());
    }

    [Fact]
    public void SpotifyPlugin_NamesSpotifySettingsAsItsSettingsClass()
        => Assert.True(typeof(IPlugin<SpotifySettings>).IsAssignableFrom(typeof(SpotifyPlugin)));

    [Fact]
    public void Dispose_StopsListeningForSaves()
    {
        Build().Dispose();

        _subscription.Received(1).Dispose();
    }

    // ── keeping it playing, silent, through a song ─────────────────────────────────────

    [Fact]
    public async Task MuteAsync_WithAFader_GoesSilentOverTheLengthAskedAndKeepsPlaying()
    {
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls));
        _controller.Calls.Clear();

        Assert.True(await provider.MuteAsync(TimeSpan.FromMilliseconds(800)));

        Assert.Equal(["silence 800"], _controller.Calls);
    }

    // Linux, and any OS with no backend: the host stops it for the song instead.
    [Fact]
    public async Task MuteAsync_WhereSpotifysLevelCannotBeReached_SaysNo()
    {
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls) { IsAvailable = false });

        Assert.False(await provider.MuteAsync(TimeSpan.FromMilliseconds(800)));
        Assert.DoesNotContain(_controller.Calls, call => call.StartsWith("silence") || call is "stop" or "pause");
    }

    [Fact]
    public async Task MuteAsync_WithNoFaderAtAll_SaysNo()
        => Assert.False(await Build().MuteAsync(TimeSpan.FromMilliseconds(800)));

    [Fact]
    public async Task UnmuteAsync_ComesBackUpOverTheLengthAsked()
    {
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls));
        await provider.MuteAsync(TimeSpan.FromMilliseconds(800));
        _controller.Calls.Clear();

        await provider.UnmuteAsync(TimeSpan.FromMilliseconds(900));

        Assert.Equal(["restore 900"], _controller.Calls);
    }

    // The truth: it is playing, just not heard.
    [Fact]
    public async Task ReadPlaybackAsync_WhileMuted_SaysPlaying()
    {
        _controller.State = new SpotifyState(SpotifyPlayback.Playing, "Blue Monday", "New Order");
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls));
        await provider.MuteAsync(TimeSpan.FromMilliseconds(800));

        Assert.Equal(BreakMusicPlayback.Playing, await provider.ReadPlaybackAsync());
    }

    [Fact]
    public async Task StopAsync_WhileMuted_StopsAndPutsTheLevelBack()
    {
        _breakMusic.FadeDuration.Returns(TimeSpan.Zero);
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls));
        await provider.MuteAsync(TimeSpan.FromMilliseconds(800));
        _controller.Calls.Clear();

        await provider.StopAsync(TimeSpan.FromMilliseconds(800));

        Assert.Equal(["stop", "restore once quiet"], _controller.Calls);
    }

    // A stall during a song is nudged back into playing, and stays silent.
    [Fact]
    public async Task AStallWhileMuted_IsNudgedAndStaysSilent()
    {
        _breakMusic.FadeDuration.Returns(TimeSpan.FromMilliseconds(1500));
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls), new FakeTimeProvider());
        await provider.MuteAsync(TimeSpan.FromMilliseconds(800));
        _controller.Calls.Clear();

        _controller.State = new SpotifyState(SpotifyPlayback.Paused, "Free Fallin'", "Tom Petty", 179000, 180000);
        _controller.RaisePlaybackChanged();

        Assert.Contains("resume", _controller.Calls);
        Assert.DoesNotContain(_controller.Calls, call => call.StartsWith("restore") || call.StartsWith("silence"));
    }

    // The host stops muted music when it closes; if it never did, the level still goes back.
    [Fact]
    public async Task Dispose_WhileMuted_StopsAndPutsTheLevelBack()
    {
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls));
        await provider.MuteAsync(TimeSpan.FromMilliseconds(800));
        _controller.Calls.Clear();

        provider.Dispose();

        Assert.Equal(["stop", "restore once quiet"], _controller.Calls);
    }

    [Fact]
    public void Dispose_NotMuted_LeavesSpotifyAlone()
    {
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls));
        _controller.Calls.Clear();

        provider.Dispose();

        Assert.Empty(_controller.Calls);
    }

    [Fact]
    public async Task Dispose_AfterTheMusicCameBackUp_LeavesSpotifyAlone()
    {
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls));
        await provider.MuteAsync(TimeSpan.FromMilliseconds(800));
        await provider.UnmuteAsync(TimeSpan.FromMilliseconds(800));
        _controller.Calls.Clear();

        provider.Dispose();

        Assert.Empty(_controller.Calls);
    }

    [Fact]
    public async Task Dispose_AfterAStopWhileMuted_LeavesSpotifyAlone()
    {
        var provider = Build(new SpotifySettings(), new FakeSpotifyFader(_controller.Calls));
        await provider.MuteAsync(TimeSpan.FromMilliseconds(800));
        await provider.StopAsync();
        _controller.Calls.Clear();

        provider.Dispose();

        Assert.Empty(_controller.Calls);
    }

    // Best effort: a Spotify that will not answer must not hold KHost's shutdown.
    [Fact]
    public async Task Dispose_WhileMuted_AStopThatThrows_IsLoggedNotThrown()
    {
        var fader = new FakeSpotifyFader(_controller.Calls);
        var provider = Build(new SpotifySettings(), fader);
        await provider.MuteAsync(TimeSpan.FromMilliseconds(800));
        fader.Throws = new InvalidOperationException("Spotify went away");

        provider.Dispose();

        Assert.Contains(_log.Entries, entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    [Fact]
    public async Task StopAsync_NoFadeAsked_Stops()
    {
        await Build().StopAsync();

        Assert.Equal(["stop"], _controller.Calls);
    }

    [Fact]
    public async Task StopAsync_AFadeAsked_DoesNotBlockForTheFadeDuration()
    {
        var started = Stopwatch.GetTimestamp();

        await Build().StopAsync(TimeSpan.FromSeconds(5));

        Assert.True(
            Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(500),
            "stopping waited out the fade it was asked for");
    }
}

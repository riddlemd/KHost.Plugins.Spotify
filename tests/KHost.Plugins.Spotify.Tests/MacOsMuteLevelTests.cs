using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using KHost.Abstractions.Services;
using KHost.Plugins.Spotify.Control;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace KHost.Plugins.Spotify.Tests;

/// <summary>The whole stack (provider, stall recovery, fading, the macOS fader) over a stand-in
/// Spotify that only has a level: each fade script is read for its target and range check, and
/// answered the way osascript would. What is asserted is the number the room is left at.</summary>
[SupportedOSPlatform("macos")]
public sealed partial class MacOsMuteLevelTests
{
    private static readonly TimeSpan Fade = TimeSpan.FromMilliseconds(800);

    private readonly FakeSpotifyController _backend = new() { PlaysWhenAsked = true };
    private readonly IBreakMusicSettings _breakMusic = Substitute.For<IBreakMusicSettings>();
    private readonly FakePendingFadeLevels _pending = new();
    private readonly List<string> _scripts = [];

    /// <summary>Spotify's own <c>sound volume</c>, 0 to 100.</summary>
    private int _level = 64;

    /// <summary>Holds the next fade script until released, to stand a fade in flight.</summary>
    private TaskCompletionSource? _hold;

    public MacOsMuteLevelTests()
        => _backend.State = new SpotifyState(SpotifyPlayback.Playing, "Blue Monday", "New Order", 60000, 180000);

    private SpotifyBreakMusicProvider Build(TimeSpan appFade)
    {
        _breakMusic.FadeDuration.Returns(appFade);

        var settings = Substitute.For<IOptionsMonitor<SpotifySettings>>();
        settings.CurrentValue.Returns(new SpotifySettings());

        var fader = new MacOsSpotifyFader(NullLogger.Instance, RunAsync, _pending);

        return new SpotifyBreakMusicProvider(
            new ListLogger<SpotifyBreakMusicProvider>(), Substitute.For<IPluginContext>(), settings, _backend,
            fader: fader, time: new FakeTimeProvider(), delay: (_, _) => Task.CompletedTask, breakMusic: _breakMusic);
    }

    private async Task<ProcessResult> RunAsync(string file, IEnumerable<string> arguments, CancellationToken token)
    {
        var script = arguments.Last();
        _scripts.Add(script);

        if (_hold is { } hold)
        {
            _hold = null;
            await hold.Task.WaitAsync(token);
        }

        var start = _level;

        if (RangeCheck().Match(script) is { Success: true } range
            && (start < int.Parse(range.Groups[1].Value) || start > int.Parse(range.Groups[2].Value)))
        {
            return new ProcessResult(0, $"{start}\t{start}", "");
        }

        _level = int.Parse(Target().Match(script).Groups[1].Value);

        return new ProcessResult(0, $"{start}\t{_level}", "");
    }

    [GeneratedRegex(@"if startLevel < (\d+) or startLevel > (\d+) then return")]
    private static partial Regex RangeCheck();

    [GeneratedRegex(@"set gap to \(sound volume\) - (\d+)")]
    private static partial Regex Target();

    [Fact]
    public async Task MuteThenUnmute_ComesBackToTheLevelTheRoomHad()
    {
        var provider = Build(TimeSpan.FromMilliseconds(1500));

        Assert.True(await provider.MuteAsync(Fade));
        Assert.Equal(0, _level);

        await provider.UnmuteAsync(Fade);
        Assert.Equal(64, _level);
    }

    // Spotify reads 0 now; the level put back is the one from before the mute.
    [Theory]
    [InlineData(0)]
    [InlineData(1500)]
    public async Task StopWhileMuted_PutsBackTheLevelFromBeforeTheMute(int appFadeMs)
    {
        var provider = Build(TimeSpan.FromMilliseconds(appFadeMs));
        await provider.MuteAsync(Fade);

        await provider.StopAsync(TimeSpan.FromMilliseconds(appFadeMs));

        Assert.Equal(64, _level);
        Assert.Contains("stop", _backend.Calls);
    }

    [Fact]
    public async Task DisposeWhileMuted_PutsBackTheLevelFromBeforeTheMute()
    {
        var provider = Build(TimeSpan.Zero);
        await provider.MuteAsync(Fade);

        provider.Dispose();

        Assert.Equal(64, _level);
    }

    // A KHost killed while muted leaves the record behind, so the next one restores it.
    [Fact]
    public async Task Mute_SavesTheLevelOwedAgainstACrash()
    {
        var provider = Build(TimeSpan.Zero);

        await provider.MuteAsync(Fade);

        Assert.Equal(0.64, _pending.Levels[MacOsSpotifyFader.LevelKey]);
    }

    // The host turned Spotify up while it sat muted: theirs is kept, not the old level.
    [Fact]
    public async Task AHostWhoMovedTheSliderWhileMuted_IsKeptOnUnmute()
    {
        var provider = Build(TimeSpan.Zero);
        await provider.MuteAsync(Fade);

        _level = 80;
        await provider.UnmuteAsync(Fade);

        Assert.Equal(80, _level);
    }

    // A stall nudge arriving while the mute's own fade is still running must not bring the
    // music back up over the singer once the fade lands.
    [Fact]
    public async Task AStallNudgeDuringTheMutesFade_LeavesTheRoomSilent()
    {
        var provider = Build(TimeSpan.FromMilliseconds(1500));
        var hold = _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var mute = provider.MuteAsync(Fade);

        _backend.State = new SpotifyState(SpotifyPlayback.Paused, "Blue Monday", "New Order", 179000, 180000);
        _backend.RaisePlaybackChanged();

        for (var i = 0; i < 200 && !_backend.Calls.Contains("resume"); i++)
            await Task.Delay(10);

        hold.SetResult();

        Assert.True(await mute);
        Assert.Contains("resume", _backend.Calls);
        Assert.Equal(0, _level);
        Assert.Single(_scripts);
    }

    // Once muted, a track that ends and the next that starts stay where the mute left them.
    [Fact]
    public async Task ATrackChangeWhileMuted_StaysSilent()
    {
        var provider = Build(TimeSpan.FromMilliseconds(1500));
        await provider.MuteAsync(Fade);

        _backend.State = new SpotifyState(SpotifyPlayback.Playing, "Temptation", "New Order", 0, 200000);
        _backend.RaisePlaybackChanged();
        await Task.Delay(50);

        Assert.Equal(0, _level);
        Assert.Single(_scripts);
    }
}

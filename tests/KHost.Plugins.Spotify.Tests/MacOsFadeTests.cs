using System.Globalization;
using System.Runtime.Versioning;
using KHost.Plugins.Spotify.Control;
using Microsoft.Extensions.Logging.Abstractions;

namespace KHost.Plugins.Spotify.Tests;

public class MacOsFadeScriptTests
{
    /// <summary>An unguarded <c>tell application "Spotify"</c> launches it, so a fade asked of a
    /// closed Spotify would open it in order to make it quiet.</summary>
    [Fact]
    public void Fade_ChecksSpotifyIsRunningBeforeTellingIt()
    {
        var script = MacOsScripts.Fade(64, TimeSpan.FromSeconds(1.5), (0, 0));

        Assert.Contains("if application \"Spotify\" is running then", script);
        Assert.True(
            script.IndexOf("is running", StringComparison.Ordinal) < script.IndexOf("tell application", StringComparison.Ordinal),
            $"the guard has to come first:\n{script}");
    }

    // One process for the whole ramp, timed by the clock: AppleScript's delay overshoots by 50 to
    // 100 ms whatever it is asked for, so 30 counted steps made a 1.5 s fade take 3.8 s on Spotify.
    [Fact]
    public void Fade_WithALength_RampsByTheClockInsideTheScript()
    {
        var script = MacOsScripts.Fade(0, TimeSpan.FromSeconds(1.5));

        Assert.StartsWith("use framework \"Foundation\"\nuse scripting additions\n", script);
        Assert.Contains("set rampGone to ((current application's NSDate's timeIntervalSinceReferenceDate()) as real) - rampStart", script);
        Assert.Contains("if rampGone >= 1.5 then exit repeat", script);
        Assert.Contains("* rampGone / 1.5", script);
        Assert.Contains($"delay {MacOsScripts.FadeTick}", script);
    }

    // Foundation costs every run about 0.2 s, which the state reads every few seconds should not pay.
    [Fact]
    public void Fade_WithNoLength_WritesOnlyTheFinalLevel()
    {
        var script = MacOsScripts.Fade(0, TimeSpan.Zero);

        Assert.DoesNotContain("rampGone", script);
        Assert.DoesNotContain("delay", script);
        Assert.DoesNotContain("use framework", script);
        Assert.DoesNotContain("use framework", MacOsScripts.State());
    }

    /// <summary>The real clock: a fade asked for 1 s must take about 1 s. Runs without Spotify: the
    /// ramp is lifted out of its guard and pointed at a variable instead of Spotify's level. Timed
    /// inside the script, so osascript's start-up (several tenths of a second when the machine is
    /// busy) is not counted against the fade.</summary>
    [Fact]
    public async Task Fade_Ramp_TakesAboutAsLongAsAsked()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var fade = MacOsScripts.Fade(0, TimeSpan.FromSeconds(1));
        var start = fade.IndexOf("set rampStart", StringComparison.Ordinal);
        var end = fade.IndexOf("end repeat", start, StringComparison.Ordinal) + "end repeat".Length;
        var ramp = string.Join("\n", fade[start..end].Split('\n').Select(line => line.Trim()))
            .Replace("set sound volume to", "set fakeLevel to", StringComparison.Ordinal);
        const string clock = "((current application's NSDate's timeIntervalSinceReferenceDate()) as real)";
        var script = "use framework \"Foundation\"\nuse scripting additions\nset startLevel to 40\nset fakeLevel to 40\n"
            + $"set testStart to {clock}\n" + ramp + "\n"
            + $"return (fakeLevel as text) & tab & ((round ((({clock}) - testStart) * 1000)) as text)";

        var result = await ProcessRunner.RunAsync("osascript", ["-e", script]);

        Assert.True(result.Succeeded, result.StandardError);
        var parts = result.StandardOutput.Trim().Split('\t');
        Assert.InRange(int.Parse(parts[0], CultureInfo.InvariantCulture), 0, 3);
        Assert.InRange(int.Parse(parts[1], CultureInfo.InvariantCulture), 950, 1300);
    }

    // AppleScript reads "0,05" as a list of two numbers, which a German Mac would hand it.
    [Fact]
    public void Fade_UnderACommaDecimalCulture_StillWritesAPointInTheDelay()
    {
        var before = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            var script = MacOsScripts.Fade(0, TimeSpan.FromSeconds(1.5));

            Assert.Contains("if rampGone >= 1.5 then exit repeat", script);
            Assert.Contains("delay 0.02", script);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    // Spotify usually reads a write back one lower, so above the target is tried first.
    [Fact]
    public void Fade_TriesTheNeighbourAboveTheTargetFirst()
        => Assert.Contains("set candidates to {51, 50, 49}", MacOsScripts.Fade(50, TimeSpan.Zero));

    [Theory]
    [InlineData(50, new[] { 51, 50, 49 })]
    [InlineData(100, new[] { 100, 99 })]
    [InlineData(1, new[] { 2, 1, 0 })]
    public void FinalCandidates_AreTheTargetsNeighboursWithinRange(int target, int[] expected)
        => Assert.Equal(expected, MacOsScripts.FinalCandidates(target));

    // A 1 that reads back as 0 is still a sound.
    [Fact]
    public void FinalCandidates_ForSilence_AreOnlyZero()
        => Assert.Equal([0], MacOsScripts.FinalCandidates(0));

    // Restoring a level the host has since changed would move their slider.
    [Fact]
    public void Fade_ARestore_LeavesALevelThisEndDidNotWriteAlone()
    {
        var script = MacOsScripts.Fade(64, TimeSpan.Zero, (0, 3));

        Assert.Contains("if startLevel < 0 or startLevel > 3 then return", script);
        Assert.True(
            script.IndexOf("if startLevel <", StringComparison.Ordinal) < script.IndexOf("set sound volume", StringComparison.Ordinal),
            $"the check has to come before any write:\n{script}");
    }

    [Fact]
    public void Fade_ASilence_RampsFromWhereverTheRoomIs()
        => Assert.DoesNotContain("if startLevel <", MacOsScripts.Fade(0, TimeSpan.Zero));

    [Fact]
    public void ParseFade_ReadsTheStartAndFinalLevels()
        => Assert.Equal((64, 0), MacOsScripts.ParseFade("64\t0\n"));

    [Theory]
    [InlineData("notrunning\n")]
    [InlineData("ok\n")]
    [InlineData("64\n")]
    [InlineData("high\tlow")]
    public void ParseFade_AnythingElse_IsNull(string output)
        => Assert.Null(MacOsScripts.ParseFade(output));
}

public class MacOsStatePlayheadTests
{
    [Fact]
    public void ParseState_WithAPlayhead_ReadsProgressAndDuration()
    {
        var state = MacOsScripts.ParseState("paused\tBlue Monday\tNew Order\t179000\t180000\n");

        Assert.Equal(179000, state!.ProgressMs);
        Assert.Equal(180000, state.DurationMs);
    }

    // A track with a position but no readable duration still has its position.
    [Fact]
    public void ParseState_WithOnlyAPosition_ReadsIt()
        => Assert.Equal(179000, MacOsScripts.ParseState("paused\tX\tY\t179000")!.ProgressMs);

    [Fact]
    public void ParseState_WithoutAPlayhead_LeavesItUnknown()
    {
        var state = MacOsScripts.ParseState("paused\tBlue Monday\tNew Order");

        Assert.Null(state!.ProgressMs);
        Assert.Null(state.DurationMs);
    }

    [Fact]
    public void ParseState_APlayheadThatIsNotANumber_IsUnknown()
        => Assert.Null(MacOsScripts.ParseState("paused\tX\tY\tsoon\t180000")!.ProgressMs);

    // With nothing loaded the track reads fail with -1728, and the transport must survive them.
    [Theory]
    [InlineData("name of current track")]
    [InlineData("duration of current track")]
    public void State_ReadsTheTrackInsideATry(string read)
    {
        var lines = MacOsScripts.State().Split('\n').Select(line => line.Trim()).ToList();
        var at = lines.FindIndex(line => line.Contains(read, StringComparison.Ordinal));

        Assert.True(at > 0, read);

        // The nearest block keyword above the read has to open a try, not close one.
        var opener = lines.Take(at).Last(line => line is "try" or "end try" or "on error");

        Assert.Equal("try", opener);
    }
}

/// <summary>The fader's own bookkeeping, over osascript's printed answer rather than a real Spotify.</summary>
[SupportedOSPlatform("macos")]
public class MacOsSpotifyFaderTests
{
    private readonly List<string> _scripts = [];
    private readonly Queue<ProcessResult> _replies = new();
    private readonly FakePendingFadeLevels _pending = new();
    private Action? _onRun;

    private MacOsSpotifyFader Build()
        => new(NullLogger.Instance, (_, arguments, _) =>
        {
            _onRun?.Invoke();
            _scripts.Add(arguments.Last());
            return Task.FromResult(_replies.Dequeue());
        }, _pending);

    private void Reply(string output, int exitCode = 0)
        => _replies.Enqueue(new ProcessResult(exitCode, output, exitCode == 0 ? "" : output));

    [Fact]
    public async Task SilenceAsync_TakesItToZero()
    {
        Reply("64\t0");

        Assert.Equal(FadeOutcome.Landed, await Build().SilenceAsync(TimeSpan.FromSeconds(1.5)));
        Assert.Contains("set candidates to {0}", _scripts[0]);
    }

    // The level found is the one put back, and the restore only proceeds from the level this end wrote.
    [Fact]
    public async Task RestoreAsync_AfterASilence_ComesBackToTheLevelFound()
    {
        var fader = Build();
        Reply("64\t0");
        await fader.SilenceAsync(TimeSpan.Zero);

        Reply("0\t64");
        Assert.Equal(FadeOutcome.Landed, await fader.RestoreAsync(TimeSpan.FromSeconds(1.5)));

        Assert.Contains("set candidates to {65, 64, 63}", _scripts[1]);
        Assert.Contains("if startLevel < 0 or startLevel > 0 then return", _scripts[1]);
    }

    [Fact]
    public async Task RestoreAsync_WithNothingSilenced_DoesNotRun()
    {
        Assert.Equal(FadeOutcome.NothingToFade, await Build().RestoreAsync(TimeSpan.Zero));
        Assert.Empty(_scripts);
    }

    // Writing 19 reads back 18 and writing 20 reads back 20, so a restore to 19 lands on 20. The
    // next fade out reads 20, a level we wrote, and must still come back to 19, not 20.
    [Fact]
    public async Task ALevelSpotifyCannotHold_DoesNotDriftAcrossFades()
    {
        var fader = Build();
        Reply("19\t0");
        await fader.SilenceAsync(TimeSpan.Zero);
        Reply("0\t20");
        await fader.RestoreAsync(TimeSpan.Zero);

        Reply("20\t0");
        await fader.SilenceAsync(TimeSpan.Zero);
        Reply("0\t20");
        await fader.RestoreAsync(TimeSpan.Zero);

        Assert.Contains("set candidates to {20, 19, 18}", _scripts[3]);
    }

    // Still silent from the last fade out: a second one reads 0, which is ours, not the room's.
    [Fact]
    public async Task ASecondSilence_DoesNotTakeSilenceAsTheLevelToComeBackTo()
    {
        var fader = Build();
        Reply("64\t0");
        await fader.SilenceAsync(TimeSpan.Zero);
        Reply("0\t0");
        await fader.SilenceAsync(TimeSpan.Zero);

        Reply("0\t64");
        await fader.RestoreAsync(TimeSpan.Zero);

        Assert.Contains("set candidates to {65, 64, 63}", _scripts[2]);
    }

    // The host lowered Spotify while it played: that is the room's level now.
    [Fact]
    public async Task AHostWhoMovedTheSliderWhilePlaying_IsFollowed()
    {
        var fader = Build();
        Reply("64\t0");
        await fader.SilenceAsync(TimeSpan.Zero);
        Reply("0\t64");
        await fader.RestoreAsync(TimeSpan.Zero);

        Reply("40\t0");
        await fader.SilenceAsync(TimeSpan.Zero);
        Reply("0\t40");
        await fader.RestoreAsync(TimeSpan.Zero);

        Assert.Contains("set candidates to {41, 40, 39}", _scripts[3]);
    }

    // The script found 80 where this end left 0, so it wrote nothing; that level is now the one
    // every later fade comes back to.
    [Fact]
    public async Task AHostWhoMovedTheSliderWhileSilent_IsKept()
    {
        var fader = Build();
        Reply("64\t0");
        await fader.SilenceAsync(TimeSpan.Zero);
        Reply("80\t80");
        Assert.Equal(FadeOutcome.Landed, await fader.RestoreAsync(TimeSpan.Zero));

        // A second restore with no fade out between (a skip, say) proceeds only from 80, and to 80.
        Reply("80\t80");
        await fader.RestoreAsync(TimeSpan.Zero);

        Assert.Contains("set candidates to {81, 80, 79}", _scripts[2]);
        Assert.Contains("if startLevel < 80 or startLevel > 80 then return", _scripts[2]);
    }

    [Fact]
    public async Task ASpotifyThatIsNotRunning_HasNothingToFade()
    {
        Reply("notrunning");

        Assert.Equal(FadeOutcome.NothingToFade, await Build().SilenceAsync(TimeSpan.Zero));
    }

    [Theory]
    [InlineData("64\t0", 1)]
    [InlineData("sixty-four", 0)]
    public async Task AScriptThatFailsOrSaysSomethingElse_HasFailed(string output, int exitCode)
    {
        Reply(output, exitCode);

        Assert.Equal(FadeOutcome.Failed, await Build().SilenceAsync(TimeSpan.Zero));
    }

    // ProcessRunner cuts a run off at ten seconds, part way through a long ramp.
    [Fact]
    public async Task ALongFade_IsCappedInsideTheProcessTimeout()
    {
        Reply("64\t0");

        await Build().SilenceAsync(TimeSpan.FromSeconds(30));

        Assert.Contains("if rampGone >= 8 then exit repeat", _scripts[0]);
    }

    // osascript killed part way leaves the level between where it was and where it was heading.
    // That level is still ours: adopting it would bring every later fade back to half volume.
    [Fact]
    public async Task AFadeCancelledPartWay_IsNotTakenForTheHostsLevel()
    {
        using var cancel = new CancellationTokenSource();
        var cancelNext = false;

        var fader = new MacOsSpotifyFader(NullLogger.Instance, (_, arguments, _) =>
        {
            _scripts.Add(arguments.Last());

            if (!cancelNext)
                return Task.FromResult(_replies.Dequeue());

            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        });

        Reply("64\t0");
        await fader.SilenceAsync(TimeSpan.Zero);

        cancelNext = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fader.RestoreAsync(TimeSpan.FromSeconds(1.5), cancel.Token));
        cancelNext = false;

        Reply("30\t0");
        await fader.SilenceAsync(TimeSpan.Zero);
        Reply("0\t64");
        await fader.RestoreAsync(TimeSpan.Zero);

        Assert.Contains("set candidates to {65, 64, 63}", _scripts[^1]);
    }

    // ── the level owed, kept across a Spotify or a KHost restart ────────────────────────

    // The level is read inside the fade's own run, so the record is what is known before it and
    // corrected from what the run reports.
    [Fact]
    public async Task SilenceAsync_SavesTheLevelFound()
    {
        Reply("64	0");

        await Build().SilenceAsync(TimeSpan.Zero);

        Assert.Equal(0.64, _pending.Levels[MacOsSpotifyFader.LevelKey]);
    }

    [Fact]
    public async Task ALaterSilence_SavesTheKnownLevelBeforeItsRun()
    {
        var fader = Build();
        Reply("64	0");
        await fader.SilenceAsync(TimeSpan.Zero);
        Reply("0	64");
        await fader.RestoreAsync(TimeSpan.Zero);

        double? savedAtRun = null;
        _onRun = () => savedAtRun = _pending.Levels.GetValueOrDefault(MacOsSpotifyFader.LevelKey);
        Reply("64	0");
        await fader.SilenceAsync(TimeSpan.FromSeconds(1.5));

        Assert.Equal(0.64, savedAtRun);
    }

    [Fact]
    public async Task RestoreAsync_ClearsTheRecordOnceTheLevelIsBack()
    {
        var fader = Build();
        Reply("64	0");
        await fader.SilenceAsync(TimeSpan.Zero);
        Reply("0	64");
        await fader.RestoreAsync(TimeSpan.Zero);

        Assert.Empty(_pending.Levels);
    }

    // Spotify keeps its own volume across a restart, so a KHost started after one died mid-fade
    // finds it low; the record wins over that reading.
    [Fact]
    public async Task AFreshFaderWithALevelOwed_RestoresItFromWhereverSpotifyIs()
    {
        _pending.Levels[MacOsSpotifyFader.LevelKey] = 0.37;

        Reply("12	37");
        Assert.Equal(FadeOutcome.Landed, await Build().RestoreOnceHeardAsync(TimeSpan.Zero));

        Assert.Contains("set candidates to {38, 37, 36}", _scripts[0]);
        Assert.Contains("if startLevel < 0 or startLevel > 100 then return", _scripts[0]);
        Assert.Empty(_pending.Levels);
    }

    [Fact]
    public async Task AFreshFaderWithNothingOwed_HasNothingToRestore()
    {
        Assert.Equal(FadeOutcome.NothingToFade, await Build().RestoreOnceHeardAsync(TimeSpan.Zero));
        Assert.Empty(_scripts);
    }
}

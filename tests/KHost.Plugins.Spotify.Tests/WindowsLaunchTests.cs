using KHost.Plugins.Spotify.Control;
using Microsoft.Extensions.Logging;

namespace KHost.Plugins.Spotify.Tests;

/// <summary>Starting Spotify on Windows when it is not running. Every case here stops before a
/// media key would be sent, so none of it touches the machine running the tests.</summary>
public class WindowsLaunchTests
{
    private readonly List<string> _opened = [];
    private readonly List<TimeSpan> _waits = [];
    private readonly ListLogger _log = new();

    private bool _launchAllowed = true;
    private bool _opens = true;

    private WindowsSpotifyController Build() => new(
        _log,
        () => _launchAllowed,
        launch: uri =>
        {
            _opened.Add(uri);
            return _opens;
        },
        isRunning: () => false,
        delay: (wait, _) =>
        {
            _waits.Add(wait);
            return Task.CompletedTask;
        });

    /// <summary>What an uninstalled Spotify that left its link registration behind looks like:
    /// the link opens without an error and nothing starts.</summary>
    [Fact]
    public async Task StartAsync_LinkOpensButSpotifyNeverStarts_ReportsItCouldNotStart()
    {
        var started = await Build().StartAsync(contextUri: null, shuffle: false);

        Assert.False(started);
        Assert.Equal(["spotify:"], _opened);
        Assert.Single(_waits);
        Assert.Contains(_log.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("installed"));
    }

    [Fact]
    public async Task StartAsync_PlaylistOpensButSpotifyNeverStarts_ReportsItCouldNotStart()
    {
        var started = await Build().StartAsync("spotify:playlist:abc", shuffle: false);

        Assert.False(started);
        Assert.Equal(["spotify:playlist:abc"], _opened);
    }

    [Fact]
    public async Task StartAsync_LinkCannotBeOpened_ReportsItCouldNotStartWithoutWaiting()
    {
        _opens = false;

        var started = await Build().StartAsync(contextUri: null, shuffle: false);

        Assert.False(started);
        Assert.Empty(_waits);
    }

    [Fact]
    public async Task StartAsync_NotRunningAndNotAllowedToLaunch_OpensNothing()
    {
        _launchAllowed = false;

        var started = await Build().StartAsync(contextUri: null, shuffle: false);

        Assert.False(started);
        Assert.Empty(_opened);
    }
}

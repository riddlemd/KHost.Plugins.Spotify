using KHost.Plugins.Spotify.Control;

namespace KHost.Plugins.Spotify.Tests;

/// <summary>Which rows on Windows' media transport are Spotify's.</summary>
public class SpotifySessionIdTests
{
    [Theory]
    [InlineData("Spotify.exe")]
    [InlineData("spotify.exe")]
    [InlineData("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify")]
    public void IsSpotifySession_SpotifyFromItsSiteOrTheStore_IsSpotify(string appId)
        => Assert.True(WindowsSpotifyController.IsSpotifySession(appId));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("msedge.exe")]
    [InlineData("Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic")]
    [InlineData("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Widget")]
    public void IsSpotifySession_AnyOtherApp_IsNot(string? appId)
        => Assert.False(WindowsSpotifyController.IsSpotifySession(appId));
}

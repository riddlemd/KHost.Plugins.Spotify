<div align="center">

![KHost.Plugins.Spotify: music between the singers](docs/assets/social-preview.png)

[![Release](https://img.shields.io/github/v/release/riddlemd/KHost.Plugins.Spotify?label=release&color=7fb069)](https://github.com/riddlemd/KHost.Plugins.Spotify/releases/latest)
[![KHost contracts 1.4](https://img.shields.io/badge/KHost-contracts%201.4-c8372d)](https://github.com/riddlemd/KHost)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Platforms](https://img.shields.io/badge/platform-Windows%20%7C%20macOS%20%7C%20Linux-lightgrey)](#platforms)
[![Spotify desktop app](https://img.shields.io/badge/Spotify-desktop%20app-1DB954?logo=spotify&logoColor=white)](https://www.spotify.com/download/)
[![No API key](https://img.shields.io/badge/API%20key-not%20needed-2f6f78)](#how-it-works)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

[Features](#features) ·
[Platforms](#platforms) ·
[Install](#install) ·
[Settings](#settings) ·
[How it works](#how-it-works) ·
[Build from source](#build-from-source) ·
[License](#license)

</div>

---

A break-music provider for [KHost](https://github.com/riddlemd/KHost). It puts the Spotify desktop app on between
singers, and takes it off again when one starts.

> [!NOTE]
> This plugin **drives Spotify; it does not carry its audio**. The sound comes out of Spotify's own output, where the
> host cannot route it, mix it, or send it to a Cast device. There is no API key, no OAuth, and no Spotify Premium
> requirement: everything goes through the app already running on the machine.

## Features

- **Five commands, no more:** start, pause, resume, stop and skip.
- **Reads Spotify's state back** (playing or paused, and the track), so the console names what is on, and a host who
  put Spotify on themselves before the first singer is left alone rather than restarted.
- **Notices when Spotify moves by itself** (a track ends, or someone presses pause in Spotify's window): macOS by
  checking every few seconds, Windows through the media session. Linux has no watch yet, so the host asks.
- **Fades** pause, resume and stop over KHost's break-music fade length, on macOS and Windows.
- **Leaves the level alone.** Spotify's level is set in Spotify, by whoever is running the room. KHost asks every
  provider it cannot mix to take the venue level, and this one declines rather than move a slider out from under them.
- **Resume starts the playlist instead when Spotify has no track loaded.** A freshly launched Spotify reports itself
  paused with nothing to resume, and accepts a resume that then plays nothing.
- **Checks that Spotify is actually playing** a moment after start and resume. Spotify accepts play by every route,
  its own button included, and then sits paused at 0:00 when it cannot play the track ("Spotify can't play this right
  now"). The console then says break music did not start, instead of showing Playing over silence.
- **Nudges a stalled Spotify** that ends a track without starting the next (see [Stall recovery](#stall-recovery)).
- **Can keep playing, silent, through a song** when KHost's break music is set to: Spotify's level goes to nothing
  and comes back up from wherever the track has got to. On Linux KHost stops it instead.

## Platforms

| | macOS | Windows | Linux |
|---|---|---|---|
| Backend | AppleScript | Spotify's media session (media keys as fallback) | MPRIS over `gdbus` |
| Start / pause / resume / stop | ✅ | ✅ | ✅ |
| Skip | ✅ | ✅ | ✅ |
| Reads state and track back | ✅ | ✅ | ✅ |
| Told when Spotify moves by itself | ✅ | ✅ | ❌ asked instead |
| Fades | ✅ | ✅ | ❌ |
| Keeps playing silent through a song | ✅ | ✅ | ❌ stopped instead |
| Choose the playlist | ✅ | ✅ via the `spotify:` URI, see [Windows](#windows) | ✅ |
| Shuffle | ✅ | left to Spotify's own setting | ✅ |
| Release zip | portable | `-win` | portable |

## Install

**From KHost:** open **Plugins → Available**, install Spotify, and restart KHost. The catalog (`plugins.json` in
[riddlemd/KHost.Releases](https://github.com/riddlemd/KHost.Releases)) offers the `-win` zip on Windows and the
portable one elsewhere.

**By hand:** unzip the [release](https://github.com/riddlemd/KHost.Plugins.Spotify/releases/latest) that matches the
machine into its own folder under KHost's `plugins/` directory, enable it on KHost's Plugins page, and restart KHost.
The zip carries `manifest.json`, the entry dll and its `.deps.json` (plus the two WinRT dlls in the `-win` zip), and
never a copy of the KHost contract assemblies.

Then pick **Spotify** as the venue's break-music mode.

> [!IMPORTANT]
> **macOS** asks once for permission to control Spotify (**System Settings → Privacy & Security → Automation**). Until
> that is granted every command fails with Apple event error `-1743`, which the log calls out by name. In development
> the permission attaches to whatever binary is running KHost, so it is re-asked after switching between `dotnet run`
> and a published build.

## Settings

| Section | Setting | Default | |
|---|---|---|---|
| Break music | Playlist | blank | A Spotify link or URI. Blank resumes whatever Spotify already has loaded. |
| Break music | Shuffle the playlist | on | Left to Spotify's own setting on Windows. |
| Break music | Launch Spotify if it is not already running | on | |
| Bug fixes | Nudge Spotify when it ends a track without starting the next | on | macOS and Windows only. |

A save applies while KHost runs, with no restart: the next Start, and the next stall or launch decision, uses the new
values. A playlist that is already playing is not reloaded until the next Start.

The Playlist field takes what "Copy link to playlist" puts on the clipboard
(`https://open.spotify.com/playlist/…?si=…`) as well as the `spotify:playlist:…` form; the `si` share token is dropped.
Albums, artists and `spotify:collection:…` links work too. A **single track is refused**: a bed that ends after one
song is not a bed. Anything else is refused with a warning on the Plugins page, and the bed falls back to resuming
whatever Spotify has loaded.

## How it works

### Fading

Pause, resume and stop fade over the length set in KHost's **App Settings → Break music → Fade**, read at each fade,
and a start comes up from silence. The fade hint KHost passes to stop is the same value. The fade moves Spotify's level
from outside the app:

- **macOS:** Spotify's AppleScript `sound volume`, with the whole ramp done in one `osascript` run. The ramp is timed by
  the clock (each write sets the level for the time actually gone), because AppleScript's `delay` overshoots by 50 to
  100 ms per call and a fade counted in fixed steps ran two to three times its length. Spotify loses a
  point on most writes (writing 50 reads back 49), so the last write tries the target's neighbours and keeps whichever
  reads back closest.
- **Windows:** Spotify's own rows in the Windows volume mixer, on every active output, through Core Audio. The level
  put back is the exact one found.
- **Linux:** no fading. Break music starts and stops at full level, and the log says so.

A fade never picks a level of its own. Fades only ever take Spotify down from wherever it was found and back to that
same level. If the host moves Spotify's slider while it is playing, the next fade comes back to that level; if they
move it while break music is faded out, their level is kept rather than overwritten. A fade that cannot reach Spotify's
level lets the command through unfaded, and the console says so once.

Keeping it playing through a song uses the same level: down to 0 over KHost's fade, and back to the level found. A
stall nudged meanwhile stays silent. Stopping while it is silent puts the level from before back, even with fades off.

### Stall recovery

Spotify is prone to ending a track without starting the next. When playback stops near the end of a track, or sits at
0:00 just after a track change, and the host did not ask for it, the plugin presses play, then skips if play did not
take. That is at most twice a minute. It needs a backend that notices when Spotify moves, so it does nothing on Linux,
and it cannot see Spotify's queue, so a playlist that genuinely ran out is nudged as well.

### macOS

Spotify.app ships an AppleScript dictionary with discrete `play`, `pause` and `next track` commands, so every command
lands exactly. Every script is wrapped in an `if application "Spotify" is running` guard, because naming an app inside
a `tell` block launches it: an unguarded pause would start Spotify in order to pause it.

### Windows

Windows has no scripting interface, so the plugin drives Spotify's own row on the system media transport
(`Windows.Media.Control`), the same one the volume flyout shows, with discrete play, pause, stop and next, and reads
the state and track from it. Picking Spotify's row by its app id means another player holding media focus does not get
in the way. That row appears only once Spotify has played something; until then the global media keys are the
fallback, and they reach whichever app owns media focus. This is the one limitation the log states for Windows.

Loading a playlist on Windows means opening its `spotify:` URI, waiting five seconds, then asking Spotify whether it is
playing and pressing play only if it is not. Whether playback moves to the playlist is still Spotify's call: with a
track already loaded, Spotify has been seen to resume that track instead.

The media session needs the WinRT projection, which the host does not carry, so the Windows build ships as its own
`-win` zip with `Microsoft.Windows.SDK.NET.dll` and `WinRT.Runtime.dll` beside the plugin. The portable zip still loads
on Windows, but drives Spotify by media keys alone and reads nothing back.

### Linux

Linux talks MPRIS, which is a good fit: discrete `Play`, `Pause`, `Stop`, `Next` and an `OpenUri` for the playlist.
`gdbus` is shelled out to rather than taking a D-Bus client dependency, since a plugin's dependencies get copied into
the host's plugin folder and glib ships `gdbus` on any desktop that has Spotify.

### Logging

A backend's limitation is logged once at startup, not raised as a warning: KHost flashes every warning, and these are
nothing a host can act on. macOS has none to state, and Linux states that it does not fade.

## Build from source

The plugin builds against the published contracts, `KHost.Abstractions` and `KHost.Common` 1.4.0, as NuGet packages.
Until they are on nuget.org they come from the local feed KHost's `./build/pack-contracts.sh` fills (see KHost's
AGENTS.md, **The published contracts**).

```bash
dotnet build src/KHost.Plugins.Spotify
dotnet test tests/KHost.Plugins.Spotify.Tests
```

It targets `net10.0` and `net10.0-windows10.0.19041.0`; the second exists only for the Windows media session.

The manifest carries no `apiVersion`. The host reads the contracts the plugin needs from the `KHost.Abstractions`
it was built against, and runs it when its own contracts are new enough. Settings reach the plugin as
`IOptionsMonitor<SpotifySettings>`, named by the `SpotifyPlugin` entry point, and are read on each use.

## License

[MIT](LICENSE) © 2026 Michael Riddle

Spotify is a trademark of Spotify AB. This plugin is not affiliated with or endorsed by Spotify.

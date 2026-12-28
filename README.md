<p align="center">
  <img width="128" src=".github/assets/logo.png" alt="SCSKiller logo">
</p>
<h1 align="center">SCSKiller</h1>
<p align="center">
  <strong>Shader Compilation Stutter Killer.</strong> SCSKiller compiles your games' shaders into your GPU driver's
  cache before you play, so the game doesn't stop to compile them mid-game. Free and open source, for Windows and Linux.
</p>

<p align="center">
  <a href="https://github.com/BlueHeisenberg/SCSKiller/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/BlueHeisenberg/SCSKiller"></a>
  <a href="https://github.com/BlueHeisenberg/SCSKiller/releases"><img alt="Downloads" src="https://img.shields.io/github/downloads/BlueHeisenberg/SCSKiller/total"></a>
  <a href="LICENSE"><img alt="Licence: GPL-3.0-or-later" src="https://img.shields.io/badge/licence-GPL--3.0--or--later-blue"></a>
  <a href="https://support.scskiller.com"><img alt="Patreon" src="https://img.shields.io/badge/Patreon-support-f96854?logo=patreon&logoColor=white"></a>
  <a href="https://discord.gg/st7C4yCTcN"><img alt="Discord" src="https://img.shields.io/badge/Discord-join-5865f2?logo=discord&logoColor=white"></a>
</p>

<p align="center">
  <a href="https://scskiller.com">Website</a>
  ·
  <a href="https://github.com/BlueHeisenberg/SCSKiller/releases/latest">Download</a>
  ·
  <a href="https://support.scskiller.com">Patreon</a>
  ·
  <a href="https://discord.gg/st7C4yCTcN">Discord</a>
  ·
  <a href="https://x.com/SCSKiller">X</a>
  ·
  <a href="https://github.com/BlueHeisenberg/SCSKiller/issues/new?template=bug.yml">Report a bug</a>
  ·
  <a href="https://github.com/BlueHeisenberg/SCSKiller/issues/new?template=game-request.yml">Request a game</a>
</p>

> [!WARNING]
> The only official downloads are this repository's [Releases](https://github.com/BlueHeisenberg/SCSKiller/releases).
> See [official links](#official-links) for the accounts and sites that belong to SCSKiller.

<p align="center">
  <img src=".github/assets/library.webp" alt="SCSKiller's library: games grouped by store, with shader and pipeline counts, cache size, compile time, a status such as Needs rebuilding or Warmed, and Play buttons.">
</p>

## Why

A game that meets a new effect has the GPU driver compile its shader on the spot, and the frame waits: that's shader
compilation stutter. SCSKiller reads the shaders a game ships with, works out the pipelines it will build, and compiles
them into the driver's cache ahead of time, in its own process with the game closed.

SCSKiller fixes shader compilation stutter only, not traversal or streaming stutter, and a shader it couldn't find or
record can still compile in game.

## Features

- **NVIDIA and AMD**: DirectX 12, DirectX 11 and Vulkan games. Intel GPUs are experimental.
- **Finds your games** in Steam, Epic Games, EA app, GOG, Ubisoft Connect, Xbox (PC), Battle.net, PURPLE, HoYoPlay,
  GRYPHLINK, WeGame, Gaijin and the Riot Client, plus games you add yourself. On Linux: Steam, Heroic, Lutris and
  Faugus Launcher.
- **Puts games known to stutter on top**, with the reason, and marks games whose engine prepares its shaders itself.
- **Compiles again after a driver update**, which clears the shader cache, on its own if you let it.
- **Optional recorder** for games whose pipelines its files don't give: play a few minutes with it on, then compile. It
  also records alongside a mod that replaces shaders.
- **Frame times per session**: with the recorder on, a game's page graphs your last session and marks shader stutters
  apart from other hitches. They stay on your PC.
- **Before and after** records a game cold and compiled, and reports the difference.
- **Play button** that starts the game through its store.
- **Community shader hash database** for Patreon supporters: other players' recordings, so more games are covered
  without recording them first. Sharing yours is opt-in, contains no shader code and is never
  tied to your Patreon.
- **Leaves anti-cheat games alone** beyond reading their files: no injecting and no recorder, except in a session you
  allow per game, at your own risk: without EasyAntiCheat for ELDEN RING and ARMORED CORE VI, or in games with
  anti-cheat once you turn on "Allow the recorder in games with anti-cheat (at your own risk)".

## Install

| Requirement | |
|---|---|
| OS | Windows 10 (version 2004) or 11, 64-bit, or Linux x86-64 |
| GPU | NVIDIA or AMD (Intel is experimental) |
| Games | DirectX 12, DirectX 11, Vulkan |

Intel GPUs on Windows are experimental: turn on "Experimental: compile on Intel GPUs" in Settings. Only Intel Arc was
tested, DirectX 12 games need a recording first, and Vulkan games aren't supported there yet. If you'd like to sponsor
an Intel Arc GPU, get in touch at
[contact@scskiller.com](mailto:contact@scskiller.com).

Download `SCSKiller-Setup.exe` from [Releases](https://github.com/BlueHeisenberg/SCSKiller/releases/latest) and run it.
It installs for your user only, needs no admin rights and updates itself.

Or unzip `SCSKiller-<version>-Portable.zip` to any folder you can write to and run `SCSKiller.exe`. It updates itself
too, and keeps its settings and data in a `data` folder beside the exe. Turn recording off for your games before you
delete the folder, so the recorder leaves the game folders.

On Linux, download `SCSKiller-x86_64.AppImage` from
[Releases](https://github.com/BlueHeisenberg/SCSKiller/releases/latest), make it executable
(`chmod +x SCSKiller-x86_64.AppImage`) and run it. It installs for your user only, without root, and updates itself.
It compiles DirectX 12 games
under Proton and Vulkan games, on NVIDIA (NVIDIA's driver or NVK) and AMD (Mesa's RADV). Intel (Mesa's ANV) is
experimental. With Steam as a Flatpak, games compile on NVIDIA only, Vulkan games don't compile, and no
game can be recorded.

<!-- UNSIGNED NOTICE: delete this block once releases are signed. -->
> [!IMPORTANT]
> **Releases aren't code-signed yet**, so the first run will probably show SmartScreen's "Windows protected your PC".
> Click **More info**, then **Run anyway**. Updates never show it. To check a download, compare its SHA-256 with the
> one in the release notes (PowerShell: `Get-FileHash <file>`). Smart App Control (Windows 11) blocks unsigned apps
> outright, with no Run anyway.
<!-- END UNSIGNED NOTICE -->

## How to use it

1. **Open SCSKiller.** It finds your games and the shaders they ship with.
2. **Queue games and press Compile.** "Add all recommended" is a good start. Keep the game closed while it compiles.
3. **Play**, from your store or with the Play button. SCSKiller can be closed. Left open, it checks that the compile
   reached the cache the game really uses, and with the recorder on, the game's page shows your session's frame times
   and anything that still compiled.

If a game needs a recording, turn on **Record**, play it for a few minutes, then compile it.

<p align="center">
  <img src=".github/assets/queue.webp" alt="The compile queue: one game compiling with pipelines per second, games waiting, one finished.">
</p>

### Nightreign shader mods (Steam, command line)

With the game closed, point `--shader-mod` at the mod folder that contains `shader/` or at a Nightreign ME3 v1 profile.

```text
scskiller index steam:2622380 --shader-mod "Daybreak/mod" --out "daybreak-index"
scskiller compile steam:2622380 --shader-mod "Daybreak/profile.me3"
```

A profile must have exactly one `[[packages]]` entry containing only a `path` relative to the profile and inside its folder.
SCSKiller ignores native extensions and doesn't combine packages. For a more complex profile, select one mod folder directly.
Each recognized mod bundle replaces the entire game bundle at the same path. Other bundles still come from the game.

Omit `--shader-mod` to use the stock game. Each mod folder has a separate index and compile plan, but the game uses the
same GPU driver cache. DirectX 12 may still need recorded pipeline data, including shared data already downloaded by the app.

## FAQ

**Can I get banned?** SCSKiller only reads the files of games with anti-cheat and adds its recorder to them only in a
session you allow and confirm (next question). Its anti-cheat check can still miss a game, so you use SCSKiller at your
own risk, and its authors are not responsible for bans, crashes or lost data.

**Is it safe with anti-cheat games?** SCSKiller only starts these games when you press Play or start a session yourself.
Outside a session it doesn't inject into them or give them the recorder. It only reads their files. A session is allowed
per game, at your own risk. You confirm every launch, unless you turn on Always record for that game. The offline
session for ELDEN RING and ARMORED CORE VI runs them offline without EasyAntiCheat when their exe is started directly:
Steam must be running (offline mode is fine), and SCSKiller adds `d3d12.dll`, `scskiller.cfg` and `steam_appid.txt` to
the game's folder and starts the exe itself. With "Allow the recorder in games with anti-cheat (at your own risk)" on in
Settings, any other supported game can run a session too: SCSKiller starts the game as usual, with its DLL (usually `d3d12.dll`) and
`scskiller.cfg` in its folder. Enabling the recorder in games with anti-cheat is at your own risk. SCSKiller isn't
responsible for bans. Bans from it are not support issues. In both kinds the recorder records only that process. When
the game exits, SCSKiller takes those files out again (each only while it is still the file it added) and keeps the
recording and the session's frame times, at the next logon or start if SCSKiller was closed or the PC crashed. If those
files are still there when you start the game online, you could be banned. Don't uninstall SCSKiller while the game
runs.

**What does it write, and where?** Settings and per-game plans go in `%LOCALAPPDATA%\SCSKiller\` (the `data` folder of
a portable copy, `~/.local/share/SCSKiller/` on Linux), and the compiled pipelines go in your driver's own shader cache.
Game files are never modified. For DirectX games, the
optional recorder adds its DLL (usually `d3d12.dll`), in some games a second small DLL, and `scskiller.cfg` to the
folder of a game you turn it on for, and turning it off removes exactly the files it added. On a new install it goes in no game folder until you close the
welcome, whose box sets "Record in all compatible games". It stays out of games that contain anti-cheat unless you
enable it yourself, at your own risk (see above), and otherwise comes out the moment SCSKiller finds anti-cheat: when it
scans, when the game exits or updates, and every 2 minutes while it runs. `scskiller.cfg` names the game's exe as it was
when SCSKiller last found no anti-cheat in its folders, and a game records only while its exe is still that one and no
anti-cheat is next to it. Uninstalling SCSKiller removes these files and the recordings from every game folder, and a
scan removes them from a game Steam uninstalled. On Linux deleting the AppImage runs nothing: click Remove recorders in
Settings first.

**Does it touch my drivers or their settings?** No. It compiles through DirectX or Vulkan, as the game would.

**Do I need an account?** No. Everything the app does on your PC is free. Signing in with Patreon adds the supporter
features.

**My game isn't detected, or something broke.** Open an [issue](https://github.com/BlueHeisenberg/SCSKiller/issues/new/choose)
with the bug or game request template.

## Support the project

The app is free and stays free. Every Patreon tier or donation helps pay for the servers, AI subscriptions, app certificates
and the time it takes to support new games and updates.

**Monthly membership with perks: [Patreon](https://support.scskiller.com).** Sign in with Patreon in the app to unlock the database and the builds of your tier.

| Tier | You get |
|---|---|
| **Supporter** | The community database: recordings shared by other players, so more games compile fully without recording them yourself<br>Priority support at #supporters-support on [Discord](https://discord.gg/st7C4yCTcN)<br>Beta builds<br>Supporter role on [Discord](https://discord.gg/st7C4yCTcN) |
| **Backer** | Everything in Supporter<br>Alpha builds with the newest features first, installed through the app's updater<br>Higher Priority support at #backer-support on [Discord](https://discord.gg/st7C4yCTcN)<br>Priority for your game requests in #backers-game-request on [Discord](https://discord.gg/st7C4yCTcN)<br>Backer role on [Discord](https://discord.gg/st7C4yCTcN) |
| **Premium** | Everything in Backer<br>Highest priority at #premium-support on [Discord](https://discord.gg/st7C4yCTcN)<br>Top priority for your game requests in #premium-game-request on [Discord](https://discord.gg/st7C4yCTcN)<br>Premium role on [Discord](https://discord.gg/st7C4yCTcN) |

**Voluntary tips: [Ko-fi](https://ko-fi.com/blueheisenberg), [GitHub Sponsors](https://github.com/sponsors/BlueHeisenberg).**
Tips are donations: they don't unlock tiers, builds, roles or anything else. If you want the perks, please use Patreon.

## Star history

<a href="https://star-history.com/#BlueHeisenberg/SCSKiller&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=BlueHeisenberg/SCSKiller&type=Date&theme=dark">
    <img alt="SCSKiller's GitHub stars over time" src="https://api.star-history.com/svg?repos=BlueHeisenberg/SCSKiller&type=Date">
  </picture>
</a>

## Build from source

Visual Studio 2022 (C++ desktop workload with CMake) and the .NET 10 SDK:

```
cmake -S proxy -B proxy/build -A x64
cmake --build proxy/build --config Release
dotnet build SCSKiller.slnx -c Release
```

`build/publish.ps1` builds the distribution into `dist\`. Design: [ARCHITECTURE.md](ARCHITECTURE.md). Contributing:
[CONTRIBUTING.md](CONTRIBUTING.md). Changes: [CHANGELOG.md](CHANGELOG.md). Security issues go through
[SECURITY.md](SECURITY.md), never a public issue.

## Official links

- GitHub: https://github.com/BlueHeisenberg/SCSKiller
- Website: https://scskiller.com
- Patreon: https://support.scskiller.com
- Discord: https://discord.gg/st7C4yCTcN
- X: https://x.com/SCSKiller

Anything else claiming to be SCSKiller isn't. Please [report it](https://github.com/BlueHeisenberg/SCSKiller/issues/new/choose).

## Licence

GPL-3.0-or-later ([LICENSE](LICENSE)), with an additional permission for Oodle, the Windows App SDK and graphics driver
libraries ([LICENSE-EXCEPTION.txt](LICENSE-EXCEPTION.txt)). Third-party components:
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Code signing: [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md).

Not affiliated with any GPU maker, engine maker or game publisher. All product names are trademarks of their owners.

### Forks

Forks are welcome under the licence. Please give yours its own name, say it's unofficial and based on SCSKiller, and
keep the SCSKiller copyright notices. The screenshots in this README are SCSKiller's own, so please don't present
them as a fork's.

Official builds come only from this repository's [Releases](https://github.com/BlueHeisenberg/SCSKiller/releases) page.
A fork's builds, bugs and anti-cheat behaviour are its author's: SCSKiller keeps its recorder out of anti-cheat games
except in a session the user confirms, and can't vouch for a fork that changes that.

Improvements are always welcome back here as pull requests. Fixes, games and ideas from forks make SCSKiller better
for everyone.

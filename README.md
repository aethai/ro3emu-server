<p align="center">
  <img src="docs/assets/cover.jpg" alt="RO3Emu: Ragnarok Online 3, on your own server" width="100%">
</p>

<p align="center">
  <a href="https://github.com/aethai/ro3emu-server/releases/latest"><img src="docs/assets/button-download.svg" alt="Download for Windows" height="50"></a>
  &nbsp;
  <a href="#bring-your-friends"><img src="docs/assets/button-host.svg" alt="Host a server" height="50"></a>
  &nbsp;
  <a href="#what-works-today"><img src="docs/assets/button-progress.svg" alt="What works" height="50"></a>
</p>

<p align="center">
  <a href="https://github.com/aethai/ro3emu-server/releases/latest"><img src="https://img.shields.io/github/v/release/aethai/ro3emu-server?label=latest&color=f2c14e&labelColor=0a0f1c" alt="Latest release"></a>
  <a href="https://github.com/aethai/ro3emu-server/actions/workflows/tests.yml"><img src="https://img.shields.io/github/actions/workflow/status/aethai/ro3emu-server/tests.yml?branch=main&label=tests&labelColor=0a0f1c" alt="Tests"></a>
  <img src="https://img.shields.io/badge/client-Genesis%202026.11.24.1-3fb950?labelColor=0a0f1c" alt="Works with the Genesis client 2026.11.24.1">
  <img src="https://img.shields.io/badge/license-GPL--3.0-8b949e?labelColor=0a0f1c" alt="GPL-3.0">
  <a href="https://discord.gg/vVkcvMFKy3"><img src="https://img.shields.io/badge/discord-join-5865f2?logo=discord&logoColor=white&labelColor=0a0f1c" alt="Join the Discord"></a>
</p>

<p align="center">
  <b>RO3Emu is an open-source server for Ragnarok Online 3.</b><br>
  Start it with one click and play on your own, or host a world for your friends.<br>
  You bring the game. RO3Emu brings the server.
</p>

<table>
  <tr>
    <td width="33%"><img src="docs/assets/screens/town.jpg" alt="Izlude, a town full of NPCs and merchants"><br><sub>Towns full of NPCs, merchants and quests</sub></td>
    <td width="33%"><img src="docs/assets/screens/guild.jpg" alt="The guild home"><br><sub>Build a guild and its home</sub></td>
    <td width="33%"><img src="docs/assets/screens/merge.jpg" alt="Merging two guilds"><br><sub>The client's own windows, answered by the server</sub></td>
  </tr>
</table>
<p align="center"><sub>Cover and screenshots: the unmodified game client running on an RO3Emu server.</sub></p>

<a name="play-in-three-steps"></a>
<p align="center">
  <img src="docs/assets/strip-play.jpg" alt="Play in three steps" width="100%">
</p>

<table>
  <tr>
    <td width="33%" valign="top"><img src="docs/assets/step-1.svg" alt="Step 1: Download" width="100%"><br><br>Get <code>RO3Emu-win-x64.zip</code> from the <a href="https://github.com/aethai/ro3emu-server/releases/latest">latest release</a> and extract it anywhere.</td>
    <td width="33%" valign="top"><img src="docs/assets/step-2.svg" alt="Step 2: Run RO3Emu.exe" width="100%"><br><br>It finds your Ragnarok 3: Genesis folder, or offers to download the game (about 24 GB).</td>
    <td width="33%" valign="top"><img src="docs/assets/step-3.svg" alt="Step 3: Log in and play" width="100%"><br><br>Use any account name and password. The account is created on your first login.</td>
  </tr>
</table>

> [!TIP]
> Windows says "protected your PC"? RO3Emu is not signed: click **More info**, then **Run anyway**.
> More in the [full guide](docs/guide/play.md): every command, what RO3Emu changes in the game folder, and how to undo it.

<a name="bring-your-friends"></a>
<p align="center">
  <img src="docs/assets/strip-friends.jpg" alt="Bring your friends" width="100%">
</p>

| You host | Your friends join |
|---|---|
| `RO3Emu.exe host` | `RO3Emu.exe join <address>` |
| It prints the address to share. Outside your home network, forward TCP 5380, 20000 and 33100. | That's all: the game is patched for your server and starts. |

Hosting on Linux, a VPS or a home server? One script, nothing to install: see [hosting](docs/guide/hosting.md).
Party voice chat works through the server too.

<a name="what-works-today"></a>
<p align="center">
  <img src="docs/assets/strip-works.jpg" alt="What works today" width="100%">
</p>

<p align="center"><img src="docs/assets/progress.svg" alt="Progress: world, combat and bosses, story dungeons, character progress, guilds, Survivor Battle, War of Emperium and the web panel are done; the Tavern, the remaining client tables and a many-player test are next" width="100%"></p>

Everything the client can show is playable from day one, without season gates. The full list is in
[What works](docs/features.md), and each release lists what is new in its [release notes](https://github.com/aethai/ro3emu-server/releases).

<a name="why-ro3emu"></a>
<p align="center">
  <img src="docs/assets/strip-why.jpg" alt="Why RO3Emu" width="100%">
</p>

<table>
  <tr>
    <td width="50%" valign="top"><img src="docs/assets/icon-faithful.svg" alt="" width="44" align="left"><b>The original game, faithfully</b><br>The server answers the client the way the original did. Where nobody knows how something worked, it is a best guess, and marked as one.</td>
    <td width="50%" valign="top"><img src="docs/assets/icon-oneclick.svg" alt="" width="44" align="left"><b>One click to play</b><br>A single <code>RO3Emu.exe</code>, nothing to install. It finds your game, prepares it and starts both the server and the game.</td>
  </tr>
  <tr>
    <td width="50%" valign="top"><img src="docs/assets/icon-ownfiles.svg" alt="" width="44" align="left"><b>Your own game files</b><br>We never host the game. No game yet? RO3Emu downloads it from Genesis' update servers and checks every file's signature.</td>
    <td width="50%" valign="top"><img src="docs/assets/icon-together.svg" alt="" width="44" align="left"><b>Play together</b><br>Host for your friends from Windows or a Linux box, with party voice chat.</td>
  </tr>
</table>

## Community

RO3Emu is built in the open. Thank you to everyone who sends fixes and reports bugs.

<p>
  <a href="https://github.com/aethai"><img src="https://github.com/aethai.png?size=96" width="48" height="48" alt="aethai"></a>
  <a href="https://github.com/soyerno"><img src="https://github.com/soyerno.png?size=96" width="48" height="48" alt="soyerno"></a>
  <a href="https://github.com/SoyErnoModo"><img src="https://github.com/SoyErnoModo.png?size=96" width="48" height="48" alt="SoyErnoModo"></a>
  <a href="https://github.com/DiNaSoR"><img src="https://github.com/DiNaSoR.png?size=96" width="48" height="48" alt="DiNaSoR"></a>
  <a href="https://github.com/hmwater10"><img src="https://github.com/hmwater10.png?size=96" width="48" height="48" alt="hmwater10"></a>
  <a href="https://github.com/mikelancev2"><img src="https://github.com/mikelancev2.png?size=96" width="48" height="48" alt="mikelancev2"></a>
  <a href="https://github.com/k3ldon"><img src="https://github.com/k3ldon.png?size=96" width="48" height="48" alt="k3ldon"></a>
  <a href="https://github.com/pattytrickz"><img src="https://github.com/pattytrickz.png?size=96" width="48" height="48" alt="pattytrickz"></a>
  <a href="https://github.com/JosueWu"><img src="https://github.com/JosueWu.png?size=96" width="48" height="48" alt="JosueWu"></a>
</p>

And to everyone who reported bugs and tested on their own servers. [All contributors](https://github.com/aethai/ro3emu-server/graphs/contributors)

| | |
|---|---|
| **Found a bug?** | [Open an issue](https://github.com/aethai/ro3emu-server/issues/new/choose), or use the Feedback button in the game menu on a hosted server. |
| **Questions, or hosting a server?** | Ask on [Discord](https://discord.gg/vVkcvMFKy3). |
| **Want to help?** | Read [CONTRIBUTING.md](CONTRIBUTING.md) and the [developer guide](docs/development.md). |

**Community projects** (maintained outside this repository, by their authors):

- [ro3-cpanel](https://github.com/soyerno/ro3-cpanel): a standalone web control panel for server operators; many of its ideas went into the [panel built into RO3Emu](docs/guide/panel.md).
- [ro3-emu-launcher](https://github.com/soyerno/ro3-emu-launcher): a desktop launcher with auto-patching, separate from `src/Ro3Emu.Launcher`.

<details>
<summary><b>For developers</b></summary>

- [Running from source](docs/development.md#running-from-source): the .NET 11 SDK, the .NET 10 runtime and `scripts\start.cmd`
- [Repository layout and architecture](docs/development.md#repository-layout)
- [Tests and load tests](docs/development.md#tests)
- [System notes](docs/systems) and [client research](docs/research)
- [Contributing](CONTRIBUTING.md) and [security](SECURITY.md)

</details>

<p align="center">
  <img src="docs/assets/strip-end.jpg" alt="Your world, your rules. Free and open source, built in the open." width="100%">
</p>

<p align="center">
  <a href="https://github.com/aethai/ro3emu-server/releases/latest"><img src="docs/assets/button-download.svg" alt="Download for Windows" height="50"></a>
</p>

---

<sub>RO3Emu is free software under the [GNU General Public License v3.0](LICENSE). It is an independent research and
interoperability project, not affiliated with or endorsed by Gravity or any publisher of Ragnarok Online. It does not
include or distribute the game client or its data; you need your own copy, and you are responsible for using it
in line with the applicable laws and license terms. The screenshots on this page show the game only to document the
emulator; the game's art belongs to its owners and is not covered by this license. Ragnarok Online is a trademark of Gravity Co., Ltd.</sub>

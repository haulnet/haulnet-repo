# Changelog

All notable user-visible changes are documented here.
The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project
adheres to [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Added

- In Haulnet games the host's Haulnet asks Steam whether each player who joins owns R.E.P.O., as Photon Cloud does
  for its games. A player Steam does not confirm, or whose game sends no proof, is removed and sees why. This includes
  players on Haulnet 0.5.0 or older, after 45 seconds: everyone in a game needs this version or newer. A proof Steam
  does not accept is asked for again before anyone is removed. If Steam does not answer, or the check itself does not
  work, players stay and the host sees a notice. Several copies of the game on the host's own Steam account can play
  together. Photon Cloud games are not affected.

### Changed

- Saved and recent servers are sorted by ping, like the cities below them. Servers that are full, updating or not
  running come last.

### Fixed

- The HAULNET list stays where you scrolled it. Before, it kept jumping back to the top for a few seconds while the
  Photon Cloud regions loaded, and once more when the cities were sorted by ping.
- The regions on the PHOTON CLOUD tab no longer overlap, leave gaps or disappear when either list was scrolled while they
  were loading.
- A list short enough to fit has no scroll bar; scrolling it used to push the rows down.
- A server on your own PC ("This PC", or `127.0.0.1` typed) is no longer added to the recent servers, where it stayed on
  top of the list after the server had stopped. Entries written by older versions are not shown any more.
- Haulnet messages that come up in the lobby wait for each other. Before, a second one (two friends who could not
  connect) covered the first, neither could be closed, and the host had to quit the game.

## [0.5.0] - 2026-12-20

Bundled LuxonServer: v1.6.1 (was v1.5).

### Changed

- The server started for "On my PC" is LuxonServer v1.6.1 instead of v1.5. It no longer gets stuck dropping messages
  when a game sends many of them at once, which could freeze a session, for example when returning to the lobby with
  some mods.
- Server names can be up to 64 characters long instead of 32: names from a server list, saved servers and the
  server's own name.
- When a server list gives a server no name, the lobby shows the name the server reports about itself instead of
  only its address. A name in the list still takes precedence.
- A saved or recent server whose status endpoint does not answer shows a grey dash instead of a ping: only the
  machine answered, so Haulnet cannot confirm that a game server is running there. A red dash still means the game
  server is known not to run.
- A server list for `[Servers] RegistryUrl` no longer needs cities: a server without a city gets a row of its own,
  named by its `display_name`. Lists grouped by city work as before, and servers left out of a list because of a
  bad host or port are now named in the log.

### Fixed

- Friends who join a game hosted on a server running on the host's own PC ("This PC", or `127.0.0.1` typed) now
  connect to the host's PC instead of trying `127.0.0.1` on their own; they reach it the same way as "On my PC".
- With a VPN client in TUN mode on (for example Happ), the HAULNET tab showed every server at 1 ms and
  ranked them at random: such a client answers pings itself. Haulnet now notices this and shows the time the server
  takes to answer through the VPN instead; a server without a status endpoint shows a grey dash.
- A long server name on the HAULNET tab no longer runs under the ping: it wraps and shrinks to fit left of it.
- The HAULNET list scrolls right away; before, it could not be scrolled until the Photon Cloud regions had loaded.

## [0.4.3] - 2026-11-18

Bundled LuxonServer: v1.5 (unchanged).

### Changed

- A Haulnet server no longer receives the player's Steam sign-in ticket. The game makes the ticket for its own
  online service; a Haulnet server cannot check it and uses only the Steam ID, so Haulnet now withholds it when
  the game connects to a Haulnet place. Photon Cloud connections are unchanged.

### Fixed

- After a game on "On my PC", the first connection to Photon Cloud no longer times out: the PHOTON CLOUD tab of the
  region page used to stay empty for 10 to 25 seconds, and the voice connection of the next Photon Cloud game had
  the same timeout. Haulnet wrote its own port back over the game's ports for those connections.

## [0.4.2] - 2026-11-18

No changes to how the mod works. Bundled LuxonServer: v1.5 (unchanged).

### Changed

- The READMEs in the packages no longer offer a forwarded port for "On my PC": the Steam invite carries only the
  addresses of the host's PC itself, so a port forwarded on a router is never tried.
- The Thunderstore package is attached to every GitHub release as `Haulnet-<version>-thunderstore.zip`, next to
  the zip for manual install.
- Releases are built by the project's release workflow with a fixed compiler version; the release notes name the
  game version a release was built for.

## [0.4.1] - 2026-11-16

No changes to how the mod works. Bundled LuxonServer: v1.5 (unchanged).

### Added

- The packages carry the license notices of the libraries inside the bundled LuxonServer binary
  (`server/LuxonServer-THIRD_PARTY_NOTICES.txt`).

### Changed

- The README files in the packages are updated: Windows only, how to install, and what the region page shows
  for a server that does not answer. The store README says that the code is written with AI assistance and
  tested in the game, and what Haulnet sends where.

## [0.4.0] - 2026-11-16

First public release (GitHub). Release notes as published: https://github.com/haulnet/haulnet-repo/releases/tag/v0.4.0

### Added

- One place to choose where to play: the game's region page gets two tabs, HAULNET and PHOTON CLOUD (the
  game's regions, unchanged; the last tab is remembered). HAULNET lists your own places first: "On my PC",
  "Server by address" (`host[:port]`, Ctrl+V pastes), a haulnet-server running on this PC, your saved and recent
  servers; then Haulnet servers (official and community) by city from the public server list (with ping; Haulnet
  picks a working, compatible server of the city).
- Host a game "On my PC", like Minecraft's "Open to LAN": enter the UDP port (last one prefilled, 27000 by
  default), a Photon-compatible server (LuxonServer) runs inside your game on that port and the next two, and the
  lobby shows them. It stops when you return to the main menu.
- Play on any Haulnet server, private or public: invites and "Join game" in Steam lead friends to the same
  server; public games use the game's own random matchmaking and server list on that server.
- Friends follow the host automatically: the Steam invite carries the host's addresses (local network, VPN
  adapters such as Radmin or WireGuard, IPv6, internet); Haulnet checks which one answers and connects there,
  including voice chat. Nothing to configure before or after.
- Lobby status line: "Haulnet · on your PC · UDP 27000-27002" for the host, or which host address a friend uses.
- Out of the box the game plays through Photon Cloud exactly as without the mod.
- Lobby password, kick and ban work in Haulnet games: the host's mod enforces what Photon Cloud does on
  its servers, with clear "wrong password" and "banned" messages.
- Plain messages instead of "Disconnected: ExceptionOnConnect": wrong address or port, name not found, server
  full, no answer from the server or from the host's PC (with the addresses and port tried), port already in
  use. The host sees which friend got no answer. No guesses or advice about VPNs or networks.
- A server that is about to update (haulnet-server 0.1.0 or later) shows "updating" on the region page, and
  choosing it says the server is updating and to try again in a few minutes, instead of "no server" or "full".
- English, Russian and Ukrainian texts, following the game's language, including the reasons in error messages
  (invalid address, port in use, server stopped); other languages show English. The Back button of the
  "On my PC" and "Server by address" popups uses the game's own translation, so it matches every game language.
  Translations are plain text files that anyone can add to (see README).
- Cities are ordered by quality: the closest and most stable come first. Stability is the
  uptime the public server monitor measured over the last day and week; a server with outages moves down and is
  picked less often inside its city. Without monitor data the order follows ping alone.

[Unreleased]: https://github.com/haulnet/haulnet-repo/compare/v0.5.0...HEAD
[0.5.0]: https://github.com/haulnet/haulnet-repo/compare/v0.4.3...v0.5.0
[0.4.3]: https://github.com/haulnet/haulnet-repo/compare/v0.4.2...v0.4.3
[0.4.2]: https://github.com/haulnet/haulnet-repo/compare/v0.4.1...v0.4.2
[0.4.1]: https://github.com/haulnet/haulnet-repo/compare/v0.4.0...v0.4.1
[0.4.0]: https://github.com/haulnet/haulnet-repo/releases/tag/v0.4.0

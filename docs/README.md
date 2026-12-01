# Documentation

## Guides: playing

- [Play on your own PC](guide/play.md): RO3Emu.exe, its commands, what it changes in the game folder
- [Play with friends and host a server](guide/hosting.md): Windows and Linux hosting, ports, backups, hardware
- [What works](features.md): every playable system
- [For developers](development.md): running from source, layout, tests, releases
- [Architecture](architecture.md): module map, message pipeline, threading, persistence, and [architecture decisions](decisions/)

## Guides: running a server

- [Web panel](guide/panel.md): the built-in website for players and admins (port 5381), bans, nginx and https
- [GM access](guide/gm-access.md): who may use GM commands (`Ro3Emu:GmAccounts`)
- [GM panel](guide/gm-panel.md): what each button of the client's GM panel does
- [Open content](guide/open-content.md): every feature the client can show is playable (`Ro3Emu:OpenContent`)
- [Bug reports](guide/feedback.md): the in-game Feedback button and `/bug`, and how to read the reports
- [Launcher and patch repository](guide/launcher.md): hosting the client for your players
- [Tests](guide/testing.md): content tests on your exported data, rule tests on the invented fixture that CI runs
- [Config tables](guide/config-tables.md): the typed views of the client's tables and the startup check of the export
- [Security model](systems/security.md): what the server exposes, what it trusts, and how to report a vulnerability
- [Account bans](systems/account-bans.md): the `account_ban` table, how the web panel bans and where the server checks it
- [Anti-cheat](systems/anticheat.md): what the server refuses from a modified client ([audit](research/anticheat-audit.md))
- [Graphics enhancer](guide/graphics-enhancer.md): the optional client rendering upgrade (off by default)

## Systems: how each part is implemented

| Area | Notes |
|---|---|
| Combat and skills | [monster AI](systems/monster-ai.md) · [skill protocol](systems/skill-protocol.md) · [buffs and resources](systems/skill-buffs.md) · [skill growth](systems/skill-growth.md) · [remaining skill messages](systems/skills-rest.md) · [totem effects](systems/totem-effects.md) |
| Character and items | [levelling from Lv 20 to 40](systems/leveling.md) · [Astral Level (Paragon)](systems/paragon.md) · [Starshatter ritual](systems/starshatter.md) · [title ranks](systems/titles.md) · [equipment grids](systems/equipment.md) · [equipment affixes](systems/equipment-affixes.md) · [build presets](systems/genre.md) · [wardrobe](systems/wardrobe.md) · [mounts and totems](systems/mount-totem.md) |
| Pets | [pets](systems/pet.md) · [ordinary guardian skills](systems/pet-guardian-skills.md) · [pets in the world](systems/pet-world-follow.md) · [tower companions and Bonus Time](systems/tower-pets-afk.md) |
| Life jobs | [life jobs and production](systems/lifejob.md) · [gathering](systems/gathering.md) |
| Social | [Tavern](systems/tavern.md) |
| World look | [optional night look](systems/night-cycle.md) |
| Economy | [gift codes](systems/gift-codes.md) · [currency redemption and paid products](systems/shop-currency.md) · [trade and stalls](systems/trade-stalls.md) · [auctions](systems/auction.md) · [mail](systems/mail.md) · [durable activity settlement](systems/durable-settlement.md) |
| Guilds | [guilds](systems/guild.md) · [territory wars](systems/territory-wars.md) · [escort and guild trading](systems/territory-escort.md) |
| Instances | [dungeons](systems/dungeon.md) · [story dungeon inventory](systems/dungeon-inventory.md) |
| Activities | [overview](systems/activities.md) · [timed activities](systems/activities-timed-events.md) · [Survivor Battle in the match](systems/survivor-battle.md) · [adventures](systems/activities-adventures.md) · [battle pass and month card](systems/activities-battlepass-monthcard.md) · [guild campfire](systems/activities-guild-campfire.md) · [lottery](systems/activities-lottery.md) · [leaderboard rewards](systems/leaderboard-rewards.md) |

## Research: client evidence

- [World core](research/world-core-evidence.md) · [world effects](research/world-effects-evidence.md) · [NPC interaction](research/world-interaction-evidence.md) · [role operations](research/world-role-operations-evidence.md) · [social](research/world-social-evidence.md) · [MG_Common](research/world-common-evidence.md)
- [Activities census](research/activities-evidence.md) · [season page](research/season-page-evidence.md) · [season refine](research/season-refine-evidence.md) · [equipment rating](research/equipment-rating-evidence.md) · [card presentation](research/card-presentation-evidence.md)
- [Pet guardian skills and reactive effects](research/pet-skills-evidence.md)

Citations such as `re/clientB/lua-src/Logic/...lua:123` point into your own decompiled client (see the main
[running from source](development.md#running-from-source)); `MG_*.proto` files are in `src/Ro3Emu.Server/Protos/romsg/`.
Behaviour the client cannot prove is marked *(inferred)*.

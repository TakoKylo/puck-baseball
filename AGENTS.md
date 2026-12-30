# AGENTS.md

Concise guidance for coding agents working in this repo.

## Project

`puck-baseball` is a Puck mod that adds a `baseball` game mode with its own stadium. Running and the bots are modelled on Roblox HCBB, without stealing; the rules are listed in `CLAUDE.md`. It must change nothing while another mode is played. Puck is Unity/Netcode-based, mouse + keyboard only.

Authoritative references:
- Decompiled Puck source: `C:\Users\kyle\Developer\PuckMods\Puck\`
- Template/reference mod: `C:\Users\kyle\Developer\PuckMods\de_dust_2\`
- SDK libs: `C:\Users\kyle\Developer\PuckMods\TemplateMod\libs\`

## Build And Test

Fast regression gate, preferred before handoff:

```powershell
.\tools\regression_check.ps1
```

Useful variants:

```powershell
.\tools\regression_check.ps1 -SkipBuild
.\tools\regression_check.ps1 -ScanLogs
.\tools\regression_check.ps1 -CompileOnly
```

Runtime smoke test when server behavior changed (the server needs `"gameMode": "baseball"`):

```powershell
.\tools\autonomous_smoke.ps1
```

The default regression check builds and deploys into the Puck install. `-CompileOnly` only compiles, `-SkipBuild` only checks the source. Plain builds deploy too:

```powershell
dotnet build puck-baseball.csproj --verbosity quiet
dotnet build puck-baseball.csproj -c Client --verbosity quiet
dotnet build puck-baseball.csproj -c Server --verbosity quiet
```

Do not edit `puck-baseball.csproj` unless explicitly asked. Debug/default build deploys the same DLL to client and server; use runtime server/client guards where possible.

## Logs

Check logs yourself when debugging:
- Client: `C:\Program Files (x86)\Steam\steamapps\common\Puck\Logs\Puck.log`
- Server: `C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Logs\Puck.log`

Use `[puck-baseball]` in logs.

## Source Map

- `src/Plugin.cs`: entry point, registers the game mode.
- `src/Shared/BaseballMode.cs`: starts and stops all systems with the mode.
- `src/Client`: UI (position select, board with score and pitch clock, matchup, play feed, tips, result splash, debug menu), the scenes between plays and client-only patches.
- `src/Server`: rules and AI - game mode, when scenes are shown, ball, strike zone, batting, foul/fair, runners, bots, air catches, debug/admin commands, bot fill/cleanup.
- `src/Shared`: stadium, positions, spawn points, inning/at-bat state, audio, network protocols, mode switching.
- `assets/sounds`: announcer/SFX assets.
- `tools/regression_check.ps1`: automated regression harness.
- `tools/autonomous_smoke.ps1`: dedicated-server diagnostic smoke runner.

## High-Risk Rules

- Never subscribe to `Event_OnBluePlayerPositionsSet` or `Event_OnRedPlayerPositionsSet`; they can cause dependency loops.
- `PlayerPosition` objects are scene NetworkBehaviours; do not instantiate them. Outfield slots are local-only visuals.
- `Stick.BladeHandlePosition` is the blade/shaft joint, not the tip.
- Bot batter swings should drive `PlayerInput.StickRaycastOriginAngleInput`, not kinematically shove the stick blade.
- Warmup must not run pitch, strike/ball, foul, or zone resolution.
- Catcher is goalie only while that team is defending; warmup/batting catcher should be attacker.
- Normal force/tag/fly outs use `youreout/out`; only strike three uses `batterout`.
- Before committing, run the regression harness. Do not commit before the user has tested gameplay unless explicitly asked.

## Gameplay Constants

Key field points:
- Home: `(-0.257, 0.150, 0.253)`
- Mound ball: `(-13.576, 0.500, 13.581)`
- Pitcher spawn: `(-13.020, 0.650, 15.610)`
- 1B: `(-0.665, 0.150, 26.530)`
- 2B: `(-27.081, 0.150, 27.071)`
- 3B: `(-26.526, 0.150, 0.674)`
- Strike zone center: `(-0.474, 1.518, 0.540)`, Y rot `-44.87`, scale `(1.65, 2.98, 1)`

Foul territory is `X >= home.x OR Z <= home.z`.

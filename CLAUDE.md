# CLAUDE.md

Concise guidance for Claude Code in this repo.

## Project

`puck-baseball` is a Unity/Netcode Puck mod that implements Wii Baseball-style gameplay in a custom stadium.

References:
- Decompiled Puck source: `C:\Users\kyle\Developer\PuckMods\Puck\`
- Reference mod: `C:\Users\kyle\Developer\PuckMods\de_dust_2\`
- SDK libs: `C:\Users\kyle\Developer\PuckMods\TemplateMod\libs\`

## Required Checks

Run the regression harness before handoff:

```powershell
.\tools\regression_check.ps1
```

Options:

```powershell
.\tools\regression_check.ps1 -SkipBuild
.\tools\regression_check.ps1 -ScanLogs
.\tools\regression_check.ps1 -DeployBuild
```

Run the dedicated-server smoke test when runtime server behavior changed:

```powershell
.\tools\autonomous_smoke.ps1
```

Default is compile-only and does not deploy into Puck. Deploy manually only when needed:

```powershell
dotnet build puck-baseball.csproj --verbosity quiet
dotnet build puck-baseball.csproj -c Client --verbosity quiet
dotnet build puck-baseball.csproj -c Server --verbosity quiet
```

Do not modify `puck-baseball.csproj` unless explicitly asked.

## Logs

- Client: `C:\Program Files (x86)\Steam\steamapps\common\Puck\Logs\Puck.log`
- Server: `C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Logs\Puck.log`

Read logs proactively when debugging. Prefix mod logs with `[puck-baseball]`.

## Map

- `src/Plugin.cs`: entry point + Harmony setup. Initialize/Shutdown is split into shared / `#if !CLIENT_BUILD` / `#if !SERVER_BUILD` blocks.
- `src/Client/*` (`#if !SERVER_BUILD`): all UI — ResultSplashUI, ScoreCountUI, PositionSelectUI, PitchClockUI, DebugMenu, DiveInput, MinimapHidePatch.
- `src/Server/*` (`#if !CLIENT_BUILD`): server-only managers and patches — BallManager, BallAirCatchWatcher, BallAudioCollisionWatcher, BotAIManager, StrikeZone, FoulDetector, ZoneDetector, BaseRunnerTracker, PitchRecorder, SwingDetector, DiveServer, BaseballDiagnostics, BenchPlayerPosePatch, PuckSpawnPatch, DebugCommandHandler. Also the Server halves of partial managers: `AtBatManager.Server.cs`, `PositionManager.Server.cs`.
- `src/Shared/*`: data, protocol constants, shared state, and the Shared halves of partial managers — AtBatManager (state + client receiver), PositionManager (state + client receiver), BatterManager, InningManager, SpawnPointManager, BaseballAudioManager, BaseballResultSplash, GameStateManager, StadiumReplacer, PlayerCharacterCleanup, CrowdPatches, NetworkBoundsPatches, StickPositionerAudioPatch, ToasterPerformanceCompat, GameChat, PuckApiCompat, BaseballSpawnDiagnostics.
  - Protocols: `DebugProtocol`, `DiveProtocol`, `PitchClockProtocol`, `PositionProtocol` (constants inside `PositionManager`) — message-name strings that both sides reference without crossing the folder boundary.
  - `ServerHooks`: tiny delegate table that lets Shared-folder code call into server-only systems (RespawnBall, IsLiveRunner, ApplyRoleForHalf, etc.) safely; Client builds keep the defaults and the calls become no-ops.
  - `BotIdentity`, `ZoneType`: small Shared helpers extracted from previously-coupled server files.
- `tools/regression_check.ps1`: regression harness (reads Server/ and Shared/ together for partial-class assertions).
- `tools/autonomous_smoke.ps1`: dedicated-server diagnostic smoke runner.

### Build conventions

| Configuration | Symbols | Includes |
|---|---|---|
| Debug / Release (bundled) | none | Client/ + Server/ + Shared/ — one DLL ships to both deploy targets |
| Server | `SERVER_BUILD` | Server/ + Shared/ (Client/ excluded by `#if !SERVER_BUILD` at top of each file) |
| Client | `CLIENT_BUILD` | Client/ + Shared/ (Server/ excluded by `#if !CLIENT_BUILD` at top of each file) |

New files must follow this convention: anything in `src/Server/` opens with `#if !CLIENT_BUILD` and closes with `#endif`; anything in `src/Client/` opens with `#if !SERVER_BUILD`. Shared files are unconditional.

## Do Not Regress

- Never listen to `Event_OnBluePlayerPositionsSet` or `Event_OnRedPlayerPositionsSet`.
- Do not instantiate scene `PlayerPosition` NetworkBehaviours.
- Default build deploys one DLL to client/server; use runtime guards. Server-only code must live in `src/Server/` under `#if !CLIENT_BUILD`; client-only UI in `src/Client/` under `#if !SERVER_BUILD`.
- Shared-folder code that needs to poke server-only systems goes through `ServerHooks`, never through a direct Server/ symbol reference.
- Warmup must suppress pitch/strike/ball/foul/zone logic.
- Catcher is goalie only when defending.
- Strike three uses `batterout`; normal outs use `youreout/out`.
- Bot batter must use `StickRaycastOriginAngleInput`, not kinematic blade `MovePosition`.
- Human fielders keep stick control when unlocked.
- Run `.\tools\regression_check.ps1` before final response on code changes.

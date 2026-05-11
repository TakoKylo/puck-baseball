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

- `src/Plugin.cs`: entry point and Harmony setup.
- `src/Client`: UI/debug patches.
- `src/Server/DebugCommandHandler.cs`: debug commands and bots.
- `src/Shared`: stadium, positions, ball, batting, strikes, foul/fair, runners, innings, audio, AI, diving, catches.
- `tools/regression_check.ps1`: regression harness.
- `tools/autonomous_smoke.ps1`: dedicated-server diagnostic smoke runner.

## Do Not Regress

- Never listen to `Event_OnBluePlayerPositionsSet` or `Event_OnRedPlayerPositionsSet`.
- Do not instantiate scene `PlayerPosition` NetworkBehaviours.
- Default build deploys one DLL to client/server; use runtime guards.
- Warmup must suppress pitch/strike/ball/foul/zone logic.
- Catcher is goalie only when defending.
- Strike three uses `batterout`; normal outs use `youreout/out`.
- Bot batter must use `StickRaycastOriginAngleInput`, not kinematic blade `MovePosition`.
- Human fielders keep stick control when unlocked.
- Run `.\tools\regression_check.ps1` before final response on code changes.

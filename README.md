# puck-baseball

A baseball game mode for [Puck](https://store.steampowered.com/app/2994020/Puck/): physics baseball in a custom stadium, played with mouse and keyboard. Running, stealing and the bots are modelled on Roblox HCBB.

## Playing

Server and players need the mod. Set `"gameMode": "baseball"` in the server's `server_config.json`, or use a mod that can switch modes at runtime. With any other mode the mod changes nothing.

The server writes `baseball_game_mode_config.json` the first time. `innings` is the length of a match (9; a tie goes to extra innings), `phaseDurationMap` holds the warmup and break times.

## Prerequisites

- Puck client
- Puck Dedicated Server for hosting/testing
- .NET SDK
- Puck mod template libs at `C:\Users\kyle\Developer\PuckMods\TemplateMod\libs\`

## Quality Gate

Run the regression harness before handing off code changes:

```powershell
.\tools\regression_check.ps1
```

It checks source-level regressions, required sound assets and forbidden hooks, then builds and **deploys into the live game install**. Use `-CompileOnly` or `-SkipBuild` to leave the install alone.

Useful options:

```powershell
.\tools\regression_check.ps1 -SkipBuild
.\tools\regression_check.ps1 -ScanLogs
.\tools\regression_check.ps1 -CompileOnly
```

For an end-to-end dedicated-server smoke test:

```powershell
.\tools\autonomous_smoke.ps1
```

That script builds/deploys, restarts the dedicated server, waits for the mod diagnostics
heartbeat, requests `diag_all`, scans the server log, then stops the server unless
`-KeepServer` is passed. The server must be set to `"gameMode": "baseball"`.

## Building

Normal builds deploy the DLL and assets into Puck plugin folders:

```powershell
dotnet build puck-baseball.csproj --verbosity quiet
dotnet build puck-baseball.csproj -c Client --verbosity quiet
dotnet build puck-baseball.csproj -c Server --verbosity quiet
```

Output paths:
- Client: `C:\Program Files (x86)\Steam\steamapps\common\Puck\Plugins\puck-baseball\`
- Server: `C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Plugins\puck-baseball\`

## Repo Structure

```text
src/
  Plugin.cs                  # Entry point, registers the game mode
  Client/                    # UI and client patches
  Server/                    # Rules, bots, debug/admin commands
  Shared/                    # Stadium, positions, inning state, audio, mode switching
assets/
  stadium.bundle             # Custom stadium AssetBundle (includes world-space scoreboard)
  puckbaseball_ui.bundle     # HUD and result splash UI
tools/
  regression_check.ps1       # Automated regression harness
  autonomous_smoke.ps1       # Dedicated-server diagnostic smoke runner
```

## Gameplay Features

- Full 9-inning game with outs, balls, strikes, walks, fair/foul detection
- Free base running: leads, steals, pickoffs, force and tag outs, double plays, tagging up, overrunning first
- Home runs and ground rule doubles
- Players choose their position and stand where they like in the field
- Bot AI: pitching, fielding, base running, and batting
- On-screen count: balls, strikes, outs, occupied bases, batting team and runs
- A throw too weak to be a pitch goes back to the mound
- World-space scoreboard rendered as stadium geometry
- Single real-player support: bots fill the pitcher and the outfield on both teams

### Bot Runners and Fielders

- **Stealing**: a bot may go for 2B or 3B on any pitch (10% / 4%, more without a catcher) and only turns back if the ball is already waiting
- **Extra bases**: runners compare their time to the next base with the defence's
- **Fly balls**: runners wait on the base if the ball can be caught, and go when it can't
- **Fielding**: the fielder who can have the ball first goes for it, another covers the base, and throws go to where an out is possible

### Bot Batter AI

Bot batters have zone awareness and realistic variability:

- **Pitch recognition** — bots ignore pitches beyond 1.5× the zone radius; borderline pitches are chased ~60% of the time at the edge, tapering to 0% at the limit
- **Miss system** — center pitches miss ~20% of the time, rising to ~55% at the zone edge
- **Hit variation** — randomized horizontal spray (±38°), loft (grounder to fly ball), and exit speed (70–115% of base)

## Logs

- Client: `C:\Program Files (x86)\Steam\steamapps\common\Puck\Logs\Puck.log`
- Server: `C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Logs\Puck.log`

## Notes

- `AGENTS.md` / `CLAUDE.md` contain concise agent instructions. `CLAUDE.md` also lists the game rules.

# puck-baseball

A Wii Baseball-style mod for [Puck](https://store.steampowered.com/app/2994020/Puck/): physics baseball in a custom stadium, played with mouse and keyboard.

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

It checks source-level regressions, required sound assets, forbidden hooks, and a compile-only build. It does not deploy into the live game install by default.

Useful options:

```powershell
.\tools\regression_check.ps1 -SkipBuild
.\tools\regression_check.ps1 -ScanLogs
.\tools\regression_check.ps1 -DeployBuild
```

For an end-to-end dedicated-server smoke test:

```powershell
.\tools\autonomous_smoke.ps1
```

That script builds/deploys, restarts the dedicated server, waits for the mod diagnostics
heartbeat, requests `diag_all`, scans the server log, then stops the server unless
`-KeepServer` is passed.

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
  Plugin.cs                  # Entry point and Harmony setup
  Client/                    # Debug UI and client patches
  Server/                    # Debug/admin commands
  Shared/                    # Baseball gameplay, audio, AI, physics helpers
assets/
  stadium.bundle             # Custom stadium AssetBundle (includes world-space scoreboard)
  puckbaseball_ui.bundle     # HUD and result splash UI
tools/
  regression_check.ps1       # Automated regression harness
  autonomous_smoke.ps1       # Dedicated-server diagnostic smoke runner
```

## Gameplay Features

- Full 9-inning game with outs, balls, strikes, walks, fair/foul detection
- Base running with force outs and tag outs
- Bot AI: pitching, fielding, base running, and batting
- World-space scoreboard rendered as stadium geometry
- Single real-player support — bots auto-fill both teams on FaceOff

### Bot Batter AI

Bot batters have zone awareness and realistic variability:

- **Pitch recognition** — bots ignore pitches beyond 1.5× the zone radius; borderline pitches are chased ~60% of the time at the edge, tapering to 0% at the limit
- **Miss system** — center pitches miss ~20% of the time, rising to ~55% at the zone edge
- **Hit variation** — randomized horizontal spray (±38°), loft (grounder to fly ball), and exit speed (70–115% of base)

## Logs

- Client: `C:\Program Files (x86)\Steam\steamapps\common\Puck\Logs\Puck.log`
- Server: `C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Logs\Puck.log`

## Notes

- `TESTING.md` contains manual test flows and regression harness details.
- `AGENTS.md` / `CLAUDE.md` contain concise agent instructions.
- `MECHANICS.md` tracks broader gameplay scope.

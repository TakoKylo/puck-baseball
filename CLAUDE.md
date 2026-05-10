# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

This is a mod for **Puck**, a Unity physics-based hockey game (mouse + keyboard only). The mod replaces the hockey rink with a baseball stadium and replicates **Wii Baseball** mechanics within Puck's physics engine.

Reference mod for project setup and patterns: `C:\Users\kyle\Developer\PuckMods\de_dust_2\`

## Building

The `.csproj` mirrors de_dust_2's setup — targets net4.8, references `../TemplateMod/libs/*.dll`, and auto-deploys on build.

**Deploy to both client and server:**
```
dotnet build puck-baseball.csproj --verbosity quiet
```

**Deploy to client only:**
```
dotnet build puck-baseball.csproj -c Client --verbosity quiet
```

**Deploy to server only:**
```
dotnet build puck-baseball.csproj -c Server --verbosity quiet
```

Output is auto-copied on build:
- Client: `C:\Program Files (x86)\Steam\steamapps\common\Puck\Plugins\puck-baseball\`
- Server: `C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Plugins\puck-baseball\`

**Important:** The default `dotnet build` (Debug config) does NOT define `SERVER_BUILD`, so the same DLL is deployed to both folders. Client-only systems are guarded at runtime with `IsServer && !IsClient` checks, not preprocessor guards. Never modify the `.csproj` without explicit user instruction.

## Log File Locations

- **Client**: `C:\Program Files (x86)\Steam\steamapps\common\Puck\Logs\Puck.log`
- **Server**: `C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Logs\Puck.log`

Proactively read these logs when debugging issues.

## Code Architecture

### Entry Point

`src/Plugin.cs` — implements `IPuckMod`, initializes all systems in `OnEnable()` and tears them down in `OnDisable()`. Uses `HarmonyLib` for runtime patching.

### Source Layout

```
src/
  Plugin.cs                    # Entry point, wires everything together
  Client/
    DebugMenu.cs               # F8 debug overlay (client-only)
    PositionSelectUI.cs        # Position select UI + Harmony patches
  Server/
    DebugCommandHandler.cs     # Admin commands from debug menu
  Shared/
    StadiumReplacer.cs         # Replaces hockey rink with baseball stadium
    SpawnPointManager.cs       # Field positions, bench, batter box, camera
    PositionManager.cs         # Tracks which baseball position each player claimed
    CrowdPatches.cs            # Blocks spectator spawning
    NetworkBoundsPatches.cs    # Fixes NGO position encoding for larger field
    BaseballGameMode.cs        # Blocks hockey goal scoring, freezes timer
    BallManager.cs             # Owns the single game ball (puck), pitch firing
    BatterManager.cs           # Lineup tracking, batter box/bench teleport, rotation
    AtBatManager.cs            # Ball/strike count, strikeout, walk logic
    StrikeZone.cs              # OBB strike zone detection, deflection detection
    SwingDetector.cs           # Stick angular velocity → swing, contact detection
    FoulDetector.cs            # Fair/foul ball geometry after contact
    BaseRunnerTracker.cs       # Base touching progress, run scoring
    InningManager.cs           # Inning/half/outs/score state, network sync
    PuckSpawnPatch.cs          # Blocks default puck spawning (we own it)
    GameChat.cs                # Server_SendSystemChatMessage wrapper
assets/
  stadium.bundle               # Unity AssetBundle (custom baseball stadium)
  sounds/                      # Wii Baseball announcer audio clips
blender/                       # Blender source files
```

### Key Field Coordinates

All from `spawn_points.json` (extractor script):

| Location | Position |
|---|---|
| Home plate | (-0.257, 0.150, 0.253) |
| Pitcher's mound | (-13.576, 1.289, 13.581) |
| Batter's box (RH) | (-0.983, 0.895, -0.462) |
| 1B bag | (-0.665, 0.150, 26.530) |
| 2B bag | (-27.081, 0.150, 27.071) |
| 3B bag | (-26.526, 0.150, 0.674) |
| Strike zone center | (-0.474, 1.518, 0.540), rot Y=-44.87°, scale (1.65, 2.98, 1) |

Foul lines are axis-aligned from home plate: left foul goes pure -X, right foul goes pure +Z. Foul territory: `X >= home.x OR Z <= home.z`.

### Baseball Game Flow

1. **FaceOff phase** → `BallManager` spawns puck at mound; `BatterManager` teleports first batter to box, rest to bench
2. **Pitcher shoots puck** → `StrikeZone` opens pitch window (4s timeout)
3. **Pitch resolves** as:
   - Strike (looking): ball entered zone, no swing → `AtBatManager.OnStrike(false)`
   - Strike (swinging): swing detected, no contact → `AtBatManager.OnStrike(true)`
   - Ball: pitch missed zone, no swing → `AtBatManager.OnBall()`
   - Contact: swing + ball within 4 units of blade → `StrikeZone.OnHit()`
   - Deflection (no swing): stick position-delta change >30° → `FoulDetector.StartBallInPlay()`
4. **After contact**: `FoulDetector` watches ball until landing (y ≤ 0.8, dist > 3)
   - Fair: `AtBatManager.OnFairHit()` → reset count, `BatterManager.AdvanceBatter()`
   - Foul: `AtBatManager.OnFoulBall()` → conditional strike (max 2 via fouls), respawn
5. **3 strikes** → `InningManager.Server_AddOut()` → `BatterManager.AdvanceBatter()`
6. **3 outs** → `InningManager.AdvanceHalfInning()` → `BatterManager.SetupHalfInning()` for new batting team
7. **Base running** → `BaseRunnerTracker` checks proximity to bags every 0.1s
8. **Run scores** → `InningManager.Server_AddRun()`

### Client/Server Split

The default build deploys one DLL to both. Client-only patches use runtime guards:
```csharp
if (NetworkManager.Singleton?.IsServer == true && NetworkManager.Singleton.IsClient == false) return true;
```
This prevents client UI patches from running on the dedicated server without breaking host mode.

### Known Gotchas

- `Event_OnBluePlayerPositionsSet` and `Event_OnRedPlayerPositionsSet` are dependency events in Puck's `EventDependencyTrigger` system — subscribing to them causes an infinite loop. Never add listeners to those events.
- Position slot expansion (6→9) runs client-only in `OnLevelStarted` via Traverse on the private backing list. Calling `SetBluePositions()` fires the event and causes the same loop.
- `PlayerPosition` objects are scene-placed NetworkBehaviours — `Instantiate()` on them causes `GlobalObjectIdHash` conflicts in NGO. The 3 outfield slots are local-only GameObjects without NetworkObject.
- `Stick.BladeHandlePosition` is the blade/shaft joint, NOT the tip. Hit detection uses `HIT_RADIUS = 4.0f` to cover the blade face.

### Harmony Patches

Applied via `harmony.PatchAll()` in `Plugin.OnEnable()`. Currently 12 patches applied. Log patched methods on startup to verify. All patches must be unpatchable via `harmony.UnpatchSelf()` in `OnDisable()`.

## Development Workflow

1. Break tasks into steps, present plan to user
2. Implement one step
3. User tests in-game, confirms working
4. Commit — **never commit before user tests**
5. If user reports a regression: check `git log` and diff against last working commit

Log extensively (`Debug.Log` with `[puck-baseball]` prefix) — check logs yourself before asking user to diagnose.

## Key References

- `C:\Users\kyle\Developer\PuckMods\de_dust_2\src\Shared\ArenaReplacer.cs` — stadium replacement template
- `C:\Users\kyle\Developer\PuckMods\de_dust_2\de_dust_2.csproj` — csproj template
- `C:\Users\kyle\Developer\PuckMods\TemplateMod\libs\` — Puck mod SDK DLLs
- `C:\Users\kyle\Developer\PuckMods\Puck\` — decompiled Puck game source (authoritative for hooks, classes, events)
- `MECHANICS.md` — full baseball rules scope and implementation steps
- `TESTING.md` — outstanding test cases with exact steps

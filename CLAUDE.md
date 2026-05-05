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

**Never modify the `.csproj` without explicit user instruction.**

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
  Plugin.cs         # Entry point, wires everything together
  Client/           # CLIENT_BUILD only — UI, input handling
  Server/           # SERVER_BUILD only — game mode logic
  Shared/           # Runs on both — arena, physics, patches, managers
assets/
  stadium.bundle    # Unity AssetBundle (custom baseball stadium)
  stadium.glb/.obj  # Source 3D model (Blender export)
blender/            # Blender source files
```

### Stadium Replacement (`src/Shared/StadiumReplacer.cs`)

Mirrors de_dust_2's `ArenaReplacer` pattern:

1. Hooks `Event_OnLevelSpawned` / `Event_OnLevelDestroyed` via `EventManager`
2. On spawn: hides original rink (by name keywords + renderer count), instantiates `stadium.bundle` prefab
3. Captures `PhysicsMaterial` from original Ice/Boards layers before disabling them, applies to stadium colliders
4. Layer assignments: `Ice` layer for the playing surface (ball rolls), `Boards` layer for walls (ball bounces)
5. Restoration: re-enables all hidden renderers/colliders on level destroy

Key difference from de_dust_2: stadium uses a **baseball field** surface instead of ice. The Ice `PhysicsMaterial` still applies to the infield/outfield for ball physics consistency — tune friction values if ball feel is wrong.

### Physics & Collider Setup

Same as de_dust_2: `GetLayerByParentName()` walks the prefab hierarchy to assign Ice/Boards layers by parent name. Name your Blender objects accordingly:
- Objects containing `"board"` → Boards layer (walls, dugouts, foul lines)
- Objects containing `"ice"` (or `"field"` — update keyword) → Ice layer (playing surface)
- Fallback → Ice layer

MeshColliders are auto-added to any `MeshFilter` without an existing collider. Keep `convex = false` for concave stadium geometry.

### Client/Server Split

Use `#if !SERVER_BUILD` / `#if SERVER_BUILD` preprocessor guards matching de_dust_2. UI and input systems are client-only; game mode logic and physics patches run on both or server-only.

### Harmony Patches

Applied via `harmony.PatchAll()` in `Plugin.OnEnable()`. Log patched methods on startup to verify. All patches must be unpatchable via `harmony.UnpatchSelf()` in `OnDisable()`.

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
- Decompiled Puck game DLLs — source of truth for available hooks, classes, and events

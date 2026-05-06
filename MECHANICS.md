# Baseball Mechanics Scope

## Core Concept

Puck baseball uses the existing stick + puck physics unchanged.  
- **Pitcher** shoots the puck toward home plate  
- **Batter** swings their stick to hit the puck  
- **Fielders** physically run to retrieve the puck and throw/carry it to bases  
- **Runners** physically run the bases themselves  

No special input or controls are added — everything is the existing Puck movement and stick swing system.

---

## Roles in a Live Game

| Position | Required | Notes |
|---|---|---|
| Pitcher | Yes | Shoots puck from mound |
| Batter | Yes | Swings at puck at home plate |
| Catcher | Recommended | Retrieves wild pitches / passed balls |
| 1B, 2B, SS, 3B | Optional | Force/tag outs at bases |
| LF, CF, RF | Optional | Retrieve hit balls in outfield |

**Small team handling**: The game must function with as few as 2 players (pitcher vs batter). Empty fielding positions just mean nobody covers that base or zone — the ball rolls free. Bots can fill positions for solo/small-group testing using the existing `fill_bots` debug command.

---

## Game State Machine

```
Warmup
  └─> FaceOff (between pitches — puck spawns at mound)
        └─> Playing (pitch is live — puck in motion)
              ├─> Strike / Ball counted → back to FaceOff
              ├─> Hit → ball in play until out or runner scores / stops
              └─> 3 outs → half-inning over → swap sides
```

InningManager already tracks: inning, half (top/bottom), outs, score.  
BallManager already handles: puck spawn at mound, despawn/respawn.

---

## Mechanics — In Scope

### 1. Strike Zone

- An invisible axis-aligned box collider placed at home plate at batter height
- User will provide exact world coordinates from Unity scene
- Implemented as a trigger collider on the server; puck passing through is detected server-side
- **Ball**: pitch does NOT pass through the zone AND batter does not swing → ball count +1
- **Strike (looking)**: pitch passes through the zone AND batter does not swing
- **Strike (swinging)**: batter swings AND does not make contact with puck (swing-and-miss)
- 4 balls → walk (batter advances to first, runners advance if forced) — *simple version first*
- 3 strikes → strikeout → out recorded

### 2. Swing Detection

- Detect when the batter's stick moves fast enough / far enough to count as a swing
- Source: monitor `Player.Stick` velocity or blade position delta on the server each frame
- Swing window: only active while pitch is live (puck is in motion toward home plate)
- Contact detection: if swing fires and puck is within a radius of the blade → **hit**
- If swing fires and puck is not within radius → **swing and miss**
- "Didn't swing" is the default — only override if swing is detected

### 3. Pitch Sequence

1. `FaceOff` phase begins → BallManager spawns puck at pitcher's mound
2. Pitcher shoots puck (normal stick shot)
3. Server monitors puck trajectory
4. On puck cross strike zone trigger → evaluate ball/strike
5. On contact hit → ball in play
6. On puck stop / out of bounds / caught by catcher → count ball/strike, return to FaceOff

### 4. Ball in Play

After a hit:
- Puck is live — no despawn timer
- Fielders physically chase and retrieve it
- Runners physically run bases
- Ball becomes dead when:
  - A fielder touches (possesses) the puck at a base before runner arrives → force/tag out
  - Runner is hit by the puck directly → tag out
  - Ball goes out of the defined playfield bounds → dead ball (specific rules TBD)
  - All outs recorded or all runners are safe/scored → play ends, return to FaceOff

### 5. Force Outs / Groundouts

- Each base (1B, 2B, 3B, Home) has a trigger zone
- When the puck is inside the base zone **and** a runner is also inside or arriving → out if forced
- "Forced" means runner has no choice but to advance (runner behind them on an occupied base)
- Implementation: server tracks runner positions and base puck positions each frame

### 6. Tag Plays

- If the puck collides with a runner (puck hits the player's character collider) → tag out
- Server detects `OnCollisionEnter` or proximity threshold between puck and runners
- Only valid when the runner is not on a base (safe when touching base trigger)

### 7. Baserunning

- Players run the bases by physically moving their character
- Base order: Home → 1B → 2B → 3B → Home
- Server tracks which bases each runner has touched (trigger zones at each base)
- A runner must touch bases in order — skipping a base means they're not credited
- Run scores when runner touches Home plate trigger after touching all 3 bases

### 8. Out → Inning Transition

- 3 outs → half-inning ends
- InningManager.Server_AddOut() already exists — just needs to be called
- On half-inning end: clear all runners, swap batting/fielding teams, respawn players at positions
- 9 innings (or configurable) → game over — InningManager already handles this

---

## Mechanics — Deferred

| Feature | Notes |
|---|---|
| Flyouts | Fielder catches puck before it bounces → out. Requires bounce detection. |
| Foul balls | Puck lands in foul territory → foul strike (can't strike out on foul). Needs foul line colliders. |
| Home runs | Puck reaches a defined outfield wall zone → automatic run(s). Zone coords TBD. |
| Double plays | Groundout + immediate throw to second before runner arrives. Requires throw detection. |
| Walks (full) | 4 balls → batter to first with runner advancement logic. Basic version first. |
| Pitch variety | Speed tiers, location zones. Out of scope. |
| Replay / highlights | Out of scope. |

---

## Implementation Steps (Ordered)

Each step should be playable/testable before moving to the next.

### Step 1 — Strike Zone + Ball/Strike Counting
- Place strike zone collider at home plate (coordinates TBD from Unity)
- Server detects puck crossing zone trigger
- Track pitch outcome: ball or strike (looking)
- Display ball/strike count in debug menu
- **Test**: pitcher shoots at zone, counts increment correctly

### Step 2 — Swing Detection + Swing/Miss
- Server monitors batter's stick velocity each frame during live pitch
- Detect swing event
- If swing + no contact → strike (swinging)
- If swing + contact → ball in play (no fielding logic yet, just log it)
- **Test**: batter swings at pitch, strike counted; batter swings and hits, "hit" logged

### Step 3 — Strikeout
- Wire InningManager.Server_AddOut() when strike count reaches 3
- Reset count after each at-bat
- **Test**: pitcher strikes batter out 3 times, out counter increments, 3 outs ends half-inning

### Step 4 — Base Triggers + Runner Tracking
- Place trigger zones at 1B, 2B, 3B, Home (coordinates TBD)
- Server tracks which players have touched which bases in the correct order
- Touching Home after all 3 bases → run scored (InningManager.Server_AddRun())
- **Test**: player manually runs all bases, run scores

### Step 5 — Ball in Play + Force Outs
- After a hit, ball is live
- Fielder carries puck to base trigger while runner is forced → out
- **Test**: fielder beats runner to first base after a grounder

### Step 6 — Tag Plays
- Puck collision/proximity with runner while off base → out
- **Test**: fielder throws puck at runner in baseline, out recorded

### Step 7 — Full At-Bat Flow
- Wire up full pitch sequence: FaceOff → pitch → outcome → reset
- Multiple runners, force advancement on walks
- **Test**: full half-inning with multiple batters, 3 outs, inning advances

### Step 8 — HUD / Scoreboard
- Show ball/strike/out count on screen
- Show inning, score
- Likely a world-space UI or IMGUI overlay

---

## Open Questions (To Resolve Before Step 1)

1. **Strike zone coordinates** — user to provide from Unity scene
2. **Base trigger coordinates** — user to provide (or derive from SpawnPointManager positions)
3. **Batter identity** — how does the server know which player is currently batting? Tie to the team's batting slot or detect by proximity to home plate?
4. **Puck "dead ball" boundary** — what world bounds trigger a dead ball? Reuse the existing out-of-play distance from BallManager (90 units)?
5. **Walk advancement logic** — when batter walks, do runners auto-advance or do players have to physically move?

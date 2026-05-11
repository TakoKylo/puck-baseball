# Testing Backlog

## Automated Regression Checks

Run the fast regression harness before handing off small logic/audio/state changes:

```powershell
.\tools\regression_check.ps1
```

or from `cmd.exe`:

```bat
tools\regression_check.cmd
```

Useful options:

```powershell
.\tools\regression_check.ps1 -SkipBuild
.\tools\regression_check.ps1 -ScanLogs
.\tools\regression_check.ps1 -DeployBuild
```

The harness currently checks source-level regressions that do not require launching
Puck: warmup pitch guards, strikeout vs normal-out audio routing, bot batter swing
anti-patterns, catcher role policy, bot cleanup, force/tag out eligibility, minimap
hiding, required sound assets, and a compile-only MSBuild gate. Use `-DeployBuild`
when you explicitly want the normal project build that also copies files into the
client/server plugin folders.

This does not replace in-game testing for physics feel, collision behavior, or visual
animation. It should catch the boring regressions before a server/client launch.

## Autonomous Server Smoke Test

Run this when a change needs a real dedicated-server startup check:

```powershell
.\tools\autonomous_smoke.ps1
```

The smoke runner:

- builds and deploys the mod
- stops any existing Puck Dedicated Server process
- clears the dedicated-server log
- starts `Puck Dedicated Server\Puck.exe`
- waits for `[puck-baseball] Enabled.`
- waits for the diagnostics heartbeat file
- writes a diagnostic request file for `diag_all`
- parses `response.json`
- scans the server log for exceptions and `[diag] ... FAIL`
- stops the server unless `-KeepServer` is passed

Useful options:

```powershell
.\tools\autonomous_smoke.ps1 -NoBuild
.\tools\autonomous_smoke.ps1 -KeepServer
.\tools\autonomous_smoke.ps1 -Scenario catcher_roles
```

## In-Game Diagnostics

Open the debug menu with `F8` and use the `Diagnostics` tab to run server-side
PASS/FAIL checks while a client is connected. Results are logged with `[diag]` in
both the client and dedicated-server logs.

The same diagnostics can be triggered without a client by writing the scenario name to:

```text
%LOCALAPPDATA%\..\LocalLow\NS7\Puck\puck_baseball_diagnostics\request.txt
```

The server writes:

```text
%LOCALAPPDATA%\..\LocalLow\NS7\Puck\puck_baseball_diagnostics\response.json
```

Available scenarios:

- `diag_all` - run every diagnostic.
- `diag warmup_state` - verifies warmup has no live pitch/foul state or bots.
- `diag catcher_roles` - verifies only the defending catcher is goalie.
- `diag bot_cleanup` - verifies bots are gone during warmup or empty server.
- `diag bot_batter_swing` - verifies active bot batters keep normal stick physics.
- `diag ball_state` - verifies the current ball exists and is not in a bad state.

The diagnostics monitor also runs periodically on the server and rate-limits failure
logs, so obvious regressions show up without needing to click the buttons.

---

All tests are designed for **solo testing on a dedicated server** unless noted.  
General setup for every test: start the dedicated server, launch the client, connect with password `Hamster$`.

---

## 1. Server Stability & Join

**What was built:** Dedicated server with puck-baseball mod loaded. Client/server split fixes prevent client-only Harmony patches from running on the server.

**Steps:**
1. Start the dedicated server — wait for `[puck-baseball] Enabled.` in the server log
2. Connect from the client
3. Open the server log and verify there is **no** `EventDependencyTrigger ... Timeout` spam
4. Verify the server log shows exactly **12 patches** applied (not 13 — the old broken `PlayerPositionSlotExpander` was removed)

**Expected server log lines after startup:**
```
[puck-baseball] Total patches applied: 12
[puck-baseball] SpawnPointManager: expanded Blue to 7/8/9 slots
[puck-baseball] SpawnPointManager: expanded Red to 7/8/9 slots
[puck-baseball] SpawnPointManager: moving 9 Red slots
[puck-baseball] SpawnPointManager: moving 9 Blue slots
[puck-baseball] BallManager: baseball spawned at pitcher
```

**If EventDependencyTrigger loop appears:** Check that you are NOT subscribing to `Event_OnBluePlayerPositionsSet` or `Event_OnRedPlayerPositionsSet` anywhere. That was the cause.

---

## 2. Ball Spawns at Pitcher's Mound

**What was built:** `BallManager` initializes and spawns the ball at the pitcher's mound when the game starts.

**Steps:**
1. Connect and let the server reach Warmup phase
2. Start a match via Debug Menu (F8) → Phases tab → **Start Match**
3. Look at the pitcher's mound position (`-13.576, 1.289, 13.581`)

**Expected:** A puck (ball) is sitting on the pitcher's mound.

**If not spawning:** Check server log for `[puck-baseball] BallManager: baseball spawned at pitcher`. If missing, `BallManager.Initialize()` may not be called — check `Plugin.cs`.

---

## 3. Position Selection UI — 9 Circles

**What was built:** Puck's native position select camera is repositioned over home plate facing the outfield. Slots expanded from 6 to 9 on the client. Circles show proper baseball labels.

**Prerequisites:** Connect to server, don't join a team yet.

**Steps:**
1. Join **Blue** team — the position select screen should appear automatically
2. Verify the camera is looking over the baseball field (home plate in foreground, outfield background)
3. Count the circles — there should be **9 total**: `P, C, 1B, 2B, SS, 3B, LF, CF, RF`
4. Verify labels are baseball abbreviations (not hockey: G, C, RW, LW, RD, LD)
5. Click each infield circle (P, C, 1B, 2B, SS, 3B) — player should spawn at that position
6. Click each outfield circle (LF, CF, RF) — player should spawn at that position

**Expected per circle:**
- Infield: uses Puck's native `Client_ClaimPositionRpc` → player spawns at moved slot position
- Outfield: uses our `MSG_CLAIM` fallback → player spawns at outfield spawn coordinate

**If camera is wrong:** Adjust `SelectionCamPos` and `SelectionCamLookAt` in `SpawnPointManager.cs`.  
**If only 6 circles:** `ExpandPositionSlotsToNine()` failed on the client — check client log for `expanded Blue to 7/8/9 slots`.  
**If labels show hockey names (G, C, RW...):** `MoveSlots` rename didn't fire — check `SpawnPointManager.MoveSlots`.

---

## 4. Position Spawning — Player at Correct Location

**What was built:** `SpawnPointManager` moves Puck's `PlayerPosition` slot transforms to baseball field coordinates. Players spawn where their selected position is.

**Steps:**
1. After selecting a position in step 3, open Debug Menu → Info tab
2. Check the `X/Y/Z` coordinates shown for your player body
3. Compare against expected spawn positions:

| Position | Expected Location (approx) |
|---|---|
| P (Pitcher) | -13.6, 1.3, 13.6 |
| C (Catcher) | 1.0, 0.9, -1.0 |
| 1B | -6.0, 0.9, 29.3 |
| 2B | -20.0, 0.9, 30.8 |
| SS | -29.6, 0.9, 17.8 |
| 3B | -29.1, 0.9, 4.3 |
| LF | -60.9, 1.0, 10.3 |
| CF | -35.0, 1.0, 40.0 |
| RF | -10.0, 1.0, 59.8 |

**If spawning at wrong location:** The `SpawnPointManager.Spawns` dictionary has the right coords, but the `MovePlayerPositions()` call may have fired before the slots were populated (0 slots moved). Check the server log timing.

---

## 5. Pitch Test — Speed and Arc

**What was built:** `BallManager.Server_Pitch()` spawns the ball at the pitcher's mound with velocity toward home plate. F7 keybind. Speed=25, AimY=4.5 (tuned values).

**Prerequisites:** Spawn as Catcher (home plate area). Start a match so the game is in Playing phase.

**Steps:**
1. Press **F7** — ball should fire from the mound toward you
2. Verify the ball is **in the air** (not rolling on the ground) when it reaches home plate
3. Verify the speed feels like a realistic pitch (not too slow, not impossibly fast)
4. Press F7 again several times to confirm it consistently respawns and fires

**Expected:** Ball arcs from mound, peaks around 3-5 units height, arrives at roughly shoulder/chest height at home plate.

**If ball hits ground before home plate:** Open Debug Menu → Phases tab → increase **AimY** with the `+` button (in 0.5 increments) and retest.  
**If ball is too high at home plate:** Decrease **AimY**.  
**If speed is wrong:** Adjust **Speed** with `+/-` buttons. Current tuned values are `speed=25, aimY=4.5`.

---

## 6. Swing Detection — Count and Direction Filter

**What was built:** `SwingDetector` detects stick angular velocity ≥ 8 rad/s. Direction filter rejects the backswing using `BladeTargetVelocity` dot product.

**Prerequisites:** Spawn as Catcher. Open Debug Menu → Info tab (visible alongside gameplay).

**Steps:**
1. **Single swing test:** Swing your stick once toward the mound (move mouse in a batting motion) — Debug Menu should show `Total Swings: 1` and `Last Swing: <your name>`
2. **Backswing filter:** After a swing, let the stick return naturally to rest — counter should NOT increment for the return motion. If it does, raise the dot threshold in `SwingDetector.cs` (`< 0.2f` → `< 0.4f`)
3. **No false positives:** Slowly move the stick around without swinging — counter should not increment

**Expected:** Each deliberate batting swing = exactly +1 to Total Swings.

**Tuning in `SwingDetector.cs`:**
- `SWING_THRESHOLD = 8f` — raise if slow movements trigger swings
- `SWING_COOLDOWN = 0.4f` — raise if one swing registers multiple times  
- Dot product threshold `< 0.2f` — raise toward 0.5 to reject more backswing

---

## 7. Strike Zone — Ball vs Strike (Looking)

**What was built:** `StrikeZone` detects the ball entering the OBB at home plate. Resolves as STRIKE (ball passed through zone) or BALL (missed).

**Prerequisites:** Spawn as Catcher. Don't swing for these tests — just observe.

**Steps:**
1. Press F7. Stand still (don't swing). Watch chat.
   - **Expected:** `[STRIKE 1] (looking) — Count: 0-1`
2. Press F7 again. Step to the side so the ball misses the zone entirely. Watch chat.
   - **Expected:** `[BALL 1] Count: 1-1`
3. Repeat to build up counts. After 3 strikes without swinging:
   - **Expected:** `[OUT] struck out! (0-3)` and out counter increments
4. After 4 balls without a strike:
   - **Expected:** `[WALK] Ball 4 — batter takes first`

**If STRIKE fires on a clear miss / BALL fires on a clear hit:** The strike zone geometry may be off. The zone is at `(-0.474, 1.518, 0.54)` rotation `-44.87°` scale `(1.65, 2.98, 1)`. Verify these match your Unity object in the scene.

**If pitch never resolves:** Check that `StrikeZone.Tick()` is called from `BallManager.Update()`. The 4-second timeout should force resolution.

---

## 8. Contact Detection — Hit vs Swing and Miss

**What was built:** During an active pitch, `SwingDetector` measures blade-to-ball distance. ≤ 1.5 units = HIT, > 1.5 = STRIKE (swinging).

**Prerequisites:** Spawn as Catcher. Press F7 to pitch.

**Steps:**
1. **Hit test:** Press F7. Wait for the ball to arrive near you, then swing your stick directly into it. Watch chat.
   - **Expected:** `[HIT] makes contact!` and the `FoulDetector` starts watching the ball (fair/foul resolution will follow — see Test 10)
2. **Swing and miss:** Press F7. Swing well before or after the ball arrives (timing it wrong deliberately). Watch chat.
   - **Expected:** `[STRIKE X] <name> (swinging) — Count: 0-X`
3. Check the server log for `SwingDetector: dist=X.XX` — this shows how close you were. If you're clearly hitting but getting "miss", raise `HIT_RADIUS` from `1.5f`.

**Tuning in `SwingDetector.cs`:**
- `HIT_RADIUS = 1.5f` — raise if you're making contact visually but getting misses

---

## 9. Ball/Strike Count — Debug Menu Display

**What was built:** `AtBatManager` tracks balls and strikes, broadcasts to client, shown in Debug Menu Info tab.

**Prerequisites:** In a match, Debug Menu open on Info tab.

**Steps:**
1. Press F7, let pitch resolve as a ball — Debug Menu should show `Count: 1 balls 0 strikes`
2. Press F7, swing and miss — should show `Count: 1 balls 1 strikes`  
3. Press F7, let pitch go through zone without swinging — should show `Count: 1 balls 2 strikes`
4. Verify chat messages match the count shown in Debug Menu

**Expected:** Count in Debug Menu matches what chat says, updates within ~0.5 seconds of each pitch resolving.

**If count doesn't update on client:** `AtBatManager.Broadcast()` may not be working — check client log for `baseball:AtBatCount` handler registration.

---

## 10. Foul Ball Detection

**What was built:** After contact, `FoulDetector` watches the ball until it lands (y ≤ 0.8 units, distance > 3 from home plate). Cross-product test against foul lines determines fair vs foul.

**Prerequisites:** Spawn as Catcher. Be able to hit the ball consistently (Test 8 passing).

**Steps:**
1. **Fair hit:** Press F7, swing the ball into center/right/left field (between the foul lines)
   - **Expected:** `[HIT] <name> hits it fair! Count was X-X`, count resets to 0-0
2. **Foul ball (0 strikes):** Press F7, deliberately swing the ball backward (toward the backstop) or far to the right/left past the foul lines
   - **Expected:** `[FOUL] <name> — Strike 1. Count: 0-1`, ball respawns at mound, batter stays up
3. **Foul ball (1 strike):** Press F7, hit another foul
   - **Expected:** `[FOUL] <name> — Strike 2. Count: 0-2`
4. **Foul with 2 strikes:** With count at 0-2, hit another foul
   - **Expected:** `[FOUL] <name> — Count stays 0-2` — NO strikeout, batter stays up, ball respawns
5. **Confirm strikeout still works:** After getting to 2 strikes via foul balls, swing and miss a real pitch
   - **Expected:** `[OUT] struck out!` — fouls don't prevent strikeout, only swinging/looking strikes do

**Foul territory directions from home plate:**
- Foul right = hit the ball to the right side of the 1B line (toward the right dugout area)
- Foul left = hit to the left of the 3B line  
- Foul back = hit directly backward (behind you)

**Tuning in `FoulDetector.cs`:**
- `GROUND_THRESHOLD = 0.8f` — if fouls trigger before ball visually lands, raise to 1.2f
- `MIN_TRAVEL_DIST = 3f` — if bunts right at plate trigger foul, raise to 5f
- `FAIR_TIMEOUT = 10f` — if long fly balls resolve too early/late, adjust

---

## 11. Strikeout → Out Counter

**What was built:** `AtBatManager.OnStrike()` calls `InningManager.Server_AddOut()` on the 3rd strike. `InningManager` tracks outs and advances the half-inning at 3 outs.

**Prerequisites:** In a match.

**Steps:**
1. Get 3 strikes (any combination of looking, swinging, or after 0-2 count — no fouls)
   - **Expected chat:** `[OUT] struck out! (0-3)`
   - **Expected:** Out counter in debug info increments
2. Repeat 2 more times (3 outs total)
   - **Expected:** After the 3rd out, the game should advance to the next half-inning
   - Server log: `[puck-baseball] InningManager: half-inning advanced -> inning 1 BOT` (or similar)
3. Verify ball respawns at pitcher's mound for the new half-inning

**If outs don't advance the inning:** `InningManager.Server_AddOut()` may not be reaching `AdvanceHalfInning()`. Check server log for InningManager lines.

---

## 12. Base Runner Tracking

**What was built:** `BaseRunnerTracker` checks real players' positions (not bots) every 0.1s against 2.5-unit sphere triggers at each base. Tracks progress in order: Home → 1B → 2B → 3B → Home. Run scores on completing the circuit.

**Prerequisites:** Be in a match. You'll need to physically run the bases — spawn at Catcher, start a match.

**Steps:**
1. Press F7, hit the ball fair (into fair territory), then **physically run** your character to 1B
   - **Expected chat:** `[BASE] <name> on 1B`
   - **Expected debug info:** `Runners: id:X@1B`
2. Continue running to 2B
   - **Expected chat:** `[BASE] <name> on 2B`
3. Continue to 3B
   - **Expected chat:** `[BASE] <name> on 3B`
4. Run back to home plate
   - **Expected chat:** `[RUN] <name> scores!`
   - **Expected:** `InningManager.Server_AddRun()` called — score updates

**Important:** You must touch the bases **in order**. Running to 2B without touching 1B first won't advance your progress.

**Base locations (run to these coordinates):**
| Base | Location |
|---|---|
| 1B | -5.967, 0.850, 29.337 |
| 2B | -20.040, 0.850, 30.820 |
| 3B | -29.110, 0.850, 4.290 |
| Home | -0.257, 0, 0.253 |

**If chat doesn't fire when you reach a base:** You may be just outside the 2.5-unit radius. Trigger radius can be raised by changing `BASE_RADIUS` in `BaseRunnerTracker.cs`.  
**If bots trigger false `[BASE]` messages:** Check that `DebugCommandHandler.IsFakeClientId()` is correctly filtering them out.

---

## 13. Walk — 4 Balls

**What was built:** `AtBatManager.OnBall()` sends a walk message at 4 balls. No runner advancement yet (deferred to Step 7 in MECHANICS.md).

**Steps:**
1. Let 4 pitches miss the zone without swinging (step away from the plate)
   - **Expected chat:** `[BALL 1]`, `[BALL 2]`, `[BALL 3]`, then `[WALK] Ball 4 — batter takes first`
2. Verify count resets to 0-0 after the walk
3. Verify the batter is NOT out (no `[OUT]` message)

**Known limitation:** No actual runner advancement implemented — the walk is announcement-only for now.

---

## 14. Bot Spawning

**What was built:** Debug menu `fill_bots` command spawns 9 bots per team at their correct field positions, frozen in place.

**Steps:**
1. Open Debug Menu (F8) → Spawning tab → **Fill All Positions (17 bots)**
2. Verify bots appear at all 9 positions for both teams
3. Check server log for `DebugCommandHandler: spawned bot <name>` for each bot

**Expected:** 18 bots total (9 Red + 9 Blue), each frozen at their position. Names like `R_Pitcher`, `B_Catcher`, etc.

**If bots spawn but at wrong positions:** `PositionManager.ForceSetPosition` or `SpawnPointManager.GetSpawnPosition` may have a mismatch. Check server log for `SpawnCharacter: overriding` lines.  
**If fill_bots command gives no response:** Debug command handler may not be registered. Check server log for `DebugCommandHandler: registered command handler`.

---

## 15. Inning Advancement & Score

**What was built:** `InningManager` tracks inning, half-inning, outs, and score. Broadcasts state to clients. Advances to next half-inning at 3 outs, advances inning at end of bottom half, ends game after inning 9.

**Steps:**
1. Get 3 outs in an inning — server log should show `half-inning advanced`
2. Open Debug Menu → Info tab — verify inning number and half (TOP/BOT) are correct
3. Score a run (complete base circuit) — verify score updates in the Puck scoreboard UI
4. Optionally use Debug Menu → Phases → **Next Inning** to skip ahead and test inning 9 game over

**Server log to look for:**
```
[puck-baseball] InningManager: half-inning advanced -> inning X TOP/BOT
[puck-baseball] InningManager: run scored (home=X away=X)
[puck-baseball] InningManager: game over (home=X away=X)
```

---

## 16. Pitch Test Tuning Persistence

**What was built:** `BallManager.PitchSpeed` and `PitchAimY` are live-tunable from the debug menu and persist for the session. Tuned values are `speed=25, aimY=4.5`.

**Steps:**
1. Open Debug Menu → Phases tab — verify **Pitch Test [F7]** button is present with Speed and AimY `+/-` buttons
2. Press F7 — chat response should show `speed=25 aimY=4.5`
3. Click Speed `+` once — chat should show `speed=30`
4. Press F7 — verify ball is faster
5. Reset back to speed=25 if needed

---

## Known Gaps (Not Yet Testable)

These are implemented in MECHANICS.md but not yet built:

| Feature | Step | Notes |
|---|---|---|
| Force outs (fielder at base beats runner) | Step 5 | Needs ball-at-base + runner-at-base detection |
| Tag plays (hit runner with ball) | Step 6 | Needs puck-to-player collision |
| Walk runner advancement | Step 7 | Walk is announced but runner doesn't move |
| HUD / scoreboard overlay | Step 8 | Current display is debug menu only |
| Home runs | Deferred | Zone-based, needs outfield wall zone |
| Double plays | Deferred | Requires force out + throw detection |

---

## Quick Reference — Keyboard Shortcuts

| Key | Action |
|---|---|
| F7 | Fire pitch test |
| F8 | Toggle debug menu |
| P | Open position select UI (if not already open) |

## Quick Reference — Chat Prefixes

| Prefix | Meaning |
|---|---|
| `[STRIKE N]` | Nth strike this at-bat |
| `[BALL N]` | Nth ball this at-bat |
| `[FOUL]` | Foul ball (conditional strike) |
| `[HIT]` | Fair contact, ball in play |
| `[OUT]` | Batter struck out |
| `[WALK]` | 4 balls, batter takes first |
| `[BASE]` | Runner touched a base |
| `[RUN]` | Run scored |
| `[SWING]` | Swing detected outside a live pitch |

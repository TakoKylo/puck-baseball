# Testing Backlog

Things that were implemented but not verified in-game. Test these before building on top of them.

---

## Contact Detection (SwingDetector + StrikeZone)

**What was built:** When a swing fires during a live pitch, blade-to-ball distance determines HIT vs STRIKE (swinging).

**How to test (solo, dedicated server):**
1. Join as Catcher (home plate), start a match
2. Press F7 to pitch
3. **HIT** — swing stick when ball is close → chat: `[HIT] makes contact!`
4. **Strike swinging** — swing when ball is far → chat: `[STRIKE] swings and misses! (dist=X.X)`
5. **Strike looking** — don't swing → chat: `[STRIKE] Ball crossed the zone`
6. **Ball** — step away, don't swing → chat: `[BALL] Ball missed the zone`

**Known tuning needed:**
- `HIT_RADIUS = 1.5f` in `SwingDetector.cs` — if you're clearly hitting the ball but getting "miss", check the dist value in chat and raise accordingly
- Strike zone geometry is correct per Unity inspector but has not been validated in-game

---

## Swing Direction Filter

**What was built:** Swings are only counted if `BladeTargetVelocity` has a positive dot product (≥ 0.2) toward the mound direction, filtering out the backswing.

**How to test:**
- Swing normally → should count once per swing motion
- If forward swing doesn't register, lower the dot threshold in `SwingDetector.SwingDirection` check
- If backswing still double-counts, raise the threshold toward 0.5

---

## BallManager / InningManager Wiring

**What was built:** Both systems now initialize on `Plugin.OnEnable`. Ball spawns at pitcher's mound on game start.

**Known gap:** `InningManager` tracks inning state but nothing calls `Server_AddOut()` or `Server_AddRun()` yet — those wire up in Step 3 (Strikeout) and Step 4 (Base Triggers).

---

## Strike Zone Resolve Timing

**What was built:** Pitch resolves when ball Z passes `StrikeZoneCenter.z - 1.5f` OR after 4-second timeout.

**Potential issue:** Ball may bounce or roll back through the Z threshold, triggering a double-resolve. The `pitchActive = false` guard should prevent this but hasn't been stress-tested.

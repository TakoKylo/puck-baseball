# Autonomous Testing Plan

Goal: give agents observable pass/fail signals for changes that usually require manual server/client testing.

## Testing Layers

1. **Static regression harness**
   - Command: `.\tools\regression_check.ps1`
   - Catches compile errors, forbidden hooks, known source anti-patterns, missing assets, and core routing/state regressions.
   - Runs without launching Puck.

2. **In-mod diagnostics**
   - Server-side runtime assertions log `[puck-baseball] [diag] PASS/FAIL ...`.
   - Debug commands run focused scenario checks from the existing debug command pipe.
   - This is the next best signal after static tests because agents can read logs.

3. **Scripted smoke runner**
   - Command: `.\tools\autonomous_smoke.ps1`
   - Stops existing dedicated server, clears logs, builds/deploys, launches the server, waits for mod startup, runs diagnostic commands through request/response files, scans logs, and exits nonzero on failure.
   - This validates startup, server state, spam, and basic gameplay state without manual play.

4. **Deterministic gameplay scenarios**
   - Add debug commands that set up a controlled world state, run a short sequence, and emit PASS/FAIL.
   - Examples: warmup no pitch, catcher role switch, fill/clear bots, bot batter swing, fly catch out, force/tag out eligibility.

5. **Visual smoke checks**
   - Use fixed cameras and snapshots only for broad visual assertions.
   - Prefer object/world-state assertions over pixel-perfect image comparisons.

## Implemented First

- `BaseballDiagnostics`: runtime invariant checks and command-triggered scenarios.
- File-based diagnostic trigger:
  - `puck_baseball_diagnostics/request.txt`
  - `puck_baseball_diagnostics/response.json`
  - `puck_baseball_diagnostics/heartbeat.txt`
- `tools/autonomous_smoke.ps1`: dedicated-server startup and `diag_all` smoke runner.
- Debug commands:
  - `diag_all`
  - `diag warmup_state`
  - `diag catcher_roles`
  - `diag bot_cleanup`
  - `diag bot_batter_swing`
  - `diag ball_state`
- Debug UI buttons on the Diagnostics tab for quick in-game runs.
- Regression harness guards that diagnostics stay wired.

## Agent Contract

For code changes:

1. Run `.\tools\regression_check.ps1`.
2. If runtime gameplay state changed, run `.\tools\autonomous_smoke.ps1` or the relevant diagnostic commands in-game.
3. If physics/visual feel changed, state exactly what still needs manual validation.

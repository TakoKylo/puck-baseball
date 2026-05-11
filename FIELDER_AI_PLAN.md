# Fielder AI Plan

## Current State

Fielder bots do not currently make defensive decisions. `BotAIManager` handles bot pitching, bot batting, bot runner movement, and lock/unlock rules, but once the ball is in play bot fielders mostly become free bodies with no goal.

The out logic already exists elsewhere:

- `BaseRunnerTracker` awards force outs when the puck reaches a forced base after the fielding team has played it.
- `BaseRunnerTracker` awards tag outs when the puck reaches an unsafe runner after the fielding team has played it.
- `BallManager` tracks `PuckLastTouchedByTeam` and exposes `RegisterStickControl` / `TryRegisterStickPlay`.
- `BallAirCatchWatcher` already handles airborne stick catches for fly outs and fielder-to-fielder pass catches.

The first fielder AI implementation should use these existing systems instead of inventing a separate out path.

## Guiding Rules

- Bot bodies should move through normal `PlayerInput` values so skating, sprinting, stamina, turn radius, drag, and collisions still matter.
- Stick control can be assisted directly because fake clients do not have real mouse/stick input.
- Human players must never be controlled by fielder AI.
- Only fake-client bots on the fielding team are eligible.
- Clear all bot fielder inputs when the play ends, the phase changes, or the chosen bot becomes invalid.
- Keep early versions conservative: one primary fielder first, then base coverage, then throws.

## Phase 1: Ball Pursuit

Goal: make one fielding bot choose the live ball and skate toward it.

Implementation:

- Add fielder pursuit state to `BotAIManager`.
- Run only while `FoulDetector.BallInPlay` or `GameStateManager.CurrentState == BaseballState.InPlay`.
- Choose the nearest eligible fake-client fielder to a predicted ball target.
- Exclude live runners, current batter, batting team, frozen bodies, and protected bot pitcher during the short post-hit protection window.
- Predict target as current ball position plus a small velocity lead.
- Feed movement through the same movement-input style used for runner bots.
- Stop/clear previous fielder input when there is no playable ball.

Test criteria:

- After a batted ball, one bot fielder starts skating toward the ball.
- Other fielders do not all chase at once.
- Bot movement uses normal skating and does not teleport.
- Human players are unaffected.
- Play reset clears bot input.

## Phase 2: Fielding Touch

Goal: when the chasing fielder reaches the ball, use its stick to deliberately play the puck so out logic becomes eligible.

Implementation:

- Add a short `FieldingBall` state when the bot gets within fielding radius.
- Drive the bot stick blade toward the puck with controlled kinematic motion.
- Call `BallManager.RegisterStickControl(stick, "bot-field")` when the bot establishes contact/control.
- Release the stick immediately afterward so it does not stay locked.

Test criteria:

- `PuckLastTouchedByTeam` switches to the fielding team after bot fielding.
- Existing force/tag out checks can fire after bot contact.
- The stick does not remain broken or kinematic after the play.

## Phase 3: Throw Decision

Goal: choose a useful out target.

Needed APIs from `BaseRunnerTracker`:

- Snapshot of live runners.
- Runner last-safe-base lookup.
- Base position lookup.
- Forced runner snapshot already exists via `GetForcedRunners`.

Decision priority:

1. Forced runner at home, if bases loaded.
2. Forced runner at 1B/2B/3B with best estimated time-to-out.
3. Tag attempt on nearest unsafe non-forced runner.
4. Throw to lead base if no clear out exists.

## Phase 4: Throw Mechanics

Goal: move the puck to the selected out target reliably.

First implementation:

- Register bot fielding control.
- Apply a tuned puck velocity toward the target base or runner.
- Use small lift only if terrain snagging is a problem.

Later implementation:

- Drive stick through puck toward the target instead of directly setting puck velocity.

## Phase 5: Base Coverage

Goal: make the defense look intentional and support force outs.

Implementation:

- Primary fielder chases ball.
- Position-specific coverage bots skate to likely bases:
  - first baseman covers 1B
  - second baseman / shortstop cover 2B
  - third baseman covers 3B
  - catcher covers home
  - pitcher covers mound/first/home depending on ball side

## Phase 6: Fly Ball Intercepts

Goal: bots try to catch airborne balls with sticks.

Implementation:

- Estimate catch/intercept point while the ball is airborne and has not touched ground.
- Move nearest eligible fielder to that point.
- Drive stick blade to the ball near intercept.
- Let `BallAirCatchWatcher` award the fly out.

## Phase 7: Pitcher Behavior

Goal: include the pitcher without reviving launch/lock bugs.

Rules:

- Bot pitcher is protected briefly after contact, as currently implemented.
- After protection expires, bot pitcher can chase comebackers or bunts.
- Human pitcher is never controlled.
- Pitcher should usually throw to 1B unless a home force is available.

## Phase 8: Cleanup

Clear all fielder AI state on:

- warmup
- faceoff
- ball respawn
- foul resolution
- play dead
- half-inning advance
- bot/player despawn

Input cleanup must reset move, sprint, stop, slide, lateral, track, and look input for any bot the fielder AI touched.

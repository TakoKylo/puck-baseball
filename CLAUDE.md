# CLAUDE.md

Concise guidance for Claude Code in this repo.

## Project

`puck-baseball` is a Unity/Netcode Puck mod that adds a baseball game mode with a custom stadium. Running and the bots are modelled on Roblox HCBB.

Baseball is a normal Puck game mode called `baseball`: a server plays it when `gameMode` in `server_config.json` says so, and a mode switcher can turn it on and off at runtime. While another mode is played the mod must change nothing.

References:
- Decompiled Puck source: `C:\Users\kyle\Developer\PuckMods\Puck\`
- Reference mod: `C:\Users\kyle\Developer\PuckMods\de_dust_2\`
- SDK libs: `C:\Users\kyle\Developer\PuckMods\TemplateMod\libs\`

## Required Checks

Run the regression harness before handoff. **The default now runs a full build and deploys the DLL to both `Puck\Plugins\puck-baseball\` and the dedicated server.** Don't claim a change is done unless this has been run.

```powershell
.\tools\regression_check.ps1
```

Options:

```powershell
.\tools\regression_check.ps1 -CompileOnly                # fast iteration — DOES NOT deploy
.\tools\regression_check.ps1 -SkipBuild                  # checks only, skip dotnet entirely
.\tools\regression_check.ps1 -ScanLogs                   # also tail client + server logs
.\tools\regression_check.ps1 -DeployRemote                             # iteration loop: push to the Linux test server + restart it
.\tools\regression_check.ps1 -PublishWorkshop                          # release loop: ship to Steam Workshop
```

**Two distinct loops:**

- **Iteration (95% of dev time)**: `-DeployRemote` builds locally + pushes the bundled DLL straight to the remote test server via scp/ssh and restarts `puck@server1`. Bypasses Steam entirely — bits land in seconds.
- **Release (occasional)**: `-PublishWorkshop` uploads the local content folder to the Workshop item. Subscribers pick it up on Steam's schedule.

The deployed DLL is bundled — one DLL for client + server, server-only methods runtime-guard on `IsServer`, client-only UI is inert on the dedicated server.

All settings resolve from environment variables (so they stay out of shell history). Set once persistently via `[Environment]::SetEnvironmentVariable(...)`:

| Variable | Purpose | Default |
|---|---|---|
| `STEAM_LOGIN` | Steam account username (required for `-PublishWorkshop`) | — |
| `STEAMCMD` | Path to `steamcmd.exe` | `C:\steamcmd\steamcmd.exe` |
| `WORKSHOP_VDF` | Path to the workshop `.vdf` | `workshop\puck-baseball.vdf` |
| `PUCK_REMOTE_HOST` | `user@host` for the Linux dev server (required for `-DeployRemote`) | — |
| `PUCK_REMOTE_PATH` | Absolute plugin dir on the Linux server | `/srv/puck/server1/Plugins/puck-baseball/` |
| `PUCK_REMOTE_PASSWORD` | Password for non-interactive deploys (uses PuTTY's `pscp`/`plink`) | unset → falls back to OpenSSH + one prompt |

CLI flags (`-SteamLogin`, `-SteamCmd`, `-WorkshopVdf`, `-RemoteHost`, `-RemotePath`) override env vars.

`-DeployRemote` with `PUCK_REMOTE_PASSWORD` set requires PuTTY (`pscp.exe`/`plink.exe` on PATH — `winget install -e --id=PuTTY.PuTTY`). First time only: run `plink.exe -pw <pw> <host> exit` once to cache the host key. Without `PUCK_REMOTE_PASSWORD`, the script falls back to OpenSSH and prompts once per deploy.

`-DeployBuild` is kept as a silent alias for the default in case old commands or muscle memory still use it.

Run the dedicated-server smoke test when runtime server behavior changed (the server needs `"gameMode": "baseball"`):

```powershell
.\tools\autonomous_smoke.ps1
```

Per-config builds (manual, rarely needed):

```powershell
dotnet build puck-baseball.csproj -c Client --verbosity quiet
dotnet build puck-baseball.csproj -c Server --verbosity quiet
```

Do not modify `puck-baseball.csproj` unless explicitly asked.

## Remote VPS (puck-server)

Host: `root@216.128.157.212` — credentials in `PUCK_REMOTE_HOST` / `PUCK_REMOTE_PASSWORD` env vars.

**Deploy mod** (normal dev loop):
```powershell
.\tools\regression_check.ps1 -DeployRemote
```

**Check service status:**
```powershell
plink.exe -pw $env:PUCK_REMOTE_PASSWORD -batch root@216.128.157.212 "systemctl status puck@server1 --no-pager"
```

**Tail live server logs:**
```powershell
plink.exe -pw $env:PUCK_REMOTE_PASSWORD -batch root@216.128.157.212 "journalctl -u puck@server1 -f --no-pager"
```

**Restart server:**
```powershell
plink.exe -pw $env:PUCK_REMOTE_PASSWORD -batch root@216.128.157.212 "systemctl restart puck@server1"
```

**Update Puck Dedicated Server binary** (when the game updates and the VPS binary is behind):
```powershell
plink.exe -pw $env:PUCK_REMOTE_PASSWORD -batch root@216.128.157.212 "systemctl stop puck@server1 && steamcmd +force_install_dir /srv/puck/server1 +login anonymous +app_update 3481440 validate +quit"
```
Then redeploy the mod with `-DeployRemote`. Check the server buildid via:
```powershell
plink.exe -pw $env:PUCK_REMOTE_PASSWORD -batch root@216.128.157.212 "grep buildid /srv/puck/server1/steamapps/appmanifest_3481440.acf"
```

**When the Puck game updates** — decompile the new client binary, put it in `Puck_B<build>/`, update our code for any API breaks, then update the VPS binary with the command above before deploying.

Plugin dir on VPS: `/srv/puck/server1/Plugins/puck-baseball/`
Server logs on VPS: `journalctl -u puck@server1`

## Logs

- Client: `C:\Program Files (x86)\Steam\steamapps\common\Puck\Logs\Puck.log`
- Server: `C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Logs\Puck.log`

Read logs proactively when debugging. Prefix mod logs with `[puck-baseball]`.

## Map

- `src/Plugin.cs`: entry point. Only registers the game mode (server) and listens for the server's mode (client).
- `src/Shared/BaseballMode.cs`: starts and stops everything else, in order: Harmony patches, stadium, managers, UI. New systems go in its `Parts` list (shared / `#if !CLIENT_BUILD` / `#if !SERVER_BUILD`), and their Shutdown must undo all of their Initialize.
- `src/Client/*` (`#if !SERVER_BUILD`): all UI — ResultSplashUI, ScoreCountUI (moves aside while the game shows a vote), StadiumScoreboard (drawn over the board's picture), BallView (the ball's look and trail), BatView (the batter's bat, only a picture over the stick), BattingView (this player at bat: look, bat held back, the wheel; the yellow line around another batter), PitchInput (the pitcher's button and wheel), PitchView (list of pitches, strike zone, speed), PositionSelectUI, PitchClockUI, DebugMenu, MinimapHidePatch.
- `src/Server/*` (`#if !CLIENT_BUILD`): server-only managers and patches — BallManager, BallBody (the ball's round collider), BallAirCatchWatcher, BallAudioCollisionWatcher, BotAIManager (pitcher, batter, fielders) and `BotAIManager.Runners.cs` (base running), StrikeZone, FoulDetector, ZoneDetector, BaseRunnerTracker, PitchingServer (the ball in the pitcher's hand, throws, breaking pitches), BattingServer (the batter's box, the room around it and the pitch's lane, bat on ball), RunnerGuard (nobody blocks the batter or a runner), PitchRecorder, SwingDetector, BaseballDiagnostics, BenchPlayerPosePatch, DebugCommandHandler. `GameModes` puts baseball in the game's mode list, `BaseballGameMode` answers the game's questions and keeps the hockey rules away, `BaseballConfig` is `baseball_game_mode_config.json`. Also the Server halves of partial managers: `AtBatManager.Server.cs`, `PositionManager.Server.cs`.
- `src/Shared/*`: data, protocol constants, shared state, and the Shared halves of partial managers — AtBatManager (state + client receiver), PositionManager (state + client receiver), BatterManager, InningManager, SpawnPointManager, BaseballAudioManager, BaseballResultSplash, GameStateManager, StadiumReplacer, PlayerCharacterCleanup, CrowdPatches, NetworkBoundsPatches, StickPositionerAudioPatch, GameChat, GameTips (private hints), Pitching (kinds of pitch, the strike zone's shape and the messages, for both sides), Batting (the stance, the room around the plate, the bat in the hands and what it does to a ball, for both sides), PuckApiCompat, BaseballSpawnDiagnostics.
  - Mode switching: `ModeSync` (tells clients which mode is played), `ModeEvents` (game events, unsubscribed when baseball stops), `ModeRunner` (the one object that lives as long as the mod: next-frame calls and ticks).
  - `PuckAccess`: the game's managers, players, pucks and bodies in one place. Look here first after a game update.
  - Protocols: `DebugProtocol`, `PitchClockProtocol`, `PositionProtocol` (constants inside `PositionManager`) — message-name strings that both sides reference without crossing the folder boundary.
  - `ServerHooks`: tiny delegate table that lets Shared-folder code call into server-only systems (RespawnBall, IsLiveRunner, ApplyRoleForHalf, etc.) safely; Client builds keep the defaults and the calls become no-ops.
  - `BotIdentity`, `ZoneType`: small Shared helpers extracted from previously-coupled server files.
- `tools/regression_check.ps1`: regression harness (reads Server/ and Shared/ together for partial-class assertions).
- `tools/autonomous_smoke.ps1`: dedicated-server diagnostic smoke runner.

### Build conventions

| Configuration | Symbols | Includes |
|---|---|---|
| Debug / Release (bundled) | none | Client/ + Server/ + Shared/ — one DLL ships to both deploy targets |
| Server | `SERVER_BUILD` | Server/ + Shared/ (Client/ excluded by `#if !SERVER_BUILD` at top of each file) |
| Client | `CLIENT_BUILD` | Client/ + Shared/ (Server/ excluded by `#if !CLIENT_BUILD` at top of each file) |

New files must follow this convention: anything in `src/Server/` opens with `#if !CLIENT_BUILD` and closes with `#endif`; anything in `src/Client/` opens with `#if !SERVER_BUILD`. Shared files are unconditional.

## Game Rules

Running and the bots follow Roblox HCBB where its rules are known, and normal baseball elsewhere. There is no stealing. All of it runs on the server (`BaseRunnerTracker`, `BallManager`, `FoulDetector`, `BotAIManager`).

- Runners are never frozen. The ball is live from the moment it is on the mound until the play is over; not between plays, nor after a foul.
- Nobody steals. Only a hit lets runners go on (`BaseRunnerTracker.CanAdvance`), from the contact until the play is over. Until then, and while the pitcher throws to a base, they are held within 5.8 m of theirs, and no base counts. A pitch that isn't hit ends right there, whoever is off base. Up to 6 m off a base is a lead, further is going for the next one.
- Pitching is ported from PuckSlapball. Before a pitch the pitcher has the ball at the end of the stick (within 3.5 m of the mound), holds the button, swings and lets go. Bots do the same with a windup, unless there are recorded pitches. Pitchers whose client never sent `PitchProtocol.Hand` (an older version) shoot the ball off the mound.
- Nobody can pitch in the first 3 s after a call or a play, nor in the first 5 s of a new batter (`PitchingServer.SecondsToWait`). Both of them see it count down. Throwing to a base is always fine.
- The strike zone is 1.30 m wide and goes from 0.45 to 1.95 m high (`StrikeZoneShape`, used by the server and drawn by clients). Where the ball first comes past its middle decides, with a quarter of the ball inside. A pitch that touched the ground first is a ball. There is one swing for each pitch (`BattingServer.FollowSwing`). It counts once the bat is 15° past square after a turn of 45°; stopped before that it is a checked swing. One that starts up to 0.2 s after the ball is past the batter is still a swinging strike, but hits nothing: the call waits until that swing has ended.
- The chalk is fair. A fly ball counts where it lands, a ball on the ground where it passes the bases, stops or is touched by a fielder (`FoulDetector`).
- The batter stays in the box, with the steps they took, on strikes, balls, fouls and throws to a base. Only a hit that isn't going foul makes them a runner. `FoulDetector.GoingFoul` works that out at the contact.
- Nobody blocks the batter or a runner: players and the ball go through them (`RunnerGuard`). Tags and outs go by distance.
- No pitches while the sides change (`BallManager.IsBallLive` needs the phase Play).
- Batting (`Batting.cs`): the server holds the batter in the box, with small steps, and works out the contact itself: early or late gives the direction, above or below the ball the loft. The wheel chokes the bat ±0.28 m, which changes what it reaches but not its power. A bat that isn't swung (under 4 m/s) lets the ball through, unless its owner holds the stop key: then it bunts. A right-handed swing is square about 0.11 s after it starts. Bat and ball count where the server has them, whatever the batter's ping: they see both equally late.
- The fence is 100 m away at the lines and 122 m in centre, 3 m high (5 at the lines). The ball has a lot of drag (0.3): 50 m/s off the bat just clears the lines, 45 never does.
- Until the ball is hit nobody gets within 9 m of the plate (`Batting.RoomRadius`), and only the pitcher within 3.5 m of the way from the mound to it. The catcher has a place in there, 4.6 m or more behind the plate and 2.5 m to each side: a stick reaches 2.7 m, and none may get near the bat. Clients draw a yellow line there. A pitch goes through everyone until it is past the plate, then on to the catcher.
- People on the bench and on the bases have no stick. Everyone's seat goes by their position, so no two share one.
- A pitcher can throw to a base instead of pitching (pickoff): with the ball in hand by facing that base, not the plate. Only to a base that has a runner, or else they keep the ball. The count stays as it is. It gets out a runner who is off that base, and lasts 5 s at most.
- A ball that comes to rest out of the pitcher's reach (2.7 m from the pitcher, not from the mound) goes back to the mound after 2 s. The ground has no friction, so `SettleOnMound` brakes a slow ball there.
- Force out: a fielder has the ball at the base, or has thrown it there (`DefencePlaysBase`). A hit that rolls over the base or bounces off somebody gets nobody out. Tag: a slow ball with a fielder near it, next to a runner who is off base. The batter may overrun 1B.
- On a caught fly runners must tag up, and can be doubled off. No run counts if the third out is a force.
- A runner who goes to position select or changes teams gives up their base. During a play they are out (`BaseRunnerTracker.PruneMissingRunners`).
- Over the fence in the air is a home run, after a bounce two bases for everyone. Into the stands is a foul.
- Red bats last. From the last inning on, the game ends as soon as the team that is behind has no turn left: no bottom half if Red leads after the top, and a walk-off when a play ends with Red ahead. Ties go on, and Red always gets its turn in an extra inning.
- An out doesn't end the play. It ends when all runners stand on bases, the ball is back on the mound and nobody is going, or nobody moves for 10 s.
- People in the field stand where they like in fair territory and go back there after a play. Pitcher, catcher and bots have fixed spots.
- Bots fill only the pitcher and the outfield. The infield and the catcher are for people. When someone leaves a bot's position between two pitches, a bot has it back within a second.
- Bots throw to a base for a forced out that beats the runner, and otherwise only if somebody covers it (people count within 4 m, or on their way). If not, the ball goes to the mound or to the teammate nearest to it.

## Do Not Regress

- Never listen to `Event_OnBluePlayerPositionsSet` or `Event_OnRedPlayerPositionsSet`.
- Do not instantiate scene `PlayerPosition` NetworkBehaviours.
- Default build deploys one DLL to client/server; use runtime guards. Server-only code must live in `src/Server/` under `#if !CLIENT_BUILD`; client-only UI in `src/Client/` under `#if !SERVER_BUILD`.
- Shared-folder code that needs to poke server-only systems goes through `ServerHooks`, never through a direct Server/ symbol reference.
- Warmup must suppress pitch/strike/ball/foul/zone logic.
- Catcher is goalie only when defending.
- Strike three uses `batterout`; normal outs use `youreout/out`.
- Never Harmony-patch a struct's instance method that returns a struct (`SynchronizedObjectData.GetPosition`): Unity's Mono swaps the arguments and players end up at (0,0,0). Replace the callers' `call` instead, see `NetworkBoundsPatches`.
- Bot batter must use `StickRaycastOriginAngleInput`, not kinematic blade `MovePosition`.
- The batter's hockey stick collides with nothing. A hit comes from `Batting.Meet` only, and `BatView` draws that same bat (`Batting.Hold`).
- Don't put a batter who stands ready back into place (`BatterManager.IsReadyInBox`), and don't have clients reset the batter's stick at each pitch. It stops the bat in their hands.
- Don't move the bat or the ball back in time for the batter's ping. It hits the ball somewhere else than in their picture.
- `excludeLayers` doesn't keep players apart by itself. The game's `SoftCollider` pushes with rays, and needs `SetSoftCollisionIgnored` on both players.
- `Rigidbody.position` alone doesn't move a frozen player's transform, and the stick hangs on the transform. Set both (`BattingServer.Hold`).
- Being near the ball is not a touch. Only a contact is (`BallAudioCollisionWatcher`, `BallManager.RegisterTouch`), and only a swing of the stick makes it a throw. Otherwise a hit past a fielder gets the batter out.
- `CheckAutoPitch` may add to the pitch clock only while `SecondsToWait` is above 0. Otherwise it never runs out for someone who holds the pitch button.
- Human fielders keep stick control when unlocked.
- Take characters away with `PuckApiCompat.DespawnCharacter`. To the game a character without a stick is none, and runners and the bench have no stick: it leaves them standing when their player goes to position select. Their old camera then holds the player's view at home plate, and every camera too many makes them look around faster.
- Everyone on the field has a `Player.PlayerPosition`, on the server too. The game has six a team, so outfielders get stand-ins from `SpawnPointManager`. Other mods take it for granted: CompetitiveAdjustments reads it in every physics step, and without it no outfielder could move.
- The netcode makes up a client for each bot. The game counts its clients for the server browser and turns people away when they fill the server, so `FreePlace` takes bots off that list. Take a bot away with `RemoveBot` only: if just its player goes, the client stays, also after baseball.
- The ball in the pitcher's hand is kinematic and has no collisions. Whatever else moves the ball between pitches calls `PitchingServer.LetGo()` first.
- The ball lies 0.612 m high on the mound. One that is put lower starts inside the ground, which kicks it up or lets it fall through, and that ends the play without a result. `BallManager.AboveGround` gives the right height for any spot.
- Network messages: only append fields, and read them only if they are there (`InningManager.OnSyncReceived`). Players and servers get a Workshop update at different times.
- Shadows, chalk lines and on-deck circles in the stadium get no colliders: their edges stop a rolling ball.
- Run `.\tools\regression_check.ps1` (no flag — deploy is the default) before final response on code changes. Past failures came from running compile-only and assuming the DLL had been deployed.

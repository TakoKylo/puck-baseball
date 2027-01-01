# CLAUDE.md

Concise guidance for Claude Code in this repo.

## Project

`puck-baseball` is a Unity/Netcode Puck mod that adds a baseball game mode with a custom stadium. Running and the bots are modelled on Roblox HCBB.

Baseball is a normal Puck game mode called `baseball`: a server plays it when `gameMode` in `server_config.json` says so, and a mode switcher can turn it on and off at runtime. While another mode is played the mod must change nothing, except that it adds `/mode`.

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

- `src/Plugin.cs`: entry point. Only registers the game mode and `/mode` (server), listens for the server's mode (client), and has `HockeyPlaces` read the arena when it loads.
- `src/Shared/BaseballMode.cs`: starts and stops everything else, in order: Harmony patches, stadium, managers, UI. New systems go in its `Parts` list (shared / `#if !CLIENT_BUILD` / `#if !SERVER_BUILD`), and their Shutdown must undo all of their Initialize.
- `src/Client/*` (`#if !SERVER_BUILD`): all UI — Hud (the look they share: colours, slanted sheets, layers), ScoreBarUI (the board at the top instead of the game's own: inning, runs, pitch clock, winner), ScoreboardModBridge (gives inning and clock to the Scoreboard mod's board if that one is on), MatchupUI (at bat, on deck, pitching), NewsUI (what happens, a line each), CardUI (tips), ResultSplashUI, ScoreCountUI (count and bases, moves aside while the game shows a vote), StadiumScoreboard (drawn over the board's picture), BallView (the ball's look and trail), BatView (the batter's bat, only a picture over the stick), SceneView (the scenes between plays: shots, camera, fades, skipping), SceneActors (moves the characters' meshes in them), SceneCards (their words and the batter's card), FilmCamera (a camera of the mod's own in the place of the player's, for SceneView and BenchView), BenchView (what those can see who wait in the dugout: their seat, television, flying), BattingView (this player at bat: look, bat held back, the wheel; the yellow line around another batter), PitchInput (the button that holds the ball, on the mound and in the field, and the pitcher's wheel), PitchView (list of pitches, strike zone, the ring where the last pitch came past, speed, the lines that say what to do), WindupView (the ring around the ball and the sound while a pitcher winds up), PositionSelectUI, DebugMenu, MinimapHidePatch.
- `src/Server/*` (`#if !CLIENT_BUILD`): server-only managers and patches — BallManager, BallBody (the ball's round collider), BallAirCatchWatcher (the ball on a fielder's stick: a caught fly, and anything while they hold the button), BallAudioCollisionWatcher, BotAIManager (pitcher, batter, fielders) and `BotAIManager.Runners.cs` (base running), StrikeZone, FoulDetector, ZoneDetector, BaseRunnerTracker, PitchingServer (the ball in the pitcher's hand, windups, throws, breaking pitches), StickThrow (says when somebody has swung their stick, how fast and where to), HeldThrow (the button: does the ball stay on the stick, fly off a swing, or just come off?), BattingServer (the batter's box, the room around it and the pitch's lane, bat on ball), RunnerGuard (nobody blocks the batter or a runner), SceneServer (says when clients show a scene, and lets the game wait for it), PitchRecorder, SwingDetector, BaseballDiagnostics, BenchPlayerPosePatch, DebugCommandHandler. `GameModes` puts baseball in the game's mode list and changes the mode, `ModeCommand` is `/mode`, `BaseballGameMode` answers the game's questions and keeps the hockey rules away, `BaseballConfig` is `baseball_game_mode_config.json`. Also the Server halves of partial managers: `AtBatManager.Server.cs`, `PositionManager.Server.cs`.
- `src/Shared/*`: data, protocol constants, shared state, and the Shared halves of partial managers — AtBatManager (state + client receiver), PositionManager (state + client receiver), BatterManager, InningManager, SpawnPointManager, BaseballAudioManager, BaseballResultSplash, GameStateManager, StadiumReplacer, PlayerCharacterCleanup, CrowdPatches, NetworkBoundsPatches, StickPositionerAudioPatch, GameChat, PlayNews (what happens in a game, for NewsUI), GameTips (hints for one player, for CardUI), Pitching (kinds of pitch, the strike zone's shape and the messages, for both sides), Batting (the stance, the room around the plate, the bat in the hands and what it does to a ball, for both sides), Scenes (kinds of scene and the messages, for both sides), PuckApiCompat, BaseballSpawnDiagnostics.
  - Mode switching: `ModeSync` (tells clients which mode is played), `ModeEvents` (game events, unsubscribed when baseball stops), `ModeRunner` (the one object that lives as long as the mod: next-frame calls and ticks).
  - `StadiumReplacer` puts the stadium in the arena's place and hides the arena. `HockeyPlaces` has the names and places of the game's positions in hockey, to give back after baseball.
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
- Throwing is a swing of the stick in which they let go of the button (`StickThrow`, `HeldThrow`). The button is the game's Track (left click), and it only holds the ball: a click without a swing throws nothing, and neither does a swing without letting go. The ball flies as it would have at the fastest moment of the swing, if they let go up to 0.25 s before or after that, and in a slow swing until it ends (0.5 s at most). Letting go without a swing keeps a pitch, and lets a fielder's ball come off as fast as the stick moves. That goes for pitches, throws to a base and in the field. A caught fly also flies off a swing without the button.
- Pitching is ported from PuckSlapball. Before a pitch the pitcher has the ball at the end of the stick (within 3.5 m of the mound). The pitch is as fast as the swing and goes where the swing goes, but far closer to the middle (`Pitching.Target`). Pitchers whose client never sent `PitchProtocol.Hand` (an older version) shoot the ball off the mound, and only for them such a shot is a pitch (`BallManager.CheckManualPitchFired`). With the others it would be a way around the windup, for a teammate too.
- No pitch without a windup that everybody sees and hears (`PitchingServer.WindUp`, `WindupView`): the button held for 0.7 s, then 2.5 s in which a swing throws. One hold is one windup and one swing. Swinging or letting go too early, swinging without letting go, letting go without a swing and waiting too long all keep the ball, and they have to press again. The first 0.35 s are free for bringing the stick back. There is no windup during the countdown or a scene. The server's own pitches, for bots and for people whose clock runs out, show one 0.9 s before (`ThrowsItselfIn`), unless the person's own was ready until then: that one stays. Bots move their arm with it, unless there are recorded pitches.
- Nobody can pitch in the first 3 s after a call or a play, in the first 5 s of a new batter, nor until 2.4 s after a scene (`PitchingServer.SecondsToWait`). Both of them see it count down. Throwing to a base is always fine.
- Scenes as in Wii Sports: line-up and run-out before the first inning, "Change" when the sides change, and each new batter walking to the plate. They are only pictures. The server puts everyone in place at once, as without them, and only lets the pitcher wait (`SceneServer`). There are none while nobody on the field has a client that shows them. The jump key skips them for one player, and the game goes on once everybody on the field has done that.
- The strike zone is 1.30 m wide and goes from 0.45 to 1.95 m high (`StrikeZoneShape`, used by the server and drawn by clients). Where the ball first comes past its middle decides, and any touch of the frame is a strike (`StrikeZoneShape.Touches`). A pitch that touched the ground first is a ball. There is one swing for each pitch (`BattingServer.FollowSwing`). It counts once the bat is 15° past square after a turn of 45°; stopped before that it is a checked swing. One that starts up to 0.2 s after the ball is past the batter is still a swinging strike, but hits nothing: the call waits until that swing has ended.
- The chalk is fair. A fly ball counts where it lands, a ball on the ground where it passes the bases, stops or is touched by a fielder (`FoulDetector`).
- The batter stays in the box, with the steps they took, on strikes, balls, fouls and throws to a base. Only a hit that isn't going foul makes them a runner. `FoulDetector.GoingFoul` works that out at the contact.
- Nobody blocks the batter or a runner: players and the ball go through them (`RunnerGuard`). Tags and outs go by distance.
- No pitches while the sides change (`BallManager.IsBallLive` needs the phase Play).
- Batting (`Batting.cs`): the server holds the batter in the box, where they can walk 0.5 m to each side and 0.35 m along it (`Batting.Steps`), and works out the contact itself: early or late gives the direction, above or below the ball the loft. The wheel moves the bat up to 0.28 m in or 0.40 m out, which changes what it reaches but not its power. Back in the box a pitch on the inside edge meets the good part of the bat, and close to the plate one on the outside edge does. A bat that isn't swung (under 4 m/s) lets the ball through, unless its owner holds the stop key: then it bunts. A right-handed swing is square about 0.11 s after it starts. Bat and ball count where the server has them, whatever the batter's ping: they see both equally late.
- The fence is 100 m away at the lines and 122 m in centre, 3 m high (5 at the lines). The ball has a lot of drag (0.3): 50 m/s off the bat just clears the lines, 45 never does.
- Until the ball is hit nobody gets within 9 m of the plate (`Batting.RoomRadius`), and only the pitcher within 3.5 m of the way from the mound to it. The catcher has a place in there, 4.6 m or more behind the plate and 2.5 m to each side: a stick reaches 2.7 m, and none may get near the bat. Clients draw a yellow line there. A pitch goes through everyone until it is past the plate, then on to the catcher.
- People on the bench and on the bases have no stick. Everyone's seat goes by their position, so no two share one.
- Whoever waits in the dugout is held on their seat. Their Use key goes from there to television, to flying and back (`BenchView`). It is only a picture on their screen, so it works on older servers too.
- A pitcher can throw to a base instead of pitching (pickoff): with the ball in hand by turning to that base, and swinging with the button. That needs no windup. Only to a base that has a runner, or else they keep the ball. The count stays as it is. It gets out a runner who is off that base, and lasts 5 s at most.
- A ball that comes to rest out of the pitcher's reach (2.7 m from the pitcher, not from the mound) goes back to the mound after 2 s. The ground has no friction, so `SettleOnMound` brakes a slow ball there.
- Force out: a fielder has the ball at the base, or has thrown it there (`DefencePlaysBase`). A hit that rolls over the base or bounces off somebody gets nobody out. Tag: a slow ball with a fielder near it, next to a runner who is off base. The batter may overrun 1B.
- While somebody in the field holds the button, any ball stays on their stick that touches it or comes within 0.55 m of its place there (`BallAirCatchWatcher`), for as long as they like. During a play only, and in the warmup for everyone. They can't take it from a bot that is about to throw it. A ball held like that is fair or foul at once (`FoulDetector.OnHeld`). It tags within 1.5 m instead of 2, because they can point with it (`TAG_BY_STICK`).
- Without the button only a fly off the bat stays on a stick. A throw, a bounce or a ball somebody lifted comes off it as in hockey. The caught ball drops after 1 s. While runners may go, people have 2 s and can throw it on with a swing. The catch counts even if the fielder leaves meanwhile.
- On a caught fly runners must tag up, and can be doubled off. No run counts if the third out is a force.
- A runner who goes to position select or changes teams gives up their base. During a play they are out (`BaseRunnerTracker.PruneMissingRunners`). While the ball is in the air they still count, but don't run any more, also when they are back with another position before it lands (`gaveUp`).
- The batting order stays the same for the whole match (`BatterManager.Lineup`). Whoever goes to position select keeps their place and is passed over while they are away. New players come last. Bots bat only while everybody else is on base.
- Over the fence in the air is a home run, after a bounce two bases for everyone. Into the stands is a foul.
- A match has 7 innings (`BaseballConfig.innings`). A config file without a `version` still has the old default of 9 and gets 7 once (`BaseballGameMode.UpdateFile`).
- Red bats last. From the last inning on, the game ends as soon as the team that is behind has no turn left: no bottom half if Red leads after the top, and a walk-off when a play ends with Red ahead. Ties go on, and Red always gets its turn in an extra inning.
- An out doesn't end the play. It ends when all runners stand on bases, the ball is back on the mound and nobody is going, or nobody moves for 10 s.
- People in the field stand where they like in fair territory and go back there after a play, but not to the spot of a position they gave up meanwhile (`ForgetSpotAtPitch`). Pitcher, catcher and bots have fixed spots.
- Bots fill only the pitcher and the outfield. The infield and the catcher are for people. When someone leaves a bot's position between two pitches, a bot has it back within a second.
- Bots throw to a base for a forced out that beats the runner, and otherwise only if somebody covers it (people count within 4 m, or on their way). If not, the ball goes to the mound or to the teammate nearest to it.

## Do Not Regress

- Nothing that happens in a game goes into the chat. Plays go through `PlayNews`, hints through `GameTips`. Only clients that never said they can show them (`ModeSync.ShowsNews`, an older version) get chat lines.
- The game's own score at the top is hidden while `ScoreBarUI` is there. That board stays under 100 px high: the list of players (Tab) begins there.
- What baseball paints lies on `HudLayer`, whose orders are negative: the game's menus and chat have to stay on top.
- A tip shows only while it fits what the player is doing (`CardUI.Fits`). The server sends each only once, so the others wait.
- The count goes back to 0-0 with each half and each new game (`InningManager`): a runner may be the third out while the batter is still at bat.
- Never listen to `Event_OnBluePlayerPositionsSet` or `Event_OnRedPlayerPositionsSet`.
- Do not instantiate scene `PlayerPosition` NetworkBehaviours.
- Default build deploys one DLL to client/server; use runtime guards. Server-only code must live in `src/Server/` under `#if !CLIENT_BUILD`; client-only UI in `src/Client/` under `#if !SERVER_BUILD`.
- Shared-folder code that needs to poke server-only systems goes through `ServerHooks`, never through a direct Server/ symbol reference.
- Warmup must suppress pitch/strike/ball/foul/zone logic.
- Catcher is goalie only when defending.
- Strike three uses `batterout`; normal outs use `youreout/out`.
- Never Harmony-patch a struct's instance method that returns a struct (`SynchronizedObjectData.GetPosition`): Unity's Mono swaps the arguments and players end up at (0,0,0). Replace the callers' `call` instead, see `NetworkBoundsPatches`.
- CompetitiveAdjustments has limits of its own for positions while it makes the arena larger, and they are too small for the field: the left fielder showed 29 m from their place. It can put them in at any time, also during baseball. So `NetworkBoundsPatches` comes after it (`HarmonyAfter`) and finds the places by what is around them, not by the game's numbers. Both sides must use the same limits. Servers with 9599ca4 or older leave them to that mod, so their clients do too (`ModeSync.ServerHasOwnRange`).
- Bot batter must use `StickRaycastOriginAngleInput`, not kinematic blade `MovePosition`.
- The batter's hockey stick collides with nothing. A hit comes from `Batting.Meet` only, and `BatView` draws that same bat (`Batting.Hold`).
- Don't put a batter who stands ready back into place (`BatterManager.IsReadyInBox`), and don't have clients reset the batter's stick at each pitch. It stops the bat in their hands.
- Don't move the bat or the ball back in time for the batter's ping. It hits the ball somewhere else than in their picture.
- `excludeLayers` doesn't keep players apart by itself. The game's `SoftCollider` pushes with rays, and needs `SetSoftCollisionIgnored` on both players.
- `Rigidbody.position` alone doesn't move a frozen player's transform, and the stick hangs on the transform. Set both (`BattingServer.Hold`).
- Being near the ball is not a touch. Only a contact is (`BallAudioCollisionWatcher`, `BallManager.RegisterTouch`), and only a swing of the stick makes it a throw. Otherwise a hit past a fielder gets the batter out.
- `CheckAutoPitch` may add to the pitch clock only while `SecondsToWait` is above 0. Otherwise it never runs out. Whoever takes the mound gets all of it (`timedPitcher`): with the rest of somebody else's, a bot threw at once and without a windup.
- Human fielders keep stick control when unlocked.
- Take characters away with `PuckApiCompat.DespawnCharacter`. To the game a character without a stick is none, and runners and the bench have no stick: it leaves them standing when their player goes to position select. Their old camera then holds the player's view at home plate, and every camera too many makes them look around faster.
- Everyone on the field has a `Player.PlayerPosition`, on the server too. The game has six a team, so outfielders get stand-ins from `SpawnPointManager`. Other mods take it for granted: CompetitiveAdjustments reads it in every physics step, and without it no outfielder could move. The game frees them all whenever a match starts and gives them back when the phase changes, which it doesn't out of the warmup (`BaseballGameMode.StartGame`). Runners are back in Play before that, from being sent to the bench, and need theirs too (`PreparePlayerForGamePhase`).
- The netcode makes up a client for each bot. The game counts its clients for the server browser and turns people away when they fill the server, so `FreePlace` takes bots off that list. Take a bot away with `RemoveBot` only: if just its player goes, the client stays, also after baseball. The client of an old bot goes at the end of the frame, so a new bot never gets an id again that was just in use (`botIndex`).
- The ball in the pitcher's hand is kinematic and has no collisions. Whatever else moves the ball between pitches calls `PitchingServer.LetGo()` first. A pitch starts 0.1 m above the spot on the stick (`OFF_THE_GROUND`): one that touches the ground as it leaves counts as bounced, stops bending and rolls to the plate.
- The ball lies 0.612 m high on the mound. One that is put lower starts inside the ground, which kicks it up or lets it fall through, and that ends the play without a result. `BallManager.AboveGround` gives the right height for any spot.
- Network messages: only append fields, and read them only if they are there (`InningManager.OnSyncReceived`). Players and servers get a Workshop update at different times.
- Pulling the stick back never throws the ball nor costs the windup, however fast, as long as they hold the button. A stick that is pulled back swings forward again by itself, up to 11 m/s, and after a throw it lies on the far side, from where it comes forward first. `AIM_MOVES` and `PULLED_BACK` in `StickThrow` are there for that. Such a move isn't `IsSure`: it only throws the ball if they let go in it. Nor is a slow backhand (`SLOWEST_BACKHAND`). The stick comes forward more slowly from that side, and with the same limit for both it had to be swung 1.5 times as fast there.
- Only `WindupStage.Ready` may throw a pitch. Before there was a windup people waved the stick about until the ball came off it, and no batter saw that coming.
- On a server with `ByButton` the button counts as it is. On older ones only a new press does (`PitchInput.Next`): letting go throws the ball there, and they may have held it to look at the puck.
- The windup's ring is drawn over everything (`unity_GUIZTestMode`). The mound hid its lower half from the batter. It is as wide as it has to be for how far away the ball looks (`CameraView.DistanceTo`): on the dugout's TV, which is zoomed in, it was far too thick.
- Nobody sits down in the hockey arena while baseball is on (`CrowdPatches`): its seats are in the middle of the field. Emptying them once isn't enough. ToasterReskinLoader seats spectators itself, a few frames after the map has loaded and without the game's event.
- Shadows, chalk lines and on-deck circles in the stadium get no colliders: their edges stop a rolling ball.
- Hide the arena with `Renderer.forceRenderingOff`, not with `enabled`, and look at it again every second (`StadiumReplacer.Tick`). Other mods use `enabled` themselves: CompetitiveAdjustments switched the glass and its pillars off and, two seconds later, on again. It also draws goals and glass without any renderer, through its object `CompAdjustProxyDrawer`, which has to be off while baseball is on.
- Take hockey's names and places of the positions only from `HockeyPlaces`. It reads them the moment the arena is loaded. Right after that the netcode has put them where the server has them, and a player who joined during baseball kept baseball's places in every other mode's position picker.
- The position spots and the picker's cameras hang on the arena and move along when another mod changes its size, on clients a moment after they joined. Put them in place only with `SpawnPointManager.Place`, which looks after them every frame.
- The ring of the last pitch is only an outline, and for the batter it is gone 2.8 s after the pitch: they look through it at the pitcher. The outer edges of the ring and the frame are those of the ball and the zone. So a ring that touches the frame is a strike, and one that doesn't is a ball.
- Whoever batted last stays `BatterManager.CurrentBatterClientId` until the next one is up, also when they are out or home already and the play goes on. Ask `IsBatter`, which is false as soon as they sit down (`satDown`). Otherwise they got their stick back in the dugout, weren't held and walked off.
- Everyone who waits belongs on their seat, and `KeepOnBench` looks at that ten times a second. A teleport alone isn't enough: anything that pushes them later has them off it for good.
- Whoever takes over a bot's position appears exactly inside its old character, which the game takes away only at the end of the frame. `DisappearedCharacters` takes its colliders away at once. A single step of the physics in between made some of them spin, and body and stick made that worse and worse, until they were kilometres away, the ball had no place any more (NaN) and the server hung.
- The dugouts have room for the nine seats in `SpawnPointManager` and no more: the walls begin 0.15 m behind the first and the last. Whoever is put into a wall is thrown out of it as soon as they may move.
- A batter can leave while the ball is in the air and be back before it lands. Whatever a hit does later has to work without them (`BaseRunnerTracker.AwardBases`, `airborneBatterId`).
- A part's Shutdown takes its object away with `BaseballMode.Discard`, not with `Destroy`. That one lets it run on until the end of the frame: the dugout's camera could switch the game's off just then, and the splash still had its file open when baseball started again in the same moment, so all its pictures were missing.
- A dedicated server loads no pictures: every part for the screen that shows some begins by asking for `GraphicsDeviceType.Null`. Without a screen `Unload(true)` right after loading a file of pictures waits for them forever, and the server was dead when baseball stopped within 0.3 s of its start. The stadium's file has few pictures and came through that 240 times.
- Only one camera may draw at a time. `FilmCamera.Switch` is called every frame while one of the mod's is on, because the game makes new cameras and switches them on. A scene covers `BenchView` and begins with what the player saw (`SceneActors.Remember`).
- Everybody hears the bat meet the ball (`BaseballAudioManager.PlayBattedBallContact`). The game's own sound is gone, because the contact is worked out and no longer a collision.
- Whoever compares a batter's place with the box uses `Batting.IsInBox`. A distance from its middle pulled batters back who had walked into a corner.
- What other modes need too, such as `/mode`, is patched by hand in `GameModes.Register`. `BaseballMode` applies every `[HarmonyPatch]` class, and only while baseball is on.
- Scenes move only the meshes of bodies and sticks (`SceneActors`). The bodies stay where the server has them, for the play that goes on behind the scene. `Release` puts everything back, whatever ends the scene: a pitch, another phase, position select or the end of the mode.
- The scenes' camera jumps from shot to shot. Without its own `Volume` against motion blur the first picture after each jump is smeared.
- Run `.\tools\regression_check.ps1` (no flag — deploy is the default) before final response on code changes. Past failures came from running compile-only and assuming the DLL had been deployed.

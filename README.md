# puck-baseball

A baseball game mode for [Puck](https://store.steampowered.com/app/2994020/Puck/): physics baseball in a custom stadium, played with mouse and keyboard. Running and the bots are modelled on Roblox HCBB.

## Playing

Server and players need the mod. Set `"gameMode": "baseball"` in the server's `server_config.json`, or use a mod that can switch modes at runtime. With any other mode the mod changes nothing, except that it adds the `/mode` command.

The server writes `baseball_game_mode_config.json` the first time. `innings` is the length of a match (7; a tie goes to extra innings), `phaseDurationMap` holds the warmup and break times. Matches used to have 9 innings: a file from then is changed to 7 once, and a 9 you put in after that stays.

Chat commands: `/howto` explains the game, `/innings <count>` changes the length of a match (moderators). Admins open the debug menu with F10.

`/mode` works in every game mode. It lists the modes of the server, and `/mode baseball` changes to baseball: at once for a moderator, and with a vote for everyone else. The dodgeball and curling mods have the same command. With one of them on the server, theirs is used.

### Pitching

The pitcher has the ball at the end of the stick. Hold left click to wind up, and pull your stick back. A ring closes around the ball while a sound rises. After 0.7 seconds it has closed, and you have two and a half seconds to throw: swing at home plate, and let go of the button in the swing. A faster swing is a faster pitch, and the pitch goes where you swing: higher, lower, or a bit to either side. Turning a little aims it too. The scroll wheel chooses the pitch:

| Pitch | What it does |
|---|---|
| Heater | fast and straight |
| Hammer | drops |
| Sweeper | breaks left |
| Tailer | breaks right |
| Floater | slow, to fool the batter |

Everybody sees and hears the windup, so nobody is surprised by a pitch. Bots wind up too. One hold of the button is good for one swing. If you swing before the ring has closed, swing without letting go, let go without a swing or wait too long, the ball stays on your stick and you have to wind up again. Waving the stick about throws nothing.

After each pitch the batter gets 3 seconds to be ready for the next one. A new batter gets at least 5, and a moment after they have walked to the plate. Both of you see the time count down, and nobody can pitch before it is over.

To catch a runner who has left a base, turn to that base, hold left click, and let go as you swing. That needs no windup. An arm gets tired from the 25th pitch in a game of three innings, and later in a longer one.

The pitcher, the batter and the catcher see the strike zone, and a ring where the last pitch came past. For the batter that ring fades before the next pitch. The frame of the zone turns yellow while the pitcher winds up, and red when the pitch can come.

The button for the ball is the one that looks at the puck in Puck's settings: left click, unless you changed it.

### Batting

Hold the bat back, and swing it just before the ball gets to the plate. Early pulls the ball, late pushes it the other way, and much too early or too late is a foul or a miss. A bat a little under the ball lifts it. A full swing forgives some height, but the best hits need both.

- The movement keys walk you around the box, also while the ball is on its way. Step away from the plate for a pitch close to your body, and up to it for one on the far side.
- The scroll wheel moves the bat closer to you or further out, for the same pitches.
- To bunt, hold the bat out over the plate and keep your stop key down (ALT, unless you changed it). Without that key a bat you don't swing lets the ball through.

You have one swing for each pitch. A miss is a strike, also if you swing just after the ball. If you stop the bat before it has come past the middle, it wasn't a swing. Without a swing it is a strike if the ball touches the frame or comes past inside it, and a ball if it doesn't or if it hit the ground first.

The white lines are fair. A ball in the air counts where it lands, one on the ground where it passes first or third base, stops, or is touched by a fielder. After a foul you are still in the box, as after a strike or a ball.

Until the ball is hit a yellow line 9 metres around home plate keeps everyone out, and only the pitcher can stand between the mound and the plate. The catcher has a place behind the plate, too far back for any stick to reach the batter. A pitch flies through everyone in its way.

### Fielding

Hold left click, and any ball that your stick touches stays on it until you let go: a ball on the ground, a throw, or a fly. You can run with it, and hold it out to a base or a runner. To throw it, turn to where you want it, swing, and let go in the swing. Without a swing it drops, or comes off as fast as you move the stick. In the warmup everyone can try this.

Without the button only a hit that you catch in the air stays on your stick, for a second. If runners can still run you have two seconds, and a swing throws the ball on. Every other ball bounces off as in hockey, and you can pass and shoot it as you would a puck.

### Running

Run for first base when the ball lands fair, and on to the next bases if you think you can make it.

There is no stealing. On a base you can take a few steps towards the next one, but you get no further until somebody hits the ball. While you are off your base the pitcher can throw there to get you out. If a fly ball is caught, go back and touch your base before you run on.

Nobody can block a runner. Fielders and the ball go right through you, so they have to get you out with the ball: at the base you must go to, or next to you while you are off base. A hit that rolls over a base gets nobody out until a fielder has the ball.

### Between plays

Before the first inning both teams line up and run out onto the field. Every new batter walks to the plate with a card that shows their name, their position and how they did before. After the third out the teams cross the field to change sides.

Your jump key (SPACE, unless you changed it) skips this on your screen. The game goes on when it is over, or as soon as everyone on the field has skipped it.

### In the dugout

While your team bats you sit in the dugout until it is your turn. Press your Use key (F, unless you changed it) to watch the game on TV: from behind the pitcher, and after a hit from above home plate, with the ball in the middle. Press it again to fly around the field with the keys you walk with, and once more to go back to your seat. When it is your turn you see through your own eyes again, and the next time you wait it goes on with what you watched last.

The batting order stays the same for the whole match. You keep your place in it when you change position. If you are still choosing one when it is your turn, the next player bats. New players come last.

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

It checks source-level regressions, required sound assets and forbidden hooks, then builds and **deploys into the live game install**. Use `-CompileOnly` or `-SkipBuild` to leave the install alone.

Useful options:

```powershell
.\tools\regression_check.ps1 -SkipBuild
.\tools\regression_check.ps1 -ScanLogs
.\tools\regression_check.ps1 -CompileOnly
```

For an end-to-end dedicated-server smoke test:

```powershell
.\tools\autonomous_smoke.ps1
```

That script builds/deploys, restarts the dedicated server, waits for the mod diagnostics
heartbeat, requests `diag_all`, scans the server log, then stops the server unless
`-KeepServer` is passed. The server must be set to `"gameMode": "baseball"`.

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
  Plugin.cs                  # Entry point, registers the game mode
  Client/                    # UI and client patches
  Server/                    # Rules, bots, debug/admin commands
  Shared/                    # Stadium, positions, inning state, audio, mode switching
assets/
  stadium.bundle             # Custom stadium AssetBundle (includes world-space scoreboard)
  puckbaseball_ui.bundle     # HUD and result splash UI
  bat.png                    # Picture on the bat (BatView.cs makes its shape)
  playball.png               # "Play ball" and the batter's card between plays (SceneCards.cs)
  batter_card.png
  batter_tab.png
tools/
  regression_check.ps1       # Automated regression harness
  autonomous_smoke.ps1       # Dedicated-server diagnostic smoke runner
```

## Gameplay Features

- Full 7-inning game (or any other length) with outs, balls, strikes, walks, fair/foul detection, extra innings and walk-offs
- Short scenes between plays, after those in Wii Sports: line-up and run-out, the next batter's entrance, and the change of sides
- Free base running once the ball is hit: extra bases, force and tag outs, double plays, tagging up, overrunning first. Before that short leads and pickoffs, but no stealing
- Home runs and ground rule doubles
- Throwing by swinging the stick: pitches, throws to a base and caught fly balls
- Five kinds of pitch, and the speed and name of each one on screen
- The batter has a baseball bat instead of the hockey stick, and the server works out where it sends the ball
- People in the dugout and on the bases have no stick
- Whoever waits in the dugout can watch the game on TV or fly around the field
- Players choose their position and stand where they like in the field
- Bot AI: pitching, fielding, base running, and batting
- On-screen count: balls, strikes, outs, occupied bases, inning, batting team and runs
- A throw too weak to be a pitch goes back to the mound
- Stadium scoreboard with runs by inning, hits, the count and the batter
- Score, inning and pitch clock on one board at the top, who bats and pitches on the right, and each play in a feed below that instead of the chat
- Tips on the screen the first time you bat, pitch, field or reach a base
- Single real-player support: bots fill the pitcher and the outfield on both teams. They take nobody's place on the server, and the server browser counts only people

### Bot Runners and Fielders

- **Extra bases**: runners compare their time to the next base with the defence's
- **Fly balls**: runners wait on the base if the ball can be caught, and go when it can't
- **Fielding**: the fielder who can have the ball first goes for it, another covers the base, and throws go to where an out is possible. If nobody is there to take the throw, the ball goes back towards the mound

### Bot Batter AI

Bot batters have zone awareness and realistic variability:

- **Pitch recognition** — bots judge where a pitch is going without seeing it break. They leave one that seems to end up beyond 1.5× the zone; just outside they chase ~60% of the time, tapering to 0% at that limit
- **Miss system** — an average pitch down the middle is missed ~20% of the time, one far outside ~55%. Speed, break and another speed than the pitch before make a pitch harder to hit
- **Hit variation** — randomized horizontal spray (±38°), loft (grounder to fly ball), and exit speed (70–115% of base)

## Logs

- Client: `C:\Program Files (x86)\Steam\steamapps\common\Puck\Logs\Puck.log`
- Server: `C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Logs\Puck.log`

## Credits

- Pitching by hand is ported from [PuckSlapball](https://github.com/lanedav51/PuckSlapball) by lanedav51, with their permission.

## Notes

- `AGENTS.md` / `CLAUDE.md` contain concise agent instructions. `CLAUDE.md` also lists the game rules.

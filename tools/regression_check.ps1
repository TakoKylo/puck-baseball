param(
    [switch]$SkipBuild,
    [switch]$CompileOnly,
    [switch]$DeployBuild,      # silent alias for backwards compatibility; default now deploys
    [switch]$PublishWorkshop,
    [switch]$DeployRemote,
    [switch]$ScanLogs,
    [string]$SteamCmd = "",
    [string]$SteamLogin = "",
    [string]$WorkshopVdf = "",
    [string]$RemoteHost = "",
    [string]$RemotePath = "",
    [string]$RemoteRecordingsPath = "",
    [string]$ClientLog = "C:\Program Files (x86)\Steam\steamapps\common\Puck\Logs\Puck.log",
    [string]$ServerLog = "C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Logs\Puck.log"
)

# Default = deploy. -CompileOnly opts into the fast path. -DeployBuild kept as a
# silent alias so old muscle memory still works.
$DoDeploy = -not $CompileOnly

# Workshop publish settings resolve from CLI params first, then environment
# variables. Keeps Steam credentials out of shell history and lets a user set
# them once per shell (or persistently via [Environment]::SetEnvironmentVariable).
#   STEAM_LOGIN     — Steam account username (required for -PublishWorkshop)
#   STEAMCMD        — full path to steamcmd.exe (defaults to C:\steamcmd\steamcmd.exe)
#   WORKSHOP_VDF    — path to the .vdf (defaults to workshop\puck-baseball.vdf)
if ([string]::IsNullOrWhiteSpace($SteamLogin)  -and $env:STEAM_LOGIN)  { $SteamLogin  = $env:STEAM_LOGIN }
if ([string]::IsNullOrWhiteSpace($SteamCmd)    -and $env:STEAMCMD)     { $SteamCmd    = $env:STEAMCMD }
if ([string]::IsNullOrWhiteSpace($SteamCmd))                            { $SteamCmd    = "C:\steamcmd\steamcmd.exe" }
if ([string]::IsNullOrWhiteSpace($WorkshopVdf) -and $env:WORKSHOP_VDF) { $WorkshopVdf = $env:WORKSHOP_VDF }

# Remote deploy settings - same precedence pattern.
#   PUCK_REMOTE_HOST     - user@host for scp/ssh (no default; required if -DeployRemote)
#   PUCK_REMOTE_PATH     - absolute plugin directory on the remote box
#   PUCK_REMOTE_PASSWORD - password for non-interactive deploys via PuTTY's pscp/plink
if ([string]::IsNullOrWhiteSpace($RemoteHost) -and $env:PUCK_REMOTE_HOST)              { $RemoteHost          = $env:PUCK_REMOTE_HOST }
if ([string]::IsNullOrWhiteSpace($RemotePath) -and $env:PUCK_REMOTE_PATH)              { $RemotePath          = $env:PUCK_REMOTE_PATH }
if ([string]::IsNullOrWhiteSpace($RemotePath))                                         { $RemotePath          = "/srv/puck/server1/Plugins/puck-baseball/" }
if ([string]::IsNullOrWhiteSpace($RemoteRecordingsPath) -and $env:PUCK_REMOTE_RECORDINGS_PATH) { $RemoteRecordingsPath = $env:PUCK_REMOTE_RECORDINGS_PATH }
if ([string]::IsNullOrWhiteSpace($RemoteRecordingsPath))                               { $RemoteRecordingsPath = "/home/puck/.config/unity3d/NS7/Puck/pitch_recordings/" }
$RemotePassword = $env:PUCK_REMOTE_PASSWORD

# Local pitch recordings (produced by the in-game recorder)
$LocalLow = Join-Path (Split-Path ([Environment]::GetFolderPath("LocalApplicationData"))) "LocalLow"
$LocalRecordingsDir = Join-Path $LocalLow "NS7\Puck\pitch_recordings"

$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $PSScriptRoot
$Failures = New-Object System.Collections.Generic.List[string]
$Warnings = New-Object System.Collections.Generic.List[string]
$Passes = 0

function Pass($name) {
    $script:Passes++
    Write-Host "[PASS] $name" -ForegroundColor Green
}

function Fail($name, $message) {
    $script:Failures.Add("$name - $message") | Out-Null
    Write-Host "[FAIL] $name - $message" -ForegroundColor Red
}

function Warn($name, $message) {
    $script:Warnings.Add("$name - $message") | Out-Null
    Write-Host "[WARN] $name - $message" -ForegroundColor Yellow
}

function Read-RepoText($relativePath) {
    $path = Join-Path $Root $relativePath
    if (!(Test-Path -LiteralPath $path)) {
        Fail "file exists: $relativePath" "missing file"
        return ""
    }
    return Get-Content -LiteralPath $path -Raw
}

function Assert-FileExists($name, $relativePath) {
    $path = Join-Path $Root $relativePath
    if (Test-Path -LiteralPath $path) { Pass $name } else { Fail $name "missing $relativePath" }
}

function Assert-Contains($name, $text, $pattern, $message) {
    if ([regex]::IsMatch($text, $pattern, [System.Text.RegularExpressions.RegexOptions]::Singleline)) {
        Pass $name
    } else {
        Fail $name $message
    }
}

function Assert-NotContains($name, $text, $pattern, $message) {
    if ([regex]::IsMatch($text, $pattern, [System.Text.RegularExpressions.RegexOptions]::Singleline)) {
        Fail $name $message
    } else {
        Pass $name
    }
}

function Get-Region($text, $startMarker, $endMarker) {
    $start = $text.IndexOf($startMarker)
    if ($start -lt 0) { return "" }
    $end = $text.IndexOf($endMarker, $start + $startMarker.Length)
    if ($end -lt 0) { return $text.Substring($start) }
    return $text.Substring($start, $end - $start)
}

function Assert-RegionFound($name, $region, $marker) {
    if ($region.Length -gt 0) { Pass $name } else { Fail $name "could not find region starting at '$marker'" }
}

function Assert-AssetFamily($familyName, $pattern) {
    $path = Join-Path $Root "assets\sounds"
    $matches = Get-ChildItem -LiteralPath $path -Filter $pattern -ErrorAction SilentlyContinue
    if ($matches -and $matches.Count -gt 0) {
        Pass "sound family: $familyName"
    } else {
        Fail "sound family: $familyName" "no assets matching $pattern"
    }
}

function Scan-Log($name, $path) {
    if (!(Test-Path -LiteralPath $path)) {
        Warn "log scan: $name" "log not found: $path"
        return
    }

    $lines = Get-Content -LiteralPath $path -Tail 1500
    $text = $lines -join "`n"

    if ($text -match "(?i)(NullReferenceException|InvalidOperationException|IndexOutOfRangeException|CRITICAL|Harmony patch error)") {
        Fail "log scan: $name" "recent log contains exception/error marker"
    } else {
        Pass "log scan: $name exception markers"
    }

    $spam = $lines |
        Where-Object { $_ -match "\[puck-baseball\]|\[BALL|\[STRIKE|\[OUT|\[BATTER" } |
        Group-Object |
        Where-Object { $_.Count -ge 35 } |
        Sort-Object Count -Descending |
        Select-Object -First 1

    if ($spam) {
        Fail "log scan: $name spam" "line repeated $($spam.Count)x: $($spam.Name)"
    } else {
        Pass "log scan: $name spam"
    }
}

Write-Host "puck-baseball regression checks" -ForegroundColor Cyan
Write-Host "Repo: $Root" -ForegroundColor DarkGray

$ballManager = Read-RepoText "src\Server\BallManager.cs"
$strikeZone = Read-RepoText "src\Server\StrikeZone.cs"
$audio = Read-RepoText "src\Shared\BaseballAudioManager.cs"
# AtBatManager is partial: Shared half holds state + client receiver,
# Server half holds the at-bat event methods. Concatenate for the assertions.
$atBat = (Read-RepoText "src\Shared\AtBatManager.cs") + (Read-RepoText "src\Server\AtBatManager.Server.cs")
$baseRunner = Read-RepoText "src\Server\BaseRunnerTracker.cs"
# BotAIManager is partial: pitcher, batter and fielders, plus the base runners.
$botAI = (Read-RepoText "src\Server\BotAIManager.cs") + (Read-RepoText "src\Server\BotAIManager.Runners.cs")
# PositionManager is partial: Shared + Server split.
$positionManager = (Read-RepoText "src\Shared\PositionManager.cs") + (Read-RepoText "src\Server\PositionManager.Server.cs")
$spawnPointManager = Read-RepoText "src\Shared\SpawnPointManager.cs"
$diagnostics = Read-RepoText "src\Server\BaseballDiagnostics.cs"
$debugCommands = Read-RepoText "src\Server\DebugCommandHandler.cs"
$debugMenu = Read-RepoText "src\Client\DebugMenu.cs"
# The plugin only registers the game mode; BaseballMode starts and stops the parts.
$baseballMode = Read-RepoText "src\Shared\BaseballMode.cs"
$resultSplash = Read-RepoText "src\Shared\BaseballResultSplash.cs"
$resultSplashUI = Read-RepoText "src\Client\ResultSplashUI.cs"
$smokeRunner = Read-RepoText "tools\autonomous_smoke.ps1"
$minimapPatch = Read-RepoText "src\Client\MinimapHidePatch.cs"

Write-Host "`nWarmup and pitch-state guards" -ForegroundColor Cyan
Assert-Contains "BallManager update skips baseball ticks during warmup" $ballManager "if\s*\(!IsWarmupPhase\(\)\)\s*\{[\s\S]*FoulDetector\.Tick[\s\S]*ZoneDetector\.Tick[\s\S]*CheckManualPitchFired" "BallManager.Update must gate foul/zone/manual pitch logic behind !IsWarmupPhase(); StrikeZone.Tick checks it itself"
Assert-Contains "Pitches are followed step by step" $ballManager "private void FixedUpdate\(\)[\s\S]*?StrikeZone\.Tick\(Time\.fixedDeltaTime\)" "in one frame a pitch can fly past the bat or the middle of the zone"
Assert-Contains "BallManager warmup clears pitch state" $ballManager "newPhase\s*==\s*GamePhase\.Warmup[\s\S]*StrikeZone\.Reset\(\)[\s\S]*FoulDetector\.ClearBallInPlay\(\)[\s\S]*GameStateManager\.TransitionTo\(BaseballState\.PrePitch\)" "warmup should reset strike/foul/baseball state"
Assert-Contains "Server_Pitch ignores warmup" $ballManager "Server_Pitch\(\)[\s\S]*IsWarmupPhase\(\)[\s\S]*return;" "debug/manual pitch should not fire during warmup"
Assert-Contains "StrikeZone.OnPitchFired ignores warmup" $strikeZone "OnPitchFired[\s\S]*BallManager\.IsWarmupPhase\(\)[\s\S]*Reset\(\)[\s\S]*return;" "pitch fired must be ignored during warmup"
Assert-Contains "StrikeZone.Tick ignores warmup" $strikeZone "Tick\(float dt\)[\s\S]*BallManager\.IsWarmupPhase\(\)[\s\S]*Reset\(\)[\s\S]*return;" "strike/ball resolution must not tick during warmup"
Assert-Contains "Warmup stops pitch audio sequence" $audio "newPhase\s*==\s*GamePhase\.Warmup[\s\S]*StopPitchForEveryone\(\)" "warmup must stop pitch intro/outro audio"

Write-Host "`nAudio routing" -ForegroundColor Cyan
$onStrike = Get-Region $atBat "public static void OnStrike" "public static void OnBall"
$onFlyOut = Get-Region $atBat "public static void OnFlyOut" "// Called by FoulDetector when ball lands in fair territory"
$recordOut = Get-Region $baseRunner "private static void RecordOut" "`r`n    }`r`n}"
$playOut = Get-Region $audio "public static void PlayOut()" "public static string GetSoundsFolder"
$playStrikeout = Get-Region $audio "public static void PlayStrikeout" "public static void PlayOut"
Assert-RegionFound "AtBatManager.OnStrike region exists" $onStrike "public static void OnStrike"
Assert-Contains "Strike three uses strikeout audio" $onStrike "PlayStrikeout\(BatterManager\.CurrentBatterClientId\)" "strikeout should use batterout audio"
Assert-NotContains "AtBatManager no longer routes outs through PlayBatterOut" $atBat "PlayBatterOut\(" "normal outs should not use batterout audio"
Assert-RegionFound "AtBatManager.OnFlyOut region exists" $onFlyOut "public static void OnFlyOut"
Assert-Contains "Fly outs use normal out audio" $onFlyOut "PlayOut\(\)" "fly outs should use youreout/out audio"
Assert-RegionFound "BaseRunnerTracker.RecordOut region exists" $recordOut "private static void RecordOut"
Assert-Contains "Force/tag outs use normal out audio" $recordOut "PlayOut\(\)" "runner outs should use youreout/out audio"
Assert-RegionFound "BaseballAudioManager.PlayOut region exists" $playOut "public static void PlayOut"
Assert-Contains "Normal out audio prefers youreout/out" $playOut "GROUP_YOURE_OUT[\s\S]*GROUP_OUT" "PlayOut should pick youreout/out"
Assert-NotContains "Normal out audio excludes batterout" $playOut "GROUP_BATTER_OUT" "PlayOut must not pick batterout"
Assert-Contains "Everyone hears the bat meet the ball" $audio "void PlayBattedBallContact\([\s\S]*?PlaySfxGroupAtThePlate\(GROUP_CONTACT_HIT, HIT_SFX_VOLUME, HIT_VOLUME_AWAY\);[\s\S]*void PlaySfxGroupAtThePlate\([\s\S]*?foreach \(ulong clientId in nm\.ConnectedClientsIds\)" "only the batter and who was on deck did, and no fielder"
Assert-RegionFound "BaseballAudioManager.PlayStrikeout region exists" $playStrikeout "public static void PlayStrikeout"
Assert-Contains "Strikeout audio uses batterout" $playStrikeout "GROUP_BATTER_OUT" "PlayStrikeout should pick batterout"

Write-Host "`nBot batter swing realism" -ForegroundColor Cyan
$startBotSwing = Get-Region $botAI "private static void StartBotSwing" "private static void UpdateBotSwing"
$updateBotSwing = Get-Region $botAI "private static void UpdateBotSwing" "private static void ReleaseStickPhysics"
Assert-RegionFound "StartBotSwing region exists" $startBotSwing "private static void StartBotSwing"
Assert-RegionFound "UpdateBotSwing region exists" $updateBotSwing "private static void UpdateBotSwing"
Assert-Contains "Bot batter drives stick input path" $botAI "StickRaycastOriginAngleInput\.ServerValue" "bot batter should use player stick input, not direct blade teleporting"
Assert-Contains "Bot batter releases stick physics" $botAI "ReleaseStickPhysics\(stick\)" "bot batter should keep normal stick rigidbody physics active"
Assert-NotContains "StartBotSwing does not kinematically move stick blade" $startBotSwing "DriveStickBladeKinematic\(" "bot batter setup must not MovePosition the stick blade"
Assert-NotContains "UpdateBotSwing does not kinematically move stick blade" $updateBotSwing "DriveStickBladeKinematic\(" "bot batter swing must not MovePosition the stick blade"
Assert-NotContains "StartBotSwing does not force stick kinematic" $startBotSwing "isKinematic\s*=\s*true" "bot batter setup should not set stick kinematic"
Assert-NotContains "UpdateBotSwing does not force stick kinematic" $updateBotSwing "isKinematic\s*=\s*true" "bot batter swing should not set stick kinematic"
Assert-Contains "Bot swing input clamps to Puck limits" $botAI "ClampStickAngle\(PlayerInput input" "bot stick input should stay inside player input limits"

Write-Host "`nBot fielder autonomy" -ForegroundColor Cyan
$airCatchWatcher = Read-RepoText "src\Server\BallAirCatchWatcher.cs"
Assert-Contains "Bot fielder predicts the ball's way" $botAI "private static float TimeToBall\([\s\S]*ball\.PredictTrajectory\([\s\S]*flight\.GetPosition\(time\)" "fielders should go where the ball will be (the game's own flight formula), not chase where it is"
Assert-Contains "Quickest bot fielder goes for the ball" $botAI "SelectBestBotFielder\(Puck ball\)[\s\S]*TimeToBall\(player,\s*ball" "the fielder who can have the ball first should take it"
Assert-Contains "Bot fielder covers force base" $botAI "UpdateBaseCover\(projectedPlay,\s*activeBotFielderId\)" "defense should send a second bot to cover force-play targets"
Assert-Contains "Bot fielder plans defensive play" $botAI "PlanDefensivePlay\(state\.Ball\.transform\.position\)" "fielders should choose force/tag targets after controlling the puck"
Assert-Contains "Bot fielder throws to planned target" $botAI "ExecuteBotFielderThrow\(state\)" "fielders should throw after fielding instead of only touching the puck"
Assert-Contains "Bot fielder can trigger fly out catch" $airCatchWatcher "public\s+static\s+bool\s+TryBotCatch\(Stick stick,\s*Puck targetPuck\)" "bot fielders should be able to complete fly outs without relying on human stick collisions"
Assert-Contains "Without the button only a fly off the bat stays on a stick" $airCatchWatcher "void TryCatchWithStick\([^)]*\)\s*\{\s*if \(!battedAirCatchable\) return;" "throws, bounces and a ball that was lifted stuck to the stick, so nobody could throw them on"

Write-Host "`nCatcher role and player locking" -ForegroundColor Cyan
$teamRole = Get-Region $positionManager "public static PlayerRole GetRoleForPosition(BaseballPosition pos, PlayerTeam team)" "public static void ApplyCurrentRoleForHalf"
Assert-RegionFound "team-aware catcher role region exists" $teamRole "GetRoleForPosition(BaseballPosition pos, PlayerTeam team)"
Assert-Contains "Catcher is attacker during warmup" $teamRole "IsWarmupPhase\(\)[\s\S]*PlayerRole\.Attacker" "warmup catcher should not be goalie"
Assert-Contains "Only defending catcher is goalie" $teamRole "team\s*==\s*InningManager\.FieldingTeam\s*\?\s*PlayerRole\.Goalie\s*:\s*PlayerRole\.Attacker" "batting-team catcher should be attacker"
Assert-Contains "TransitionPlayerToPlay uses team-aware role" $positionManager "void TransitionPlayerToPlay\([\s\S]*GetRoleForPosition\(pos,\s*team\)" "real catcher role should be set by current half"
Assert-Contains "Half-inning setup refreshes player roles" (Read-RepoText "src\Shared\BatterManager.cs") "ServerHooks\.RefreshRolesForHalf\(\)" "role changes should be applied on half-inning setup via the ServerHooks indirection"
Assert-Contains "Fielding teleports apply current roles" $spawnPointManager "TeleportFieldingTeamToSpawns[\s\S]*ServerHooks\.ApplyRoleForHalf\(player\)" "fielding catcher should respawn as goalie when needed"
Assert-Contains "Human fielder sticks stay free while movement unlocks" $botAI "isFielder\s*&&\s*!BotIdentity\.IsFakeClientId\(player\.OwnerClientId\)" "human fielders should not have sticks frozen during live play"

Write-Host "`nBot lifecycle and cleanup" -ForegroundColor Cyan
Assert-Contains "DebugCommandHandler listens for player removal" $debugCommands "Subscribe<PlayerDespawned>\(OnPlayerRemoved\)[\s\S]*void OnPlayerRemoved\([\s\S]*CountRealPlayers\(\)\s*>\s*0\)\s*return;[\s\S]*ClearBots\(\)" "bots should clear when the last real player leaves"
Assert-Contains "FaceOff autofill requires real players" $debugCommands "phase\s*==\s*GamePhase\.FaceOff[\s\S]*CountRealPlayers\(\)\s*==\s*0[\s\S]*return;" "bot autofill must not run with no real players"
Assert-Contains "FillBots requires real players" $debugCommands "FillBots\(ulong sender\)[\s\S]*CountRealPlayers\(\)\s*==\s*0[\s\S]*not spawning bots" "manual/auto fill should not spawn bots into empty server"
Assert-Contains "ClearBots scans active fake clients" $debugCommands "void ClearBots\(\)[\s\S]*PuckPlayers\.All[\s\S]*IsFakeClientId\(player\.OwnerClientId\)" "ClearBots should remove orphan fake players, not only list members"
Assert-Contains "ClearBots clears fielder movement" $debugCommands "ClearAllFielderMovement\(\)" "bot cleanup should stop fielder AI"
Assert-Contains "ClearBots clears runner movement" $debugCommands "ClearAllRunnerMovement\(\)" "bot cleanup should stop runner AI"
Assert-Contains "Bots take no place on the server" $debugCommands "FreePlace\(fakeId\);[\s\S]*void FreePlace\([\s\S]*?ConnectedClientsList as List<NetworkClient>\)\?\.Remove\(client\)" "the game counts its clients for the server browser and when it turns people away"
Assert-Contains "A bot's client goes with the bot" $debugCommands "RemoveBot\(player\);[\s\S]*?DisconnectClient\(id\);[\s\S]*void RemoveBot\([\s\S]*?BotManager\.Server_DespawnBot\(bot\);" "a client that stays is counted as a player long after baseball"
Assert-Contains "No bot comes after the bots are cleared" $debugCommands "void ClearBots\(\)\s*\{[^}]*StopAllCoroutines\(\);\s*botFillInProgress = false;" "one that was still on its way would be left in the next game mode"
Assert-Contains "A position people leave gets its bot back" $debugCommands "void Update\(\)[\s\S]*?BaseballState\.PrePitch && Managers\.Game\?\.Phase == GamePhase\.Play\) FillGaps\(\);" "without a pitcher the next pitch never comes"

Write-Host "`nCharacters and positions" -ForegroundColor Cyan
Assert-Contains "No character stays when its player leaves the field" (Read-RepoText "src\Server\BaseballGameMode.cs") "void HandlePlayerPhaseChanged\([\s\S]*?PuckApiCompat\.DespawnCharacter\(player\);[\s\S]*?newPhase != PlayerPhase\.Play" "the game overlooks one without a stick, and its camera then holds the player's view at home plate"
Assert-Contains "No character stays when its bot goes" $debugCommands "void RemoveBot\([\s\S]*?PuckApiCompat\.DespawnCharacter\(bot\);[\s\S]*?BotManager\.Server_DespawnBot\(bot\);" "the game overlooks one without a stick"
$characterCleanup = Read-RepoText "src\Shared\PlayerCharacterCleanup.cs"
Assert-Contains "Nobody bumps into a character that is gone" $characterCleanup "\[HarmonyPatch\]\s*internal static class DisappearedCharacters[\s\S]*typeof\(PlayerBody\), nameof\(PlayerBody\.OnNetworkDespawn\)[\s\S]*typeof\(Stick\), nameof\(Stick\.OnNetworkDespawn\)[\s\S]*GetComponentsInChildren<Collider>\(true\)\) collider\.enabled = false;" "whoever took over a bot's position appeared inside it, and was thrown kilometres away"
Assert-Contains "The camera goes with an old body" $characterCleanup "GetComponentsInChildren<NetworkObject>\(true\)\)[\s\S]*?part\.Despawn\(true\);[\s\S]*?networkObject\.Despawn\(true\);" "camera and stick positioner are objects of their own, and stay if only the body goes"
Assert-Contains "Outfielders have a position object on the server" $spawnPointManager "void CreateOutfieldPositions\(\)\s*\{\s*if \(NetworkManager\.Singleton == null\) return;" "other mods read Player.PlayerPosition in every physics step, and without it outfielders couldn't move"
Assert-Contains "Runners keep their position object when a match starts" (Read-RepoText "src\Server\BaseballGameMode.cs") "TransitionPlayerToPlay\(player, player\.Team, position\);[\s\S]*?else PositionManager\.MirrorPuckSlot\(player, player\.Team, position\);" "they are in Play before everyone else, so nothing gave them back what the game had taken"
Assert-Contains "Hockey's places are read when the arena loads" ((Read-RepoText "src\Plugin.cs") + (Read-RepoText "src\Shared\HockeyPlaces.cs") + $spawnPointManager) "HockeyPlaces\.Initialize\(\);[\s\S]*sceneLoaded \+= OnSceneLoaded;[\s\S]*HockeyPlaces\.Restore\(\);" "a moment later a client has the server's, and the position picker stayed wrong in the other modes"
Assert-Contains "The position spots stay when the arena changes its size" $spawnPointManager "foreach \(var thing in places\)[\s\S]*?thing\.Key\.position = thing\.Value;[\s\S]*Place\(t, SelectionCamPos\);[\s\S]*Place\(slot\.transform, newPos\);" "they belong to the arena, and CompetitiveAdjustments resizes it at any time: for clients after they joined"
Assert-Contains "Leaving the field is no way around an out" $baseRunner "void PruneMissingRunners\(\)[\s\S]*?CurrentState == BaseballState\.InPlay\)\s*\{\s*RecordOut\(" "a runner about to be out could just open position select"
Assert-Contains "Whoever takes another position stops running" $baseRunner "bool IsLiveRunner\(ulong clientId\) => liveRunners\.Contains\(clientId\) && !gaveUp\.Contains\(clientId\);" "back with a new position before the ball came down they were runners in the dugout, and could walk around there"
Assert-Contains "Every new position gives up the base" $positionManager "if \(player\.Phase == PlayerPhase\.Play\) Server_Release\(player\);\s*BaseRunnerTracker\.GiveUpBase\(clientId\);[\s\S]{0,120}?ForceSetPosition\(clientId, team, requestedPos\);" "a quick change of position left no moment without a character"
Assert-Contains "A new position is where they go back to after the play" $positionManager "SpawnPointManager\.ForgetSpotAtPitch\(clientId\);\s*ForceSetPosition\(clientId, team, requestedPos\);" "they were put back at the old one, inside the bot that has it now"
Assert-Contains "A bot on base isn't moved to another position" $positionManager "bool isBusy = BaseRunnerTracker\.IsLiveRunner\(ownerId\) \|\| BatterManager\.IsBatter\(ownerId\);" "its new character ran on from the dugout"

Write-Host "`nIn-game diagnostics hooks" -ForegroundColor Cyan
Assert-FileExists "BaseballDiagnostics file exists" "src\Server\BaseballDiagnostics.cs"
Assert-Contains "Mode starts diagnostics" $baseballMode "BaseballDiagnostics\.Initialize," "starting baseball should start server diagnostics"
Assert-Contains "Mode stops diagnostics" $baseballMode "BaseballDiagnostics\.Shutdown\)" "leaving baseball should stop diagnostics"
Assert-Contains "Diagnostics emit [diag] log marker" $diagnostics "\[diag\]" "diagnostics logs should be grep-friendly"
Assert-Contains "Diagnostics exposes request file" $diagnostics "request\.txt" "diagnostics should support file-triggered smoke tests"
Assert-Contains "Diagnostics writes response file" $diagnostics "response\.json" "diagnostics should write machine-readable smoke responses"
Assert-Contains "Diagnostics writes heartbeat file" $diagnostics "heartbeat\.txt" "diagnostics should expose a server-ready heartbeat"
Assert-Contains "Diagnostics command runner exists" $diagnostics "public\s+static\s+DiagnosticResult\s+Run\(string scenario\)" "diagnostics should be callable by debug command"
Assert-Contains "Warmup diagnostic exists" $diagnostics "CheckWarmupState\(\)" "warmup regression should be diagnosable in-game"
Assert-Contains "Catcher-role diagnostic exists" $diagnostics "CheckCatcherRoles\(\)" "catcher role regression should be diagnosable in-game"
Assert-Contains "Bot-cleanup diagnostic exists" $diagnostics "CheckBotCleanup\(\)" "bot cleanup regression should be diagnosable in-game"
Assert-Contains "Bot-batter diagnostic exists" $diagnostics "CheckBotBatterSwing\(\)" "bot batter regression should be diagnosable in-game"
Assert-Contains "Ball-state diagnostic exists" $diagnostics "CheckBallState\(\)" "ball state regression should be diagnosable in-game"
Assert-Contains "Debug command exposes diagnostics" $debugCommands "case\s+`"diag`"[\s\S]*RunDiagnostics\(senderClientId,\s*args\)" "debug command handler should expose scenario diagnostics"
Assert-Contains "Debug command exposes diag_all" $debugCommands "case\s+`"diag_all`"[\s\S]*RunDiagnostics\(senderClientId,\s*`"all`"\)" "debug command handler should expose full diagnostics"
Assert-Contains "Debug menu has diagnostics tab" $debugMenu "DrawDiagnosticsTab\(\)" "debug menu should expose diagnostic commands"
Assert-Contains "Debug menu can run all diagnostics" $debugMenu "SendCmd\(`"diag_all`"\)" "debug menu should run all diagnostics"
Assert-Contains "Debug menu can run scenario diagnostics" $debugMenu "SendCmd\(`"diag`",\s*`"warmup_state`"\)" "debug menu should run scenario diagnostics"
Assert-FileExists "Autonomous smoke runner exists" "tools\autonomous_smoke.ps1"
Assert-FileExists "Autonomous smoke cmd wrapper exists" "tools\autonomous_smoke.cmd"
Assert-Contains "Smoke runner launches dedicated server" $smokeRunner "Puck Dedicated Server[\s\S]*Start-Process" "smoke runner should launch the dedicated server"
Assert-Contains "Smoke runner requests diagnostics" $smokeRunner "request\.txt[\s\S]*Move-Item" "smoke runner should write diagnostic request file"
Assert-Contains "Smoke runner parses diagnostic response" $smokeRunner "response\.json[\s\S]*ConvertFrom-Json" "smoke runner should parse machine-readable response"
Assert-Contains "Smoke runner scans logs" $smokeRunner "Assert-LogClean" "smoke runner should fail on server log errors"

Write-Host "`nOut eligibility and state regressions" -ForegroundColor Cyan
$forceOuts = Get-Region $baseRunner "private static bool CheckBallAtBase" "private static void CheckTagOuts"
$tagOuts = Get-Region $baseRunner "private static void CheckTagOuts" "private static bool IsOverrunningFirst"
$ballAtBase = Get-Region $baseRunner "private static bool BallAtBase" "public static bool DefenceHasBall"
$defenceHasBall = Get-Region $baseRunner "public static bool DefenceHasBall" "public static bool IsFielderNear"
Assert-Contains "Force outs require fielding-team touch" $ballAtBase "PuckLastTouchedByTeam\s*==\s*InningManager\.FieldingTeam" "batting-team contact should not create force outs"
Assert-Contains "Tag outs require fielding-team touch" ($tagOuts + $defenceHasBall) "if\s*\([^\r\n]*!DefenceHasBall\(\)\)\s*return;[\s\S]*PuckLastTouchedByTeam\s*!=\s*InningManager\.FieldingTeam\)\s*return false;" "batting-team contact should not create tag outs"
Assert-Contains "Force outs are checked at every forced base" $forceOuts "foreach\s*\(var kvp in forcedRunners\)[\s\S]*DefencePlaysBase\(kvp\.Value\)" "bases-loaded force plays should include home plate"
Assert-Contains "A hit alone gets nobody out" $baseRunner "bool DefencePlaysBase\(int baseIdx\) =>\s*BallAtBase\(baseIdx\) && \(BallManager\.WasThrown \|\| DefenceHasBall\(\)\)" "a hit that rolled over first base got the batter out"
Assert-Contains "A touch is a real contact" (Read-RepoText "src\Server\BallAudioCollisionWatcher.cs") "BallManager\.RegisterTouch\(GetOtherPlayer\(collision, stick\), stick\)" "standing near the ball is not playing it"
Assert-NotContains "Being near the ball is no touch" $ballManager "near-puck|LAST_TOUCH_RADIUS" "a hit that came past a fielder's stick got the batter out"
$endPitch = Get-Region $atBat "private static void EndPitch" "public static void OnHit"
Assert-RegionFound "AtBatManager.EndPitch region exists" $endPitch "private static void EndPitch"
Assert-NotContains "A pitch that isn't hit starts no play" $endPitch "BeginPlay" "nobody steals"
Assert-Contains "Only a hit lets runners go on" $baseRunner "bool CanAdvance => FoulDetector\.BallInPlay\s*\|\| GameStateManager\.CurrentState == BaseballState\.InPlay && !pickoffPlay;[\s\S]*if \(!CanAdvance \|\| mustTagUp\.Contains\(id\) \|\| !Touches\(pos, next\)\) continue;" "nobody steals, not even on a throw to a base"
Assert-Contains "Bots don't steal either" $botAI "bool WantsNextBase\([^)]*\)\s*\{\s*if \(!BaseRunnerTracker\.CanAdvance" "they wait for the hit like everyone else"
Assert-Contains "Bots throw where somebody is" $botAI "float coverSeconds = CoverSeconds\(target, thrower\);[\s\S]*Reason = `"nobody to get out`"" "a ball thrown to an empty base gives the runners everything"
Assert-Contains "Batter contact records batting-team last touch" $ballManager "RegisterBatterHit\(\)[\s\S]*SetPuckLastPlayedBy" "batter hit should explicitly record batting-team puck play"
Assert-Contains "Ball respawn clears fielder AI movement" $ballManager "Server_RespawnBall\(\)[\s\S]*ClearAllFielderMovement\(\)" "fielders should reset between plays"
Assert-Contains "Ball respawn returns fielders" $ballManager "void Server_RespawnBall\([\s\S]*ReturnFielders\(afterPlay\)" "fielders should reset between plays"

Write-Host "`nEnd of the game" -ForegroundColor Cyan
$innings = Read-RepoText "src\Shared\InningManager.cs"
$decided = Get-Region $innings "private static bool IsDecided" "private static void FinishGame"
$endPlay = Get-Region $baseRunner "private static void EndPlay" "private static void ResolveSharedBases"
Assert-Contains "Red gets its turn in extra innings" $decided "HomeRuns\s*>\s*AwayRuns\s*&&\s*Half\s*==\s*1\s*&&\s*halfOver" "Blue may only win after Red has batted"
Assert-Contains "Red wins without a bottom half it doesn't need" $decided "AwayRuns\s*>\s*HomeRuns\)\s*return\s*Half\s*==\s*1\s*\|\|\s*halfOver" "Red ahead after the top, or in the bottom, ends the game"
Assert-Contains "Walk-offs wait for the end of the play" $endPlay "FlushPendingBatterResult[\s\S]*Server_EndIfWon\(\)\)\s*return;[\s\S]*Server_RespawnBall\(\)" "a force out can still take the winning run back"
Assert-Contains "Bases-loaded walks can win the game" $atBat "TeleportForcedRunnersToBases\(\);[\s\S]*!InningManager\.Server_EndIfWon\(\)\)\s*EndPitch\(\)" "a run walked in should end the game"
Assert-Contains "Bots don't pitch after the game" $botAI "!BallManager\.IsBallLive\s*\|\|\s*InningManager\.GameOver" "auto-pitch should stop when the game is over"
Assert-Contains "Inning sync reads added fields only if sent" $innings "if\s*\(reader\.Length\s*>\s*reader\.Position\)" "an older server sends fewer fields"
Assert-Contains "Painted sheets have no colliders" (Read-RepoText "src\Shared\StadiumReplacer.cs") "GetComponent<Collider>\(\) != null \|\| IsPaintedOnField\(smr\.gameObject\)" "shadow edges stop a rolling ball"
$stadium = Read-RepoText "src\Shared\StadiumReplacer.cs"
Assert-Contains "The arena stays hidden next to other mods" $stadium "ModeRunner\.Ticked \+= Tick;[\s\S]*renderer\.forceRenderingOff = true;" "CompetitiveAdjustments switched the glass pillars on again"
Assert-NotContains "Hiding the arena leaves Renderer.enabled alone" $stadium "enderer\.enabled = false" "other mods use it themselves, and switch it on again"
Assert-Contains "Nobody else draws the arena" $stadium "OTHER_DRAWER = ""CompAdjustProxyDrawer"";" "CompetitiveAdjustments draws large goals without a renderer"
Assert-NotContains "Nobody dives" $baseballMode "Dive" "diving was taken out, on both sides"

Write-Host "`nRunner traversal" -ForegroundColor Cyan
Assert-Contains "Base touch rejects occupied bases" $baseRunner "IsHeldByOtherRunner\(id,\s*next\)\)\s*continue;" "runners should not be credited with a base still held by the runner ahead"
Assert-Contains "Bot runner tracks bases" $botAI "class RunnerPlan[\s\S]*runnerPlans" "bot runners should plan from base to base, not to loose world positions"
Assert-Contains "Bot runner routes through next base" $botAI "if\s*\(plan\.Going\)\s*Skate\(player,\s*GetBasePos\(next\)" "bot runners should traverse bases in order"
Assert-Contains "Bot runner yields before passing" $botAI "bool CanTakeBase\([\s\S]*!IsNextBaseFree\(id,\s*target\)\)\s*return false;" "bot runners should not pass live runners ahead on the base path"
Assert-Contains "Runners who left early can be doubled off" $forceOuts "foreach\s*\(ulong id in mustTagUp\)[\s\S]*DefencePlaysBase\(runnerLastBase\[id\]\)" "runners must tag up on a caught fly"
Assert-Contains "Batter may overrun first base" $tagOuts "IsOverrunningFirst\(id,\s*pos\)" "the batter should be safe running through 1B"
Assert-Contains "Weak throws come back to the pitcher" $ballManager "IsWarmupPhase\(\)\)\s*\{[\s\S]*CheckFailedPitch\(\)[\s\S]*IsOutOfPitchersReach\(\)[\s\S]*body\.transform\.position" "a ball resting out of the pitcher's reach should go back; the reach is measured from the pitcher"
$networkBounds = Read-RepoText "src\Shared\NetworkBoundsPatches.cs"
Assert-Contains "Positions are unpacked through a static method" $networkBounds "nameof\(Unpack\)[\s\S]*static Vector3 Unpack\(ref SynchronizedObjectData" "patching SynchronizedObjectData.GetPosition itself puts everyone at (0,0,0) on Mono"
Assert-Contains "The range of positions comes after another mod's" $networkBounds "OTHER_RANGE = ""compadjust\.syncrange"";[\s\S]*\[HarmonyAfter\(OTHER_RANGE\)\]\s*private static IEnumerable<CodeInstruction> Transpiler\(" "in a larger arena CompetitiveAdjustments has limits of its own, and the field is larger than those"
Assert-Contains "That range is found whatever stands there" $networkBounds "IsLimit\(codes\[i - 2\]\) && IsLimit\(codes\[i - 1\]\)[\s\S]*OpCodes\.Ldc_R4\s*\|\| code\.opcode == OpCodes\.Call" "the other mod's calls are there then and not the game's numbers"
Assert-Contains "Pickoffs between pitches" $ballManager "IsWarmupPhase\(\)\)\s*\{[\s\S]*CheckPickoffThrow\(\)" "a ball thrown off the mound should be live while runners are on"

Write-Host "`nHockey crowd" -ForegroundColor Cyan
$crowdPatches = Read-RepoText "src\Shared\CrowdPatches.cs"
Assert-Contains "Nobody sits down while baseball is on" $crowdPatches "typeof\(CrowdManager\), ""RegisterCrowdPosition""\)\][\s\S]*Prefix\(\) => !seatsClosed;" "other mods seat spectators later and without the game's event, in the middle of the field"

Write-Host "`nLength of a match" -ForegroundColor Cyan
$baseballGameMode = Read-RepoText "src\Server\BaseballGameMode.cs"
Assert-Contains "A match has 7 innings" ((Read-RepoText "src\Server\BaseballConfig.cs") + (Read-RepoText "src\Shared\InningManager.cs")) "int innings \{ get; set; \} = 7;[\s\S]*int RegulationInnings \{ get; set; \} = 7;" "server and clients start from the same number"
Assert-Contains "Config files with the old default follow" $baseballGameMode "if \(!IsInitialized\) UpdateFile\([\s\S]*Regex\.IsMatch\(text, [^\n]*version[^\n]*\) return;" "the game writes every default into the file, so a server that has run before would keep its 9 innings; with a version in it the number is the owner's"

Assert-NotContains "New bots get new ids" (Get-Region $debugCommands "private static void ClearBots()" "private static void FreePlace") "botIndex\s*=" "the clients of cleared bots go at the end of the frame, and took new bots with the same ids along: a match started again had no pitcher for two seconds"
Assert-Contains "A match out of the warmup puts people back" $baseballGameMode "bool isWarmup = GameManager\.Phase == GamePhase\.Warmup;\s*base\.StartGame\(GamePhase\.Warmup\);[\s\S]{0,200}if \(isWarmup\) PreparePlayersForGamePhase\(GamePhase\.Warmup\);" "the game takes everyone off their position, and without a change of phase nobody gets it back"
Assert-Contains "Every match begins with its bots and the opening" $debugCommands "before == GamePhase\.Warmup \|\| phase == GamePhase\.FaceOff[\s\S]*?StartCoroutine\(AutoFillBots\(\)\)[\s\S]*?IEnumerator AutoFillBots\(\)[\s\S]*?SceneServer\.Opening\(\);" "with bots from the warmup there was no line-up, and nobody said Play ball"

Write-Host "`nScenes between plays" -ForegroundColor Cyan
$scenes = Read-RepoText "src\Shared\Scenes.cs"
$sceneServer = Read-RepoText "src\Server\SceneServer.cs"
$sceneView = Read-RepoText "src\Client\SceneView.cs"
$sceneActors = Read-RepoText "src\Client\SceneActors.cs"
$sceneCards = Read-RepoText "src\Client\SceneCards.cs"
$filmCamera = Read-RepoText "src\Client\FilmCamera.cs"
$benchView = Read-RepoText "src\Client\BenchView.cs"
Assert-Contains "Mode starts and stops the scenes" $baseballMode "SceneServer\.Initialize, SceneServer\.Shutdown\)[\s\S]*CardUI\.Initialize[\s\S]*SceneView\.Initialize, SceneView\.Shutdown\)" "server and view belong to the mode, and the view comes after all it covers"
Assert-Contains "No scenes when nobody can see them" $sceneServer "bool Play\(params[\s\S]*?\|\| !IsAnyoneWatching\(\)\) return false;[\s\S]*endsAt = " "bots and clients from before the scenes would only wait"
Assert-Contains "Nobody pitches into a scene" (Read-RepoText "src\Server\PitchingServer.cs") "ReadyAt[\s\S]{0,200}SceneServer\.ReadyAt" "the batter can't see the ball yet"
Assert-Contains "A pitch ends every scene" $sceneView "PitchView\.LastPitch > startedAt\)\s*\{\s*Stop\(\);" "whatever the server does, nobody may miss a pitch"
Assert-Contains "Scenes end when the player is needed elsewhere" $sceneView "if \(!IsInGame\(eye\)[\s\S]*OnLevelDespawned|OnLevelDespawned[\s\S]*if \(!IsInGame\(eye\)" "position select, team select and leaving need the game's own view"
Assert-Contains "The end of a scene puts everything back" ((Get-Region $sceneView "private void Stop()" "private static bool IsInGame") + (Get-Region $sceneActors "public void Release()" "// ---- the parts")) "film\.Switch\(false, null\);\s*actors\.Release\(\);[\s\S]*PutBack\(actor\);[\s\S]*BatView\.Refresh\(\);" "characters, bats and the game's camera"
Assert-NotContains "Scenes move only pictures" ($sceneView + $sceneActors + $benchView) "Rigidbody|\.Body\.transform\.(SetPos|position\s*=)|PlayerBody\.transform\.(SetPos|position\s*=)" "the bodies stay where the server has them"
Assert-Contains "No smeared pictures in scenes" $filmCamera "Add<MotionBlur>\(\)\.intensity\.Override\(0f\)[\s\S]*camera\.enabled = steady\.enabled = on;" "the camera jumps from shot to shot"
Assert-Contains "Both sides know the scene messages" ($sceneServer + $sceneView) "RegisterNamedMessageHandler\(SceneProtocol\.Audience[\s\S]*RegisterNamedMessageHandler\(SceneProtocol\.Play" "names live in Scenes.cs"
foreach ($picture in "playball.png", "batter_card.png", "batter_tab.png") {
    Assert-FileExists "scene picture: $picture" "assets\$picture"
    Assert-Contains "scene picture is used: $picture" $sceneCards ([regex]::Escape($picture)) "SceneCards loads it by name"
}

Write-Host "`nWaiting in the dugout" -ForegroundColor Cyan
$waiting = Read-RepoText "src\Shared\BatterManager.cs"
Assert-Contains "Back in the dugout is no longer at bat" ($waiting + $botAI) "bool IsBatter\(ulong clientId\) => CurrentBatterClientId == clientId && !satDown;[\s\S]*if \(CurrentBatterClientId == player\.OwnerClientId\) satDown = true;[\s\S]*bool isBatter  = BatterManager\.IsBatter\(player\.OwnerClientId\);" "a batter who was out or home while the play went on got their stick back and could walk off"
Assert-Contains "Everyone who waits is on their seat" ($waiting + $botAI) "void KeepOnBench\(Player player\)[\s\S]*> OFF_THE_SEAT\) TeleportToBench\(player\);[\s\S]*if \(isBench\) BatterManager\.KeepOnBench\(player\);" "a bot that gives up its place still sits there and throws the newcomer off"
Assert-Contains "Nobody is caught out and free" $atBat "BeginPlay\(`"fly caught`"\);\s*Player batter = BatterManager\.GetCurrentBatter\(\);\s*if \(batter != null\) BatterManager\.TeleportToBench\(batter\);" "with runners on, a caught batter stayed on the field"
Assert-Contains "A batter who left while the ball flew is forgotten" $baseRunner "if \(airborneBatterId != BatterManager\.CurrentBatterClientId\) airborneBatterId = ulong\.MaxValue;" "coming back they counted as a runner, and walked out of the dugout"
Assert-Contains "A home run counts without its batter" $atBat "AwardBases\(4, `"home run`", announceRuns: !batted\);" "the play never ended when the batter had left meanwhile"
Assert-Contains "Mode starts and stops the views from the dugout" $baseballMode "SceneView\.Shutdown\)[\s\S]*BenchView\.Initialize, BenchView\.Shutdown\)" "it comes after the scenes, which cover it"
Assert-Contains "Only those who wait may watch" $benchView "bool IsWaiting\([\s\S]*eye\.Type == GameCameraType\.Player[\s\S]*me\.Team == InningManager\.BattingTeam[\s\S]*IsInDugout\(" "at bat, on base and in the field everyone sees through their own eyes"
Assert-Contains "Flying keys don't reach the server" $sceneView "if \(!SceneView\.IsCovering && !BenchView\.IsFlying\) return;" "the character would push, jump and dash on its seat"

Write-Host "`nPitching by hand" -ForegroundColor Cyan
$pitchingServer = Read-RepoText "src\Server\PitchingServer.cs"
$stickThrow = Read-RepoText "src\Server\StickThrow.cs"
$heldThrow = Read-RepoText "src\Server\HeldThrow.cs"
$windupView = Read-RepoText "src\Client\WindupView.cs"
$pitchInput = Read-RepoText "src\Client\PitchInput.cs"
$pitchView = Read-RepoText "src\Client\PitchView.cs"
$pitchRecorder = Read-RepoText "src\Server\PitchRecorder.cs"
$whoHasIt = Get-Region $pitchingServer "private static Player WhoHasIt" "private static void Take"
Assert-Contains "Mode starts and stops pitching by hand" $baseballMode "PitchingServer\.Initialize, PitchingServer\.Shutdown\)[\s\S]*PitchView\.Initialize, PitchView\.Shutdown\)[\s\S]*PitchInput\.Initialize, PitchInput\.Shutdown\)" "server, view and input all belong to the mode"
Assert-Contains "Ball is in hand only before a pitch" $whoHasIt "BaseballState\.PrePitch \|\| StrikeZone\.IsPitchActive\) return null;[\s\S]*!BallManager\.IsBallLive \|\| InningManager\.GameOver \|\| PitchRecorder\.IsPlaying \|\| PitchRecorder\.IsRecording\) return null;" "a kinematic ball during a play would stop the game"
Assert-Contains "Older clients still shoot the ball off the mound" $pitchingServer "PitchesByHand\(ulong clientId\)[\s\S]*!PitchRecorder\.HasRecordings : chosen\.ContainsKey\(clientId\)" "a pitcher whose client never chose a pitch must find the ball on the mound"
Assert-Contains "Clients wait for a server with pitching by hand" $pitchInput "if\s*\(!PitchView\.Heard\)\s*return;" "an older server doesn't know the message"
Assert-Contains "Letting go in a swing throws the ball" ($pitchingServer + $heldThrow) "hand\.Step\(grip, pitcher, BallSpot\(0f\)[\s\S]*if \(!held\) return Ball\.OnStick;[\s\S]*else if \(IsInTime\(swungAt\)\) now = Ball\.Thrown;" "a click without a swing is no throw, and neither is a swing without the button"
$windUp = Get-Region $pitchingServer "private static bool WindUp(" "private static void EndWindup"
Assert-Contains "Nobody pitches without a windup" $pitchingServer "if \(!WindUp\(grip == Grip\.Held, now\)\) return;[\s\S]*case WindupStage\.Ready:\s*if \(now == HeldThrow\.Ball\.Thrown\) return true;" "pitchers waved their stick about until the ball came off it, and nobody could see it coming"
Assert-NotContains "A pitch can only leave when the windup is over" $windUp "return true;[\s\S]*return true;" "only WindupStage.Ready may say so"
Assert-Contains "Nobody gets around the windup" $ballManager "if \(pitcher\.HasValue && PitchingServer\.PitchesByHand\(pitcher\.Value\)[^\n]*\)\s*\{\s*Debug\.Log[^\n]*\s*Server_ResetBallToMound\(\);\s*return;\s*\}\s*if \(PitchingServer\.SecondsToWait > 0f\)" "a ball that was dropped next to the mound, or shot off it by a teammate, was a pitch that nobody saw coming"
Assert-Contains "A base stays with the runner it belongs to" $baseRunner "OrderByDescending\(GetProgress\)\s*\.ThenByDescending\(id => runnerLastBase\.TryGetValue\(" "with two people on 2nd base at the end of a play, both could end up on 1st"
Assert-Contains "A pitch that was announced stays announced" $pitchingServer "return told\.windup != WindupStage\.Ready && left > BOT_WINDUP - Pitching\.WindupSeconds \?" "with the clock running out the ring opened again just before the ball came"
Assert-Contains "One hold of the button is one windup" $windUp "else if \(hand\.IsWasted \|\| [\s\S]*EndWindup\(WindupStage\.Spent, button\);[\s\S]*if \(!button \|\| letGoFirst \|\| Time\.time < nextWindup\) return false;" "whoever swings without letting go has to begin again"
Assert-Contains "The server's own pitches have a windup too" ($botAI + $pitchingServer) "PitchingServer\.ThrowsItselfIn\(delay - prePitchTimer\);[\s\S]*Time\.frameCount - throwsItself > 1 \|\| left > BOT_WINDUP\) return its;" "the batter has to see those of bots as well, and of people whose clock runs out"
Assert-Contains "Who takes the mound has a clock of their own" $botAI "if \(pitcherId != timedPitcher\)\s*\{\s*timedPitcher = pitcherId;\s*prePitchTimer = 0f;" "a bot that took over from a person threw at once"
Assert-Contains "Everybody sees and hears the windup" ($baseballMode + $windupView) "WindupView\.Initialize, WindupView\.Shutdown\)[\s\S]*GraphicsDeviceType\.Null\) return;[\s\S]*SceneView\.IsCovering \? WindupStage\.None : PitchView\.Windup" "a pitch has to be announced, but not during a scene"
Assert-Contains "The button holds any ball on a fielder's stick" $airCatchWatcher "== Grip\.Held && CanBeHeld\(\)\) Hold\(stick\);\s*else TryCatchWithStick\(stick, collision\);" "without it a ball bounces off as in hockey"
Assert-Contains "A ball on a fielder's stick goes nowhere else" ($airCatchWatcher + (Read-RepoText "src\Server\FoulDetector.cs")) "FoulDetector\.OnHeld\(at\);[\s\S]*void OnHeld\(Vector3 at\)[\s\S]*Resolve\(fair: !foul\);" "fair or foul would stay open for as long as they hold it"
Assert-Contains "A pitch starts clear of the ground" $pitchingServer "ball\.Rigidbody\.position \+ Vector3\.up \* OFF_THE_GROUND" "a low swing left the ball touching the mound, so it didn't bend and rolled to the plate"
Assert-Contains "Pulling the stick back isn't a swing" ($stickThrow + $heldThrow) "sure = !onFarSide \|\| pulledBack;[\s\S]*Vector2\.Distance\(aim, aimedFrom\) >= AIM_MOVES[\s\S]*swungThrough = swung && sure && fast;[\s\S]*if \(Swing\.IsSure\) surelyAt = Time\.time;" "a stick that is pulled back fast swings forward again by itself, and from the far side it comes forward first: it would cost them the windup"
Assert-Contains "A slow backhand throws if they let go in it" $stickThrow "slowest = onFarSide && !swungThrough \? SLOWEST_BACKHAND : SLOWEST;[\s\S]*bool fast = top >= SLOWEST;[\s\S]*if \(fast\) StartOver\(\);\s*else if \(swung\) slowest = top" "the stick comes forward more slowly from that side, and the ball stayed on it"
Assert-Contains "Older servers still get the click" $pitchInput "TakesButton => PitchView\.HaveBall && !PitchView\.BySwing[\s\S]*PitchView\.ByButton \? MayHoldBall\(PuckPlayers\.Local\) : mine && !PitchView\.BySwing" "there the button throws when it is let go, or does nothing"
Assert-Contains "Older clients can read what the server says of a pitch" ($pitchingServer + $pitchView) "SecondsToWait \* 10f\)\)\);[^\n]*\n\s*writer\.WriteValueSafe\(\(byte\)\(PitchProtocol\.ByButton \| PitchProtocol\.LongReach\)\);[^\n]*\n\s*writer\.WriteValueSafe\(\(byte\)told\.windup\);[\s\S]*if \(reader\.Length > reader\.Position\) reader\.ReadValueSafe\(out newWindup\);" "only append fields, and read them only if they are there"
Assert-Contains "The batter gets time to be ready" $pitchingServer "AFTER_PITCH = 3f, NEW_BATTER = 5f;[\s\S]*ThrowToBase\(at, effort\);\s*return;\s*\}\s*if \(SecondsToWait > 0f\)" "pitchers threw before the batter could hold the bat back; a throw to a base may come at any time"
Assert-Contains "Older clients have to wait too" $ballManager "if \(PitchingServer\.SecondsToWait > 0f\)[\s\S]*?Server_ResetBallToMound\(\);[\s\S]*?return;[\s\S]*?StrikeZone\.OnPitchFired\(speed\);" "they shoot the ball off the mound"
Assert-Contains "The pitch clock still runs out" $botAI "if \(PitchingServer\.SecondsToWait > 0f\) delay = Mathf\.Max\(" "without the condition a pitcher never runs out of time"
Assert-Contains "No throws to a base without a runner" $pitchingServer "if \(!BaseRunnerTracker\.HasRunner\(to\)\)" "nobody takes them, and the ball rolls away"
$plays = [regex]::Matches($ballManager + $pitchingServer + $botAI, 'BaseRunnerTracker\.BeginPlay\([^;]*;') | ForEach-Object Value
Assert-NotContains "Nobody advances on a throw to a base" (($plays | Where-Object { $_ -notmatch 'pickoff: true\);$' }) -join "`n") "BeginPlay" "a play that begins without a hit has to say so"
Assert-Contains "Moving the ball takes it out of the hand first" $ballManager "void Server_ResetBallToMound\([\s\S]*?PitchingServer\.LetGo\(\)" "the hand would pull the ball back"
Assert-Contains "Clients draw the strike zone the server calls" ($strikeZone + $pitchView) "StrikeZoneShape\.ToLocal[\s\S]*StrikeZoneShape\.PointAt\(-across, -up\)" "both sides should use StrikeZoneShape"
Assert-Contains "A pitch that touches the zone is a strike" ($strikeZone + (Read-RepoText "src\Shared\Pitching.cs")) "StrikeZoneShape\.Touches\(at, BallBody\.Radius\);[\s\S]*across \* across \+ up \* up <= radius \* radius" "some that just touched the frame were called balls"
Assert-Contains "The mark and the frame end where ball and zone end" $pitchView "up = 1f - 0\.5f \* width / StrikeZoneShape\.Half\.y;[\s\S]*\(Batting\.BallRadius - 0\.5f \* width\)" "a mark that touches the frame has to be a strike"
Assert-Contains "The batter can see through the mark" $pitchView "MARK_FADES = 2f, MARK_GONE = 2\.8f;[\s\S]*AtBatManager\.BatterId == me\.OwnerClientId \? Mathf\.InverseLerp\(MARK_GONE, MARK_FADES, since\)[\s\S]*mark = Outline\(ball, MARK_POINTS" "a filled one hid the pitcher"
Assert-Contains "A pitch that bounced is no strike" $strikeZone "inZone = !bounced && " "a ball in the dirt can't be called a strike"
Assert-Contains "Only what happened before the call counts" $strikeZone "if \(!pitchActive \|\| swung\) return;[\s\S]*void Resolve\(\)\s*\{\s*pitchActive = false;" "moving the bat after the ball is past must not make a strike"
Assert-Contains "The ball lies on the mound, not in it" $ballManager "Server_Spawn\(AboveGround\(PitcherSpawn\)[\s\S]*currentBall\.transform\.position = currentBall\.Rigidbody\.position = AboveGround\(PitcherSpawn\);" "the ground kicks up a ball that starts inside it"
Assert-Contains "Recorded pitches start on the mound, not in it" $pitchRecorder "MoundBallPosition = new Vector3\(-13\.576f, 0\.612f, 13\.581f\)" "the ground kicks up a ball that starts inside it"
Assert-Contains "Clearing the bots doesn't start itself again" $debugCommands "void OnPlayerRemoved\([\s\S]*?if \(clearingBots" "each bot that leaves raises the same event; without the guard the server crashes when the last person leaves"

Write-Host "`nBat" -ForegroundColor Cyan
$batView = Read-RepoText "src\Client\BatView.cs"
Assert-FileExists "Bat picture exists" "assets\bat.png"
Assert-Contains "Mode starts and stops the bat" $baseballMode "BatView\.Initialize, BatView\.Shutdown\)" "the batter should have a bat, and nobody after baseball"
Assert-Contains "Bat follows the batter" $batView "OnCountChanged \+= Refresh;[\s\S]*StickSpawned[\s\S]*AtBatManager\.BatterId" "the count message says who is at bat, and sticks are respawned"
Assert-Contains "The hockey stick comes back" $batView "void OnDestroy\(\)[\s\S]*forceRenderingOff = false" "the stick should be visible again after the at-bat"
Assert-NotContains "Bat is only a picture" $batView "AddComponent<[A-Za-z]*Collider>" "the server works out the contact by itself"

Write-Host "`nBatting" -ForegroundColor Cyan
$battingServer = Read-RepoText "src\Server\BattingServer.cs"
$battingView = Read-RepoText "src\Client\BattingView.cs"
$batterManager = Read-RepoText "src\Shared\BatterManager.cs"
$pushBack = Get-Region $battingServer "public static void PushBack" "private static void GuardPitch"
$guardPitch = Get-Region $battingServer "private static void GuardPitch" "public static void OnPitchFired"
$batting = Read-RepoText "src\Shared\Batting.cs"
$benched = Get-Region $batterManager "public static void TeleportToBench" "private static void PreparePlayerBodyForTeleport"
Assert-Contains "Mode starts and stops batting" $baseballMode "BattingServer\.Initialize, BattingServer\.Shutdown\)[\s\S]*BattingView\.Initialize, BattingView\.Shutdown\)" "the box, the bat and the yellow line all belong to the mode"
Assert-Contains "The server hits with the bat it holds" $battingServer "Batting\.Hold\([\s\S]*Batting\.Meet\(" "the contact should come from Batting.cs"
Assert-Contains "Players see the bat that hits" $batView "Batting\.Hold\([\s\S]*MakeBat\(Batting\.Length" "both sides should use Batting.cs"
Assert-Contains "The batter's stick touches nothing" $battingServer "quiet\.Rigidbody\.excludeLayers = stickAndBall" "the hockey stick is longer than the bat and hits the ball anywhere"
Assert-Contains "Nobody gets to the batter before the hit" $battingServer "BaseballState\.PrePitch \|\| StrikeZone\.IsPitchActive\)\) MakeRoom\(up\)" "people could skate into the batter"
Assert-Contains "The room leaves frozen players alone" $pushBack "rb\.isKinematic \|\| rb\.constraints == RigidbodyConstraints\.FreezeAll\) return;" "bots and the pitcher are placed by others"
Assert-Contains "A pitch goes through everyone" $guardPitch "StrikeZone\.IsPitchActive[\s\S]*excludeLayers = wanted" "a pitch that hits someone on its way can't be called right"
Assert-Contains "The catcher gets the pitch nobody hit" $ballManager "passedBall\.Rigidbody\.excludeLayers = 0;[\s\S]*Server_Despawn\(passedBall\)" "it should reach the glove, and be gone when the next ball is there"
Assert-Contains "The hands go along with small steps" $battingServer "body\.SetPositionAndRotation\(spot, facing\);" "a frozen rigidbody doesn't move its transform, which the stick hangs on"
Assert-Contains "Batters walk far enough for every strike" $batting "Steps = new Vector2\(0\.5f, 0\.35f\);[\s\S]*CLOSER = 0\.07f, FURTHER = 0\.1f;" "a pitch on the inside or outside edge was an easy out"
Assert-NotContains "Nobody pulls a batter out of a corner of the box" (Get-Region $batterManager "private static void TeleportToBatterBox" "public static void QueueBatterAdvance") "ALREADY_AT_TARGET_TOLERANCE" "the corners are further from the middle of the box than that; Batting.IsInBox knows it all"
Assert-Contains "The bat is drawn as far out as the server holds it" ($batView + $pitchView) "Batting\.Choke\([^\r\n]*, PitchView\.LongReach\)[\s\S]*LongReach => \(flags & PitchProtocol\.LongReach\) != 0" "servers get a Workshop update later than players do"
Assert-Contains "On an older server the batter keeps their view" $battingView "IsInBox\([\s\S]*Quaternion\.Angle\([^\r\n]*Batting\.Facing\(" "servers get a Workshop update later than players do"
Assert-Contains "The wheel moves the bat, and is given back" $battingView "Turn\(input, choke\)[\s\S]*void StepOut\(\)[\s\S]*Turn\(player\.PlayerInput, blade\)" "after the at-bat the wheel turns the blade again"
Assert-Contains "Nobody on the bench has a stick" $benched "TakeStick\(" "people in the dugout played hockey"
Assert-Contains "Everyone has a seat of their own" $spawnPointManager "GetBenchPosition\(Player player\)[\s\S]*?GetSlotIndex\(PositionManager\.GetPositionForPlayer\(player\)\)" "two players sat in one place"
Assert-Contains "Nobody sits in the dugout's wall" $spawnPointManager "RedBenchPositions = Row\(new Vector3\(-7\.768f, 0f, -22\.732f\), new Vector3\(-21\.569f, 0f, -21\.570f\)\);\s*private static readonly Vector3\[\] BlueBenchPositions = Row\(new Vector3\(21\.559f, 0f, 21\.599f\), new Vector3\(22\.659f, 0f, 7\.742f\)\);" "the ninth seat was in the end wall, which threw the right fielder out of the dugout"
Assert-Contains "No stick reaches the batter" ($batting + $battingServer + $spawnPointManager) "RoomRadius = 9f;[\s\S]*CatcherBehind = 4\.6f[\s\S]*Batting\.RoomRadius[\s\S]*at\.z \+ Batting\.CatcherBehind[\s\S]*Catcher,\s*Batting\.CatcherSpot\(" "catchers reached in front of the batter"
Assert-Contains "Only the pitcher stands in the pitch's way" $battingServer "pitcher = [^;]*GetFieldingTeamPitcher\(\);[\s\S]*OwnerClientId == pitcher\) continue;\s*PushBack\(" "the batter has to see the ball come"
Assert-Contains "One swing for each pitch" $battingServer "if \(spent \|\| gone \|\| !Batting\.Meet\(" "a second try at the same ball made double hits"
Assert-Contains "A swing counts once the bat has come round" $battingServer "round = now >= THROUGH && now - from >= TURNED;" "half swings were called strikes"
Assert-Contains "A swing that has begun is seen to its end" $strikeZone "BattingServer\.IsSwinging \? LATE_SWING \+ SWING_TIME : LATE_SWING" "a late swing was called a ball"
Assert-Contains "A bat that isn't swung hits nothing" ($batting + $battingServer) "speed < SWINGS && \(!bunting \|\|[\s\S]*bunting = [^;]*StopInput\.ServerValue;" "the ball bounced off bats that were only held out; the stop key bunts"
Assert-Contains "On a foul the batter stays in the box" $atBat "OnContact\(FoulDetector\.GoingFoul \? NoBatter" "every foul took the batter's place and bat away"
Assert-Contains "A batter who stands ready is left alone" $batterManager "void TeleportToBatterBox\([\s\S]*?if \(IsReadyInBox\(player\)\) return;[\s\S]*void LockBatterInBox\(\)[\s\S]*?IsReadyInBox\(batter\)\) return;" "putting them in place again resets their bat"
Assert-Contains "The batting order stays the same for the whole match" $batterManager "void BuildLineup\([\s\S]*?lineup\.AddRange\([\s\S]*?!lineup\.Contains\(p\.OwnerClientId\)[\s\S]*int NextSlot\([\s\S]*?HasPosition\(lineup\[slot\]\) && !ServerHooks\.IsLiveRunner" "built anew each inning, somebody batted twice as soon as anyone had changed position or joined"
Assert-Contains "Changing position costs nobody their turn" (Get-Region $positionManager "public static void Server_Release" "TransitionPlayerToPlay") "BatterManager\.StopBatting\(player\.OwnerClientId\);" "only who leaves the team or the server is taken out of the order"
Assert-Contains "Runners wait for the hit" $baseRunner "\|\| CanAdvance \|\| [^\r\n]*GamePhase\.Play\) return;[\s\S]*way\.magnitude - LEAD_STOPS;[\s\S]*BattingServer\.PushBack\(rb, -way\.normalized, tooFar\);\s*GameTips\.LeadEnds\(id\);" "until then they get no further than a few steps from their base"
Assert-Contains "The ball stays above the ground" ($ballManager + $botAI + $pitchingServer + $airCatchWatcher) "RaiseSunkBall\(\);[\s\S]*Vector3 AboveGround\([\s\S]*rb\.position = BallManager\.AboveGround\([\s\S]*return BallManager\.AboveGround\([\s\S]*rb\.MovePosition\(PitchingServer\.OnStick\(" "a throw taken on the mound sank into it, and the play ended without a result"
$runnerGuard = Read-RepoText "src\Server\RunnerGuard.cs"
Assert-Contains "Mode starts and stops the runners' guard" $baseballMode "RunnerGuard\.Initialize, RunnerGuard\.Shutdown\)" "hockey players should bump into each other again"
Assert-Contains "Nobody blocks the batter or a runner" $runnerGuard "IsHeld\(id\) \|\| BaseRunnerTracker\.IsLiveRunner\(id\) \|\| BaseRunnerTracker\.IsAirborneBatter\(id\)" "people could stop a runner by standing in the way"
Assert-Contains "The guard knows both ways the game pushes players" $runnerGuard "excludeLayers = playersAndBall;[\s\S]*SetSoftCollisionIgnored\(" "SoftCollider uses rays, which know nothing of the excluded layers"

Write-Host "`nCalls" -ForegroundColor Cyan
$foulDetector = Read-RepoText "src\Server\FoulDetector.cs"
Assert-Contains "The chalk is fair" $foulDetector "ball\.x > BallBody\.Radius \|\| ball\.z < -BallBody\.Radius" "a ball that touches the line is in"
Assert-Contains "A rolling ball is judged at the bases" $foulDetector "IsFoulTerritory\(WhereItCounts\(pos, velocity," "where it first touches the ground doesn't decide for a ground ball"
Assert-Contains "Every pitch gets its call" $strikeZone "if \(over \|\| pitchTimer >= PITCH_TIMEOUT\) Resolve\(\);" "a pitch without a call never ended"
Assert-Contains "No pitch while the sides change" $ballManager "bool IsBallLive =>[\s\S]*?Phase == GamePhase\.Play;" "a pitch before the batter is there can't be called"

Write-Host "`nResult splash UI" -ForegroundColor Cyan
Assert-FileExists "Result splash bundle exists" "assets\puckbaseball_ui.bundle"
Assert-Contains "Mode starts result splash networking" $baseballMode "BaseballResultSplash\.Initialize," "result splash broadcaster should start with the mode"
Assert-Contains "Mode starts result splash UI" $baseballMode "ResultSplashUI\.Initialize," "client should create result splash UI"
Assert-Contains "Result splash network message exists" $resultSplash "baseball:ResultSplash" "result splash should use a named network message"
Assert-Contains "Result splash loads UI bundle" $resultSplashUI "puckbaseball_ui\.bundle" "client UI should load the Unity sprite bundle"
Assert-Contains "Result splash maps change asset" $resultSplashUI "ChangeSides[\s\S]*`"change`"" "change.png should map to change-sides UI"
Assert-Contains "Result splash ignores mercy asset" $resultSplashUI "key\s*==\s*`"mercy`"" "mercy.png should not be displayed yet"
Assert-Contains "At-bat broadcasts strike splash" $atBat "BaseballResultSplashType\.Strike" "called strikes/swinging strikes should show strike UI"
Assert-Contains "Runner tracker defers hit result" $baseRunner "void EndPlay\([\s\S]*FlushPendingBatterResult\(" "single/double/triple should be emitted at play resolution"

foreach ($picture in "homerun.png", "walk.png") {
    Assert-FileExists "splash picture: $picture" "assets\$picture"
    Assert-Contains "Splash shows $picture" $resultSplashUI ([regex]::Escape($picture)) "these two results have no picture in the bundle"
}

Write-Host "`nNews, tips and boards on the screen" -ForegroundColor Cyan
$playNews = Read-RepoText "src\Shared\PlayNews.cs"
$gameTips = Read-RepoText "src\Shared\GameTips.cs"
$modeSync = Read-RepoText "src\Shared\ModeSync.cs"
$hud = Read-RepoText "src\Client\Hud.cs"
$scoreBar = Read-RepoText "src\Client\ScoreBarUI.cs"
$serverSource = Get-ChildItem -Path (Join-Path $Root "src\Server") -Recurse -Filter *.cs | Where-Object { $_.Name -notin "BaseballGameMode.cs", "ModeCommand.cs" } | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw } | Out-String
Assert-Contains "Mode starts and stops the boards" $baseballMode "ScoreBarUI\.Initialize, ScoreBarUI\.Shutdown\)[\s\S]*MatchupUI\.Initialize, MatchupUI\.Shutdown\)[\s\S]*NewsUI\.Initialize, NewsUI\.Shutdown\)[\s\S]*CardUI\.Initialize, CardUI\.Shutdown\)" "they belong to the mode, and hockey must not have them"
Assert-NotContains "Plays stay out of the chat" $serverSource "GameChat\.Send\(" "what happens in the game is PlayNews, on the screen; the chat is for people"
Assert-Contains "Older clients get the news in the chat" $playNews "if \(!ModeSync\.ShowsNews\(client\)\)\s*\{\s*GameChat\.Tell\(client, line \?\?= ChatLine\(" "players and servers get a Workshop update at different times"
Assert-Contains "Older clients get the tips in the chat" $gameTips "if \(!ModeSync\.ShowsNews\(clientId\) \|\| tip == Tip\.WindUpFirst\)\s*\{\s*GameChat\.Tell\(clientId" "players and servers get a Workshop update at different times"
Assert-Contains "Hello says who can show news" $modeSync "Send\(MSG_HELLO, NetworkManager\.ServerClientId, Version, CanShowNews \| CanWatch \| OwnRange \| CanHold\)[\s\S]*if \(reader\.Length > reader\.Position\) reader\.ReadValueSafe\(out can\);" "older clients don't send the second byte"
Assert-Contains "An older server's positions are read as it packs them" ($networkBounds + $modeSync) "if \(!anotherMods \|\| ModeSync\.ServerHasOwnRange\)[\s\S]*if \(reader\.Length > reader\.Position\) reader\.ReadValueSafe\(out can\);\s*ServerHasOwnRange = \(can & OwnRange\) != 0;" "until it is restarted with the new version it leaves the range of a larger arena to CompetitiveAdjustments"
Assert-Contains "The count reads later fields only if they are there" (Read-RepoText "src\Shared\AtBatManager.cs") "if \(reader\.Length > reader\.Position\)\s*\{\s*reader\.ReadValueSafe\(out ulong onDeck\);" "an older server doesn't send them"
Assert-Contains "The game's own board makes room for ours" $scoreBar "HarmonyPatch\(typeof\(UIGameState\), ""ShouldBeVisible"", MethodType\.Getter\)[\s\S]*__result &= !ScoreBarUI\.IsThere;" "or the runs are there twice, with a clock that means nothing"
Assert-Contains "The pitch clock is on that board" $scoreBar "RegisterNamedMessageHandler\(PitchClockProtocol\.MessageName, OnPitchClock\)" "between the runs, where the game has its time"
Assert-NotContains "The runs are shown once" (Read-RepoText "src\Client\ScoreCountUI.cs") "HomeRuns|AwayRuns" "they are on the board at the top"
Assert-Contains "The boards lie under the game's menus" $hud "Pictures = -20, Count = -15, Board = -14, Cards = -13, Calls = -12;" "the list of players, the pause menu and the chat come first"
Assert-Contains "The boards disappear with the game's display" $hud "UIPhase == UIPhase\.Playing && SettingsManager\.ShowGameUserInterface\)" "a player who turns it off wants to see nothing"
foreach ($picture in "face_blue.png", "face_red.png") {
    Assert-FileExists "board picture: $picture" "assets\$picture"
}

Write-Host "`nUI and known-danger hooks" -ForegroundColor Cyan
Assert-FileExists "Minimap hide patch file exists" "src\Client\MinimapHidePatch.cs"
Assert-Contains "The count makes room for a vote" (Read-RepoText "src\Client\ScoreCountUI.cs") "VoteRegistry\.HasTeamVote\([^\r\n]*\? BESIDE_VOTES : 0f;" "with a long chat the game shows votes in the same place"
Assert-Contains "Minimap is suppressed" $minimapPatch "HarmonyPatch\(typeof\(UIMinimap\),\s*`"ShouldBeVisible`",\s*MethodType\.Getter\)[\s\S]*__result\s*=\s*false" "minimap should stay hidden until custom minimap exists"
$allSource = Get-ChildItem -Path (Join-Path $Root "src") -Recurse -Filter *.cs | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw } | Out-String
Assert-NotContains "Do not subscribe to blue position-set dependency event" $allSource "AddEventListener\(\s*`"Event_OnBluePlayerPositionsSet`"" "subscribing to this event causes dependency loops"
Assert-NotContains "Do not subscribe to red position-set dependency event" $allSource "AddEventListener\(\s*`"Event_OnRedPlayerPositionsSet`"" "subscribing to this event causes dependency loops"
Assert-Contains "A part is gone at once" $baseballMode "void Discard\(GameObject thing\) => UnityEngine\.Object\.DestroyImmediate\(thing\);" "with Destroy it runs on until the end of the frame, after baseball is over"
Assert-NotContains "Every part goes that way" $allSource "\bDestroy\((instance|driver)\.gameObject\)|\bDestroy\(managerObject\)" "use BaseballMode.Discard: a last frame of the dugout's camera could switch the game's own off"
foreach ($picture in "ResultSplashUI.cs", "ScoreCountUI.cs") {
    Assert-Contains "A server loads no pictures: $picture" (Read-RepoText "src\Client\$picture") "void Initialize\(\)\s*\{[^}]*?graphicsDeviceType == GraphicsDeviceType\.Null\) return;" "without a screen it can wait for them forever when baseball stops right after it started"
}
Assert-Contains "The splash gives its file back" $resultSplashUI "void OnDestroy\(\)[\s\S]*?bundle\.Unload\(true\)" "it can't be loaded again before that, and its pictures would pile up"
Assert-Contains "Pitcher spawn height is bounded" $spawnPointManager "BaseballPosition\.Pitcher,\s*new Vector3\(-13\.020f,\s*0\.650f,\s*15\.610f\)" "pitcher spawn height should stay at the tuned non-floating value"

Write-Host "`nRequired sound assets" -ForegroundColor Cyan
Assert-AssetFamily "ball" "ball_*.wav"
Assert-AssetFamily "ball four" "ball4_*.wav"
Assert-AssetFamily "strike" "strike_*.wav"
Assert-AssetFamily "batter out" "batterout_*.wav"
Assert-AssetFamily "youre out" "youreout_*.wav"
Assert-AssetFamily "normal out" "out_*.wav"
Assert-AssetFamily "pitch intro" "pitch_intro.wav"
Assert-AssetFamily "pitch outro" "pitch_outro.wav"
Assert-AssetFamily "point scored intro" "point_scored_intro.wav"
Assert-AssetFamily "point scored final" "point_scored_final.wav"
Assert-AssetFamily "catcher catch" "catcher_catch.wav"
Assert-AssetFamily "hit" "hit.wav"
Assert-AssetFamily "tip" "tip.wav"
Assert-AssetFamily "ball fly line" "ball_fly1.wav"
Assert-AssetFamily "ball fly arc" "ball_fly2.wav"
Assert-AssetFamily "slow swing" "slow_swing.wav"
Assert-AssetFamily "fast swing" "fast_swing.wav"

$unexpectedExecutables = Get-ChildItem -Path (Join-Path $Root "assets") -Recurse -Include *.exe,*.msi -ErrorAction SilentlyContinue
if ($unexpectedExecutables -and $unexpectedExecutables.Count -gt 0) {
    Warn "asset hygiene" ("installer/binary files found under assets: " + (($unexpectedExecutables | ForEach-Object { $_.FullName.Substring($Root.Length + 1) }) -join ", "))
} else {
    Pass "asset hygiene: no installers under assets"
}

if ($ScanLogs) {
    Write-Host "`nRecent log scan" -ForegroundColor Cyan
    Scan-Log "client" $ClientLog
    Scan-Log "server" $ServerLog
}

if (!$SkipBuild) {
    Write-Host "`nBuild gate" -ForegroundColor Cyan
    Push-Location $Root
    try {
        if ($DoDeploy) {
            # Full build → fires CopyToPlugins (AfterTargets="Build") → DLL ships
            # to both Puck\Plugins\puck-baseball\ and the dedicated server.
            & dotnet build puck-baseball.csproj --verbosity quiet
        } else {
            & dotnet msbuild puck-baseball.csproj "/t:ResolveReferences;CoreCompile" /p:Configuration=Debug /verbosity:quiet
        }
        if ($LASTEXITCODE -eq 0) {
            if ($DoDeploy) {
                Pass "dotnet build + deploy"
            } else {
                Pass "compile-only build (DLL not deployed)"
            }
        } else {
            if ($DoDeploy) {
                Fail "dotnet build" "exit code $LASTEXITCODE"
            } else {
                Fail "compile-only build" "exit code $LASTEXITCODE"
            }
        }
    } finally {
        Pop-Location
    }
} else {
    Warn "dotnet build" "skipped by -SkipBuild"
}

if ($DeployRemote -and $Failures.Count -eq 0) {
    Write-Host "`nRemote deploy" -ForegroundColor Cyan

    $hasPassword = -not [string]::IsNullOrWhiteSpace($RemotePassword)
    $localDir = "C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Plugins\puck-baseball"
    $dll = Join-Path $localDir "puck-baseball.dll"
    $soundsDir = Join-Path $localDir "sounds"

    if ($SkipBuild) {
        Fail "remote deploy" "-DeployRemote cannot run with -SkipBuild"
    } elseif ($CompileOnly) {
        Fail "remote deploy" "-DeployRemote needs the deploying build; drop -CompileOnly"
    } elseif ([string]::IsNullOrWhiteSpace($RemoteHost)) {
        Fail "remote deploy" "PUCK_REMOTE_HOST not set (e.g. root@1.2.3.4)"
    } elseif (-not (Test-Path -LiteralPath $dll)) {
        Fail "remote deploy" "bundled DLL not at expected path: $dll (did the default build run?)"
    } elseif ($hasPassword -and -not (Get-Command pscp.exe -ErrorAction SilentlyContinue)) {
        Fail "remote deploy" "pscp.exe not found (install PuTTY: winget install -e --id=PuTTY.PuTTY)"
    } elseif ($hasPassword -and -not (Get-Command plink.exe -ErrorAction SilentlyContinue)) {
        Fail "remote deploy" "plink.exe not found (install PuTTY: winget install -e --id=PuTTY.PuTTY)"
    } elseif (-not $hasPassword -and -not (Get-Command ssh.exe -ErrorAction SilentlyContinue)) {
        Fail "remote deploy" "ssh.exe not found and PUCK_REMOTE_PASSWORD unset (install OpenSSH or set the password)"
    } else {
        if (-not $RemotePath.EndsWith("/")) { $RemotePath = "$RemotePath/" }
        Push-Location $localDir
        try {
            if ($hasPassword) {
                # Non-interactive path via PuTTY tools. Two ops, both silent.
                Write-Host "Deploying to ${RemoteHost}:$RemotePath via pscp/plink..." -ForegroundColor DarkGray

                # Ensure remote dir exists.
                & plink.exe -ssh -pw $RemotePassword -batch $RemoteHost "mkdir -p '$RemotePath'"
                $mkdirExit = $LASTEXITCODE

                if ($mkdirExit -ne 0) {
                    Fail "remote deploy" "plink mkdir failed (exit $mkdirExit) - first time? Run: plink -pw PASS $RemoteHost exit  to cache host key"
                } else {
                    $pscpArgs = @("-pw", $RemotePassword, "-batch", "-r", "puck-baseball.dll")
                    if (Test-Path -LiteralPath $soundsDir) { $pscpArgs += "sounds" }
                    Get-ChildItem -LiteralPath $localDir -Filter "*.bundle" -ErrorAction SilentlyContinue |
                        ForEach-Object { $pscpArgs += $_.Name }
                    $pscpArgs += "${RemoteHost}:$RemotePath"

                    & pscp.exe @pscpArgs
                    $pscpExit = $LASTEXITCODE

                    if ($pscpExit -ne 0) {
                        Fail "remote deploy" "pscp upload failed (exit $pscpExit)"
                    } else {
                        # Deploy pitch recordings if present locally
                        if (Test-Path -LiteralPath $LocalRecordingsDir) {
                            & plink.exe -ssh -pw $RemotePassword -batch $RemoteHost "mkdir -p '$RemoteRecordingsPath'"
                            & pscp.exe -pw $RemotePassword -batch -r "${LocalRecordingsDir}\*" "${RemoteHost}:$RemoteRecordingsPath"
                            if ($LASTEXITCODE -eq 0) {
                                Write-Host "  Pitch recordings deployed to $RemoteRecordingsPath" -ForegroundColor DarkGray
                            } else {
                                Write-Host "  Warning: pitch recordings upload failed (non-fatal)" -ForegroundColor Yellow
                            }
                        }

                        & plink.exe -ssh -pw $RemotePassword -batch $RemoteHost "systemctl restart puck@server1"
                        $restartExit = $LASTEXITCODE
                        if ($restartExit -ne 0) {
                            Fail "remote deploy" "systemctl restart failed (exit $restartExit)"
                        } else {
                            Pass "remote deploy + restart (${RemoteHost}:$RemotePath)"
                        }
                    }
                }
            } else {
                # Fallback OpenSSH path - one password prompt per deploy.
                if (-not (Get-Command tar.exe -ErrorAction SilentlyContinue)) {
                    Fail "remote deploy" "tar.exe not found on PATH (built into Windows 10+)"
                } else {
                    $tarArgs = @("-cf", "-", "puck-baseball.dll")
                    if (Test-Path -LiteralPath $soundsDir) { $tarArgs += "sounds" }
                    Get-ChildItem -LiteralPath $localDir -Filter "*.bundle" -ErrorAction SilentlyContinue |
                        ForEach-Object { $tarArgs += $_.Name }
                    $remoteCmd = "set -e; mkdir -p '$RemotePath'; tar -xf - -C '$RemotePath'; systemctl restart puck@server1"
                    Write-Host "Deploying to ${RemoteHost}:$RemotePath (one password prompt)..." -ForegroundColor DarkGray
                    & tar.exe @tarArgs | & ssh.exe $RemoteHost $remoteCmd
                    $deployExit = $LASTEXITCODE
                    if ($deployExit -ne 0) {
                        Fail "remote deploy" "tar|ssh pipeline failed (exit $deployExit)"
                    } else {
                        # Deploy pitch recordings if present locally (separate scp, may prompt again)
                        if (Test-Path -LiteralPath $LocalRecordingsDir) {
                            & ssh.exe $RemoteHost "mkdir -p '$RemoteRecordingsPath'"
                            & scp.exe -r "${LocalRecordingsDir}\*" "${RemoteHost}:$RemoteRecordingsPath" 2>$null
                            if ($LASTEXITCODE -eq 0) {
                                Write-Host "  Pitch recordings deployed to $RemoteRecordingsPath" -ForegroundColor DarkGray
                            } else {
                                Write-Host "  Warning: pitch recordings upload failed (non-fatal)" -ForegroundColor Yellow
                            }
                        }
                        Pass "remote deploy + restart (${RemoteHost}:$RemotePath)"
                    }
                }
            }
        } finally {
            Pop-Location
        }
    }
}

Write-Host "`nSummary" -ForegroundColor Cyan
Write-Host "Passed: $Passes"
Write-Host "Warnings: $($Warnings.Count)"
Write-Host "Failures: $($Failures.Count)"

if ($Warnings.Count -gt 0) {
    Write-Host "`nWarnings:" -ForegroundColor Yellow
    foreach ($warning in $Warnings) {
        Write-Host "  - $warning" -ForegroundColor Yellow
    }
}

if ($Failures.Count -gt 0) {
    Write-Host "`nFailures:" -ForegroundColor Red
    foreach ($failure in $Failures) {
        Write-Host "  - $failure" -ForegroundColor Red
    }
    exit 1
}

if ($PublishWorkshop) {
    Write-Host "`nWorkshop publish" -ForegroundColor Cyan

    if (-not $DoDeploy) {
        Write-Host "[ABORT] -PublishWorkshop requires a fresh deploy. Re-run without -CompileOnly." -ForegroundColor Red
        exit 1
    }
    if ($SkipBuild) {
        Write-Host "[ABORT] -PublishWorkshop refuses to publish without a build. Drop -SkipBuild." -ForegroundColor Red
        exit 1
    }
    if (-not (Test-Path -LiteralPath $SteamCmd)) {
        Write-Host "[ABORT] steamcmd not found at: $SteamCmd" -ForegroundColor Red
        Write-Host "        Set `$env:STEAMCMD, pass -SteamCmd <path>, or install to C:\steamcmd\steamcmd.exe" -ForegroundColor Red
        exit 1
    }
    if ([string]::IsNullOrWhiteSpace($SteamLogin)) {
        Write-Host "[ABORT] -PublishWorkshop requires a Steam username." -ForegroundColor Red
        Write-Host "        Set it via environment variable (preferred):" -ForegroundColor DarkYellow
        Write-Host "          `$env:STEAM_LOGIN = '<your-steam-username>'" -ForegroundColor DarkYellow
        Write-Host "        Or pass it inline: -SteamLogin <your-steam-username>" -ForegroundColor DarkYellow
        Write-Host "        Anonymous login cannot upload to Workshop. If this is your first" -ForegroundColor DarkYellow
        Write-Host "        publish, log in once interactively to cache credentials:" -ForegroundColor DarkYellow
        Write-Host "          `"$SteamCmd`" +login <username>" -ForegroundColor DarkYellow
        exit 1
    }

    if ([string]::IsNullOrWhiteSpace($WorkshopVdf)) {
        $WorkshopVdf = Join-Path $Root "workshop\puck-baseball.vdf"
    }
    if (-not (Test-Path -LiteralPath $WorkshopVdf)) {
        Write-Host "[ABORT] workshop .vdf not found at: $WorkshopVdf" -ForegroundColor Red
        exit 1
    }
    $WorkshopVdf = (Resolve-Path -LiteralPath $WorkshopVdf).Path

    Write-Host ""
    Write-Host "About to publish to Steam Workshop:" -ForegroundColor Yellow
    Write-Host "  vdf:      $WorkshopVdf" -ForegroundColor Yellow
    Write-Host "  steamcmd: $SteamCmd" -ForegroundColor Yellow
    Write-Host "  login:    $SteamLogin (must have a cached Steam Guard session)" -ForegroundColor Yellow
    Write-Host ""
    $reply = Read-Host "Proceed with Workshop upload? (type 'yes' to confirm)"
    if ($reply -ne "yes") {
        Write-Host "[ABORT] publish cancelled (response: '$reply')" -ForegroundColor Yellow
        exit 1
    }

    Write-Host "`nInvoking steamcmd..." -ForegroundColor Cyan
    & $SteamCmd +login $SteamLogin +workshop_build_item $WorkshopVdf +quit
    $publishExit = $LASTEXITCODE
    if ($publishExit -eq 0) {
        Write-Host "`n[PASS] workshop_build_item succeeded" -ForegroundColor Green
    } else {
        Write-Host "`n[FAIL] steamcmd exit code $publishExit" -ForegroundColor Red
        Write-Host "       If this is your first publish, run once interactively to cache" -ForegroundColor DarkYellow
        Write-Host "       credentials (Steam Guard will prompt):" -ForegroundColor DarkYellow
        Write-Host "         `"$SteamCmd`" +login $SteamLogin" -ForegroundColor DarkYellow
        Write-Host "       then re-run -PublishWorkshop." -ForegroundColor DarkYellow
        exit $publishExit
    }
}

exit 0

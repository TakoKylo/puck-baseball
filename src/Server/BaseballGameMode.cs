#if !CLIENT_BUILD
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;

namespace PuckBaseball
{
    // Baseball as one of the game's own modes, running on the server. The rules live in the managers
    // (InningManager, AtBatManager, BaseRunnerTracker...), which listen to the game themselves; this
    // class keeps the hockey rules out of their way and answers the game's questions about players.
    //
    // The game's phases are used like this: Warmup, PreGame, then FaceOff at the start of every
    // half-inning and Play during it, and GameOver. The period number is the inning.
    public sealed class BaseballGameMode : PublicGameMode<BaseballConfig>
    {
        public const string ModeName = "baseball";

        private const string ConfigFile = "./baseball_game_mode_config.json", ConfigFileArgument = "--baseballGameModeConfigPath";

        public BaseballGameMode()
            : base(ConfigFile, ConfigFileArgument, "--baseballGameModeConfig", "PUCK_BASEBALL_GAME_MODE_CONFIG")
        {
        }

        // The game's backend records matches as hockey.
        protected override bool CanCreateMatch => false;
        protected override bool HasWarmupPucks => false;
        // The game's music would play over baseball's own.
        protected override bool IsMusicPhase(GamePhase gamePhase) => false;

        // ---- lifecycle ----

        public override bool Initialize(Level level, ServerManager serverManager, GameManager gameManager, ChatManager chatManager,
            ReplayManager replayManager, VoteManager voteManager, AudioManager audioManager)
        {
            if (!IsInitialized) UpdateFile(CommandLineUtils.GetCommandLineArgument(ConfigFileArgument) ?? ConfigFile);
            return base.Initialize(level, serverManager, gameManager, chatManager, replayManager, voteManager, audioManager);
        }

        // Games had 9 innings before they had 7, and the game writes every default into the file. So a 9 in a file
        // without a version is that default. The game then adds the version, and a 9 that is put in later stays.
        private static void UpdateFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                string text = File.ReadAllText(path);
                if (Regex.IsMatch(text, "\"version\"\\s*:")) return;
                string updated = Regex.Replace(text, "(\"innings\"\\s*:\\s*)9(?![0-9.])", "${1}7");
                if (updated == text) return;
                File.WriteAllText(path, updated);
                Debug.Log($"[{Plugin.MOD_NAME}] BaseballGameMode: games have 7 innings now, changed from the old default of 9 in {path}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballGameMode: could not update {path}: {ex.Message}");
            }
        }

        // The first thing Initialize does that has both the level and the config. The managers must
        // subscribe before the mode does, so that they see a phase change first.
        protected override void HandleConfigLoaded()
        {
            base.HandleConfigLoaded();
            Running = this;
            Config.maxPeriods = Mathf.Max(1, Config.innings);
            InningManager.RegulationInnings = Config.maxPeriods;
            ServerHooks.StartHalfInning = StartHalfInning;
            ServerHooks.EndGame = EndGame;
            BaseballMode.Start();
            ModeSync.Server_Announce();
        }

        public override bool Dispose()
        {
            if (!IsInitialized) return false;
            Running = null;
            BaseballMode.Stop();
            ServerHooks.StartHalfInning = _ => { };
            ServerHooks.EndGame = () => { };
            EventManager.Trigger<PucksDespawnRequested>();
            ModeSync.Server_Announce();
            return base.Dispose();
        }

        // ---- chat commands ----

        protected override void RegisterChatCommands()
        {
            base.RegisterChatCommands();
            ChatCommands.Add(new ChatCommand(new[] { "/howto" }, "", "How to play baseball",
                (player, _) => GameTips.Everything(player.OwnerClientId)));
            ChatCommands.Add(new ChatCommand(new[] { "/innings" }, "<count>", "Set how many innings a game has",
                RunInningsCommand, PlayerPermission.Moderator, 1));
        }

        private void RunInningsCommand(Player player, string[] args)
        {
            if (!int.TryParse(args[0], out int innings) || innings < 1 || innings > MaxInnings)
            {
                Server_SendErrorMessage(player, $"Choose from 1 to {MaxInnings} innings");
                return;
            }
            Config.innings = Config.maxPeriods = InningManager.RegulationInnings = innings;
            InningManager.Server_Resend();
            GameChat.Send($"{GameChat.Name(player.OwnerClientId)} set the game to {innings} {(innings == 1 ? "inning" : "innings")}", GameChat.Grey);
        }

        private const int MaxInnings = 20;

        // ---- match flow ----

        // The managers start over when they see the warmup, so a new game always goes through it.
        protected override void StartGame(GamePhase phase = GamePhase.Warmup)
        {
            bool isWarmup = GameManager.Phase == GamePhase.Warmup;
            base.StartGame(GamePhase.Warmup);
            // The game takes everyone off their position here, and only puts them back when the phase changes.
            if (isWarmup) PreparePlayersForGamePhase(GamePhase.Warmup);
            if (phase != GamePhase.Warmup)
                GameManager.Server_SetGameState(phase, Config.phaseDurationMap[phase]);
        }

        // For the debug menu.
        internal static BaseballGameMode Running { get; private set; }
        internal void Restart(GamePhase phase) => StartGame(phase);

        private void StartHalfInning(int inning)
        {
            GameManager.Server_SetGameState(GamePhase.FaceOff, Config.phaseDurationMap[GamePhase.FaceOff], inning);
            SceneServer.ChangeSides();
        }

        protected override void HandleWarmupTimedOut()
        {
            // Bots fill in for a missing team, so one player is enough.
            if (PlayerRegistry.GetPlayers().Any(p => PositionManager.GetPositionForPlayer(p) != BaseballPosition.None))
                GameManager.Server_SetGameState(GamePhase.PreGame, Config.phaseDurationMap[GamePhase.PreGame]);
            else
                GameManager.Server_SetGameState(GamePhase.Warmup, Config.phaseDurationMap[GamePhase.Warmup]);
        }

        protected override void HandleFaceOffTimedOut()
        {
            GameManager.Server_SetGameState(GamePhase.Play, Config.phaseDurationMap[GamePhase.Play]);
        }

        // Three outs end a half-inning, not the clock.
        protected override void HandlePlayTimedOut()
        {
            GameManager.Server_SetGameState(null, Config.phaseDurationMap[GamePhase.Play]);
        }

        protected override void HandleGamePhaseStarted(GamePhase gamePhase)
        {
            base.HandleGamePhaseStarted(gamePhase);
            // Hockey records every phase to replay a goal from it.
            ReplayManager.Server_StopRecording();
        }

        // Without the base class: it drops the puck for a face-off.
        protected override void HandlePlayStarted()
        {
        }

        // Baseball counts its own runs.
        protected override void HandlePuckEnterGoal(PlayerTeam team, Puck puck)
        {
        }

        // ---- players ----

        // The bots that fill in come and go with every game; nobody needs to read that.
        protected override void HandlePlayerJoined(Player player)
        {
            if (!BotIdentity.IsFakeClientId(player.OwnerClientId)) base.HandlePlayerJoined(player);
        }

        protected override void HandlePlayerLeft(Player player)
        {
            if (!BotIdentity.IsFakeClientId(player.OwnerClientId)) base.HandlePlayerLeft(player);
        }

        // Hockey sends everyone back to their starting position when a phase starts, and to position
        // select before a game. Here players keep their position, and BatterManager and
        // SpawnPointManager decide who stands where.
        protected override void PreparePlayerForGamePhase(Player player, GamePhase gamePhase)
        {
            player.Server_CancelDelayedGameState();
            var position = PositionManager.GetPositionForPlayer(player);
            if (position == BaseballPosition.None || !PlayerUtils.IsPlayingTeam(player.Team)) return;
            if (player.Phase != PlayerPhase.Play) PositionManager.TransitionPlayerToPlay(player, player.Team, position);
            // Runners were just sent to the bench, which puts them into Play. But when a match starts, the game
            // takes everyone's position first, theirs too.
            else PositionManager.MirrorPuckSlot(player, player.Team, position);
            if (gamePhase == GamePhase.Warmup && player.IsCharacterSpawned) player.PlayerBody.Server_Unfreeze();
        }

        protected override void HandlePlayerPhaseChanged(Player player, PlayerPhase oldPhase, PlayerPhase newPhase)
        {
            // Nobody keeps their character when the phase changes. One that the game overlooks would leave its
            // camera behind, and the player's view with it.
            PuckApiCompat.DespawnCharacter(player);
            if (newPhase != PlayerPhase.Play)
            {
                base.HandlePlayerPhaseChanged(player, oldPhase, newPhase);
                return;
            }
            // The base class spawns players at their hockey position, which outfielders don't have.
            Vector3 position = SpawnPointManager.GetSpawnPositionForPlayer(player);
            player.Server_SpawnCharacter(position, SpawnPointManager.GetSpawnRotation(position), player.Role);
        }

        protected override void HandlePlayerPositionSelectRequested(Player player)
        {
            base.HandlePlayerPositionSelectRequested(player);
            if (player.Phase == PlayerPhase.PositionSelect) PositionManager.Server_Release(player);
        }

        protected override void HandlePlayerPositionClaimRequested(Player player, PlayerPosition position)
        {
            if (position.Team == player.Team)
                PositionManager.Server_RequestClaim(player, SpawnPointManager.LabelToPosition(position.Name));
        }

        // The hockey position only shows others which baseball position is taken; PositionManager sets
        // the player's role and phase.
        protected override void HandlePlayerPositionChanged(Player player, PlayerPosition oldPlayerPosition, PlayerPosition newPlayerPosition)
        {
        }
    }
}
#endif

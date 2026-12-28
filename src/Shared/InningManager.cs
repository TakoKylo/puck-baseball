using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-authoritative inning state, synced to all clients via named messages.
    public static class InningManager
    {
        // ── State ────────────────────────────────────────────────────────────

        public static int  Inning      { get; private set; } = 1;
        public static int  Half        { get; private set; } = 0;  // 0=top, 1=bottom
        public static int  Outs        { get; private set; } = 0;
        public static int  HomeRuns    { get; private set; } = 0;
        public static int  AwayRuns    { get; private set; } = 0;

        // Blue bats first (top of inning). Red bats bottom.
        public static PlayerTeam BattingTeam => Half == 0 ? PlayerTeam.Blue : PlayerTeam.Red;
        public static PlayerTeam FieldingTeam => Half == 0 ? PlayerTeam.Red  : PlayerTeam.Blue;

        public static bool GameOver { get; private set; } = false;

        // Set by the server's game mode config.
        public static int RegulationInnings { get; set; } = 9;

        // Events fired on all clients after sync
        public static event Action OnStateChanged;

        private const string MSG_SYNC = "baseball:InningSync";
        private static bool initialized = false;

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;

            ModeEvents.Subscribe<LevelSpawned>(OnLevelStarted);
            ModeEvents.Subscribe<GameStateChanged>(OnGamePhaseChanged);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] InningManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                ModeEvents.Unsubscribe<LevelSpawned>(OnLevelStarted);
                ModeEvents.Unsubscribe<GameStateChanged>(OnGamePhaseChanged);
            }
            catch { }

            try
            {
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MSG_SYNC);
            }
            catch { }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] InningManager shutdown");
        }

        private static void OnLevelStarted(LevelSpawned _)
        {
            if (NetworkManager.Singleton?.CustomMessagingManager == null) return;

            if (NetworkManager.Singleton.IsServer)
            {
                ResetForNewGame();
                Debug.Log($"[{Plugin.MOD_NAME}] InningManager: level started, game reset");
            }
            else
            {
                NetworkManager.Singleton.CustomMessagingManager
                    .RegisterNamedMessageHandler(MSG_SYNC, OnSyncReceived);
                Debug.Log($"[{Plugin.MOD_NAME}] InningManager: registered sync handler (client)");
            }
        }

        private static void OnGamePhaseChanged(GameStateChanged message)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            if (!PuckApiCompat.TryGetGamePhaseChange(message, out _, out var newPhase)) return;

            // FaceOff = start of a pitch. Respawn ball via BallManager (handled there).
            // Warmup = new game.
            if (newPhase == GamePhase.Warmup)
            {
                ResetForNewGame();
            }
        }

        // ── Server actions ───────────────────────────────────────────────────

        public static void Server_AddOut()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (GameOver) return;

            Outs++;
            Debug.Log($"[{Plugin.MOD_NAME}] InningManager: out added (outs={Outs})");

            if (Outs >= 3)
            {
                AdvanceHalfInning();
            }
            else
            {
                BroadcastState();
            }
        }

        public static void Server_AddRun()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (GameOver) return;

            if (BattingTeam == PlayerTeam.Blue)
                HomeRuns++;
            else
                AwayRuns++;

            Debug.Log($"[{Plugin.MOD_NAME}] InningManager: run scored (home={HomeRuns} away={AwayRuns})");
            BaseballAudioManager.PlayPointScoredForEveryone();

            // Sync official game score
            SyncGameScore();
            BroadcastState();
        }

        // Runs scored during a play don't count if it ends the half-inning with a force out.
        public static void Server_CancelRuns(int count)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            if (BattingTeam == PlayerTeam.Blue)
                HomeRuns = Mathf.Max(0, HomeRuns - count);
            else
                AwayRuns = Mathf.Max(0, AwayRuns - count);

            Debug.Log($"[{Plugin.MOD_NAME}] InningManager: {count} run(s) taken back (home={HomeRuns} away={AwayRuns})");
            SyncGameScore();
            BroadcastState();
        }

        public static void Server_AddRunForTeam(PlayerTeam team)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (team == PlayerTeam.Blue) HomeRuns++;
            else AwayRuns++;
            Debug.Log($"[{Plugin.MOD_NAME}] InningManager: debug run for {team} (home={HomeRuns} away={AwayRuns})");
            BaseballAudioManager.PlayPointScoredForEveryone();
            SyncGameScore();
            BroadcastState();
        }

        public static void Server_ResetInning()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            Outs = 0;
            BroadcastState();
            ServerHooks.RespawnBall();
        }

        public static void Server_DebugAdvanceHalfInning(string reason)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            Debug.LogWarning($"[{Plugin.MOD_NAME}] [spawn-diag] DEBUG advancing half-inning reason='{reason}'");
            AdvanceHalfInning();
        }

        // ── Half-inning advancement ──────────────────────────────────────────

        private static void AdvanceHalfInning()
        {
            Outs = 0;
            Half++;

            if (Half >= 2)
            {
                Half = 0;
                Inning++;
            }

            // Past regulation: end only when there's a winner. A tied score sends us
            // to extras instead of ending the game.
            if (Inning > RegulationInnings && HomeRuns != AwayRuns)
            {
                GameOver = true;
                Debug.Log($"[{Plugin.MOD_NAME}] InningManager: game over (home={HomeRuns} away={AwayRuns})");
                GameStateManager.TransitionTo(BaseballState.PrePitch);
                BroadcastState();
                EndGame();
                return;
            }

            Debug.Log($"[{Plugin.MOD_NAME}] InningManager: half-inning advanced -> inning {Inning} {(Half == 0 ? "TOP" : "BOT")}");
            ServerHooks.CancelPitchPlayback("half-inning change");
            ServerHooks.ClearBases();
            GameStateManager.TransitionTo(BaseballState.PrePitch);
            BroadcastState();
            BaseballAudioManager.PlayChangeSides();
            BaseballResultSplash.Broadcast(BaseballResultSplashType.ChangeSides);

            // Advance period in the game engine so the scoreboard reflects the inning
            ServerHooks.StartHalfInning(Inning);

            // Always teleport the new fielding team. SpawnPointManager listens for
            // FaceOff phase changes, but if the game was already in FaceOff (e.g. a
            // change-sides during the pre-pitch window) Server_SetGameState above is a
            // no-op for the phase NetworkVariable and no event fires — leaving the new
            // fielders stranded at their old batting bench.
            try
            {
                SpawnPointManager.TeleportFieldingTeamToSpawns();
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] InningManager: error teleporting fielders on half-inning: {ex.Message}");
            }
        }

        private static void ResetForNewGame()
        {
            Inning   = 1;
            Half     = 0;
            Outs     = 0;
            HomeRuns = 0;
            AwayRuns = 0;
            GameOver = false;
            BroadcastState();
        }

        private static void EndGame() => ServerHooks.EndGame();

        private static void SyncGameScore()
        {
            try
            {
                var gm = Managers.Game;
                if (gm == null) return;
                // Blue = Home, Red = Away
                gm.Server_SetGameState(null, null, null, HomeRuns, AwayRuns, null);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] InningManager: score sync error: {ex.Message}");
            }
        }

        // ── Networking ───────────────────────────────────────────────────────

        // For a client that has just joined or switched to baseball.
        public static void Server_Resend() => BroadcastState();

        private static void BroadcastState()
        {
            // Update local state (server is also a client in host mode)
            OnStateChanged?.Invoke();

            if (NetworkManager.Singleton?.CustomMessagingManager == null) return;

            foreach (ulong clientId in NetworkManager.Singleton.ConnectedClientsIds)
            {
                using var writer = new FastBufferWriter(16, Allocator.Temp);
                writer.WriteByte((byte)Inning);
                writer.WriteByte((byte)Half);
                writer.WriteByte((byte)Outs);
                writer.WriteValueSafe((ushort)HomeRuns);
                writer.WriteValueSafe((ushort)AwayRuns);
                writer.WriteByte(GameOver ? (byte)1 : (byte)0);
                NetworkManager.Singleton.CustomMessagingManager
                    .SendNamedMessage(MSG_SYNC, clientId, writer);
            }
        }

        private static void OnSyncReceived(ulong _, FastBufferReader reader)
        {
            reader.ReadByte(out byte inning);
            reader.ReadByte(out byte half);
            reader.ReadByte(out byte outs);
            reader.ReadValueSafe(out ushort home);
            reader.ReadValueSafe(out ushort away);
            reader.ReadByte(out byte over);

            Inning   = inning;
            Half     = half;
            Outs     = outs;
            HomeRuns = home;
            AwayRuns = away;
            GameOver = over != 0;

            Debug.Log($"[{Plugin.MOD_NAME}] InningManager (client): inning {Inning} {(Half == 0 ? "TOP" : "BOT")} outs={Outs} home={HomeRuns} away={AwayRuns}");
            OnStateChanged?.Invoke();
        }
    }
}

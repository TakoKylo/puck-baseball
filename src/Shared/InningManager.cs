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

        // For the scoreboard: runs in every inning a team has batted in, and hits.
        private static readonly List<int> blueLine = new List<int>(), redLine = new List<int>();
        public static IReadOnlyList<int> LineOf(PlayerTeam team) => team == PlayerTeam.Blue ? blueLine : redLine;
        public static int BlueHits { get; private set; } = 0;
        public static int RedHits  { get; private set; } = 0;
        private const int MAX_LINE_INNINGS = 40;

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

            CountRuns(BattingTeam, 1);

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

            CountRuns(BattingTeam, -count);

            Debug.Log($"[{Plugin.MOD_NAME}] InningManager: {count} run(s) taken back (home={HomeRuns} away={AwayRuns})");
            SyncGameScore();
            BroadcastState();
        }

        public static void Server_AddRunForTeam(PlayerTeam team)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            CountRuns(team, 1);
            Debug.Log($"[{Plugin.MOD_NAME}] InningManager: debug run for {team} (home={HomeRuns} away={AwayRuns})");
            BaseballAudioManager.PlayPointScoredForEveryone();
            SyncGameScore();
            BroadcastState();
        }

        public static void Server_AddHit()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (BattingTeam == PlayerTeam.Blue) BlueHits++;
            else RedHits++;
            BroadcastState();
        }

        private static void CountRuns(PlayerTeam team, int runs)
        {
            if (team == PlayerTeam.Blue) HomeRuns = Mathf.Max(0, HomeRuns + runs);
            else AwayRuns = Mathf.Max(0, AwayRuns + runs);

            var line = team == PlayerTeam.Blue ? blueLine : redLine;
            // Red has no entry yet if the debug menu gives it a run in the top half
            while (line.Count < Inning) line.Add(0);
            line[Inning - 1] = Mathf.Max(0, line[Inning - 1] + runs);
        }

        // Ends the game if the team at bat has just won it. Called when a play is over, and not at
        // the run itself, because a force out for the third out takes the runs back.
        public static bool Server_EndIfWon()
        {
            if (NetworkManager.Singleton?.IsServer != true) return false;
            if (!GameOver && IsDecided(halfOver: false)) FinishGame("walk-off");
            return GameOver;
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

            if (IsDecided(halfOver: true))
            {
                FinishGame("no turns left");
                return;
            }

            Half++;

            if (Half >= 2)
            {
                Half = 0;
                Inning++;
            }
            StartLine();

            Debug.Log($"[{Plugin.MOD_NAME}] InningManager: half-inning advanced -> inning {Inning} {(Half == 0 ? "TOP" : "BOT")}");
            GameChat.Send($"[INNING] {HalfName} of inning {Inning}: {GameChat.Team(BattingTeam)} bats. {ScoreText}", GameChat.Gold);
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

        // From the last inning on, the game is over as soon as the team that is behind has no turn
        // left. Red bats last, so it wins the moment it is ahead in the bottom half, and doesn't bat
        // at all if it is ahead after the top. A tie goes on until an inning settles it.
        private static bool IsDecided(bool halfOver)
        {
            if (Inning < RegulationInnings) return false;
            if (AwayRuns > HomeRuns) return Half == 1 || halfOver;
            return HomeRuns > AwayRuns && Half == 1 && halfOver;
        }

        private static void FinishGame(string reason)
        {
            GameOver = true;
            Outs = 0;
            Debug.Log($"[{Plugin.MOD_NAME}] InningManager: game over, {reason} (home={HomeRuns} away={AwayRuns})");
            ServerHooks.CancelPitchPlayback("game over");
            // Nobody pitches until the warmup of the next game puts this back.
            GameStateManager.TransitionTo(BaseballState.PlayDead);
            BroadcastState();
            EndGame();
        }

        public static string HalfName => Half == 0 ? "Top" : "Bottom";

        private static string ScoreText =>
            $"{GameChat.Team(PlayerTeam.Blue)} {HomeRuns}, {GameChat.Team(PlayerTeam.Red)} {AwayRuns}";

        // Gives the team at bat its box for this inning on the scoreboard.
        private static void StartLine()
        {
            var line = BattingTeam == PlayerTeam.Blue ? blueLine : redLine;
            while (line.Count < Inning) line.Add(0);
        }

        private static void ResetForNewGame()
        {
            Inning   = 1;
            Half     = 0;
            Outs     = 0;
            HomeRuns = 0;
            AwayRuns = 0;
            GameOver = false;
            BlueHits = 0;
            RedHits  = 0;
            blueLine.Clear();
            redLine.Clear();
            StartLine();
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
                using var writer = new FastBufferWriter(16 + 2 * MAX_LINE_INNINGS, Allocator.Temp);
                writer.WriteByte((byte)Inning);
                writer.WriteByte((byte)Half);
                writer.WriteByte((byte)Outs);
                writer.WriteValueSafe((ushort)HomeRuns);
                writer.WriteValueSafe((ushort)AwayRuns);
                writer.WriteByte(GameOver ? (byte)1 : (byte)0);
                // Added later: only append here, and read it only if it is there. A server and a
                // client can have different versions of the mod for a while after an update.
                writer.WriteByteSafe((byte)RegulationInnings);
                writer.WriteByteSafe((byte)BlueHits);
                writer.WriteByteSafe((byte)RedHits);
                WriteLine(writer, blueLine);
                WriteLine(writer, redLine);
                NetworkManager.Singleton.CustomMessagingManager
                    .SendNamedMessage(MSG_SYNC, clientId, writer);
            }
        }

        private static void WriteLine(FastBufferWriter writer, List<int> line)
        {
            int count = Mathf.Min(line.Count, MAX_LINE_INNINGS);
            writer.WriteByteSafe((byte)count);
            for (int i = 0; i < count; i++) writer.WriteByteSafe((byte)Mathf.Min(line[i], 255));
        }

        private static void ReadLine(FastBufferReader reader, List<int> line)
        {
            line.Clear();
            reader.ReadByteSafe(out byte count);
            for (int i = 0; i < count; i++)
            {
                reader.ReadByteSafe(out byte runs);
                line.Add(runs);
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

            if (reader.Length > reader.Position)
            {
                reader.ReadByteSafe(out byte regulation);
                reader.ReadByteSafe(out byte blueHits);
                reader.ReadByteSafe(out byte redHits);
                RegulationInnings = regulation;
                BlueHits = blueHits;
                RedHits  = redHits;
                ReadLine(reader, blueLine);
                ReadLine(reader, redLine);
            }

            Debug.Log($"[{Plugin.MOD_NAME}] InningManager (client): inning {Inning} {(Half == 0 ? "TOP" : "BOT")} outs={Outs} home={HomeRuns} away={AwayRuns}");
            OnStateChanged?.Invoke();
        }
    }
}

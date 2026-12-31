using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-authoritative batter lineup manager.
    // Tracks which player is currently at bat, rotates through the lineup on out/walk/hit,
    // and teleports players to the batter's box or bench accordingly.
    public class BatterManager : MonoBehaviour
    {
        private static BatterManager instance;
        private static bool initialized = false;
        private const string MSG_STICK_TOSS = "baseball:StickToss";

        // Each team's players in the order they bat, without bots. It stays the same for the whole match:
        // whoever goes to position select keeps their place and is passed over while they are away.
        private static readonly List<ulong> lineupBlue = new List<ulong>();
        private static readonly List<ulong> lineupRed  = new List<ulong>();
        private static List<ulong> Lineup(PlayerTeam t) => t == PlayerTeam.Blue ? lineupBlue : lineupRed;

        // Whose turn it is in there, or was last. -1 before the first.
        private static int indexBlue = -1;
        private static int indexRed  = -1;

        // Bot batting queue — filled when all real players are on base
        private static List<ulong> botBatterQueue = new List<ulong>();
        private static int         botBatterIndex  = 0;

        // Deferred batter advance — fires on next Update when state returns to PrePitch
        private static bool pendingAdvance = false;
        private static bool pendingRetire  = false;
        private static bool stickTossWatchActive = false;
        private static ulong stickTossWatchClientId = ulong.MaxValue;
        private static readonly HashSet<ulong> sticklessRunners = new HashSet<ulong>();
        private static readonly Dictionary<ulong, TossedStickState> tossedStickStates = new Dictionary<ulong, TossedStickState>();
        private static readonly Dictionary<ulong, TossedStickState> clientTossedStickStates = new Dictionary<ulong, TossedStickState>();
        private static int configuredInning = -1;
        private static int configuredHalf = -1;
        private static int observedInning = -1;
        private static int observedHalf = -1;

        private static ulong? currentBatter = null;
        public static ulong? CurrentBatterClientId
        {
            get => currentBatter;
            private set
            {
                if (currentBatter == value) return;
                currentBatter = value;
                satDown = false;
                AtBatManager.Server_Resend(); // the scoreboard names the batter
            }
        }

        // Not while the next one is still on the way.
        public static bool IsBatterUp => CurrentBatterClientId.HasValue && !pendingAdvance;

        // Whoever batted last stays the current batter until the next one comes up. Put out or home while the
        // play goes on, they sit in the dugout already, and are held there like everybody else.
        private static bool satDown;
        public static bool IsBatter(ulong clientId) => CurrentBatterClientId == clientId && !satDown;

        public static bool IsSticklessRunner(ulong clientId)
            => sticklessRunners.Contains(clientId);

        public static bool IsBenchPlayer(Player player)
        {
            if (player == null) return false;
            if (IsWarmupPhase()) return false;
            if (player.Team != InningManager.BattingTeam) return false;
            return !IsBatter(player.OwnerClientId) && !ServerHooks.IsLiveRunner(player.OwnerClientId);
        }

        // Whoever waits has to be on their seat, however they came to leave it.
        public static void KeepOnBench(Player player)
        {
            Vector3 way = player.PlayerBody.transform.position - SpawnPointManager.GetBenchPosition(player);
            if (new Vector2(way.x, way.z).magnitude > OFF_THE_SEAT) TeleportToBench(player);
        }

        private static readonly Vector3 HomePlate = new Vector3(-0.257f, 0.150f, 0.253f);
        private static readonly Vector3 FirstBase = new Vector3(-0.665f, 0.150f, 26.530f);
        private static readonly Vector3 FirstBaseLineDir =
            new Vector3(FirstBase.x - HomePlate.x, 0f, FirstBase.z - HomePlate.z).normalized;
        private const float STICK_TOSS_DISTANCE_TO_FIRST = 5.5f;
        private const float STICK_TOSS_MAX_LINE_DRIFT = 8f;
        private static readonly Vector3 HiddenStickPosition = new Vector3(0f, -500f, 0f);
        // Skip a redundant teleport if the player is already within this distance of the target.
        private const float ALREADY_AT_TARGET_TOLERANCE = 0.6f;
        private const float OFF_THE_SEAT = 1f;

        private sealed class TossedStickState
        {
            public Stick Stick;
            public bool WasKinematic;
            public RigidbodyConstraints Constraints;
            public Collider[] Colliders;
            public bool[] ColliderStates;
            public Renderer[] Renderers;
            public bool[] RendererStates;
            public StickPositioner Positioner;
            public bool PositionerWasEnabled;
            public AudioSource[] PositionerAudioSources;
            public float[] PositionerAudioVolumes;
        }

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballBatterManager");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BatterManager>();

            ModeEvents.Subscribe<GameStateChanged>(OnGamePhaseChanged);
            ModeEvents.Subscribe<LevelSpawned>(OnLevelStarted);

            InningManager.OnStateChanged += OnInningStateChanged;

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                ModeEvents.Unsubscribe<GameStateChanged>(OnGamePhaseChanged);
                ModeEvents.Unsubscribe<LevelSpawned>(OnLevelStarted);
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MSG_STICK_TOSS);
                InningManager.OnStateChanged -= OnInningStateChanged;
                RestoreAllTossedSticks();
            }
            catch { }

            Reset();

            if (instance != null)
            {
                BaseballMode.Discard(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager shutdown");
        }

        // ── Event hooks ──────────────────────────────────────────────────────

        private static void OnLevelStarted(LevelSpawned _)
        {
            var messaging = NetworkManager.Singleton?.CustomMessagingManager;
            if (messaging == null) return;

            if (NetworkManager.Singleton?.IsServer != true)
                messaging.RegisterNamedMessageHandler(MSG_STICK_TOSS, OnStickTossMessageReceived);
        }

        private static void OnStickTossMessageReceived(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out ulong clientId);
                reader.ReadByte(out byte tossedByte);
                // The rest is only for older versions. They moved the stick there themselves, which the
                // server does anyway, and so the bat jumped in the batter's hands.
                ApplyClientStickTossState(clientId, tossedByte != 0);
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BatterManager: failed to read stick toss message: {ex.Message}");
            }
        }

        private static void OnGamePhaseChanged(GameStateChanged msg)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            if (!PuckApiCompat.TryGetGamePhaseChange(msg, out _, out var phase)) return;

            if (phase == GamePhase.FaceOff)
            {
                SetupHalfInningIfNeeded();
                // The game mode puts players who are still waiting on the field right after
                // this event. Run the batter/bench placement again so they end up in order.
                if (instance != null)
                {
                    if (battingTeamRepositionRoutine != null)
                        instance.StopCoroutine(battingTeamRepositionRoutine);
                    battingTeamRepositionRoutine = instance.StartCoroutine(RepositionBattingTeamRoutine());
                }
            }
            else if (phase == GamePhase.Warmup)
            {
                RestoreAllTossedSticks();
                Reset();
            }
        }

        private static Coroutine battingTeamRepositionRoutine;
        private const int   BATTING_REPOSITION_RETRY_ATTEMPTS = 2;
        private const float BATTING_REPOSITION_RETRY_SECONDS  = 0.15f;

        private static System.Collections.IEnumerator RepositionBattingTeamRoutine()
        {
            yield return null;

            for (int attempt = 0; attempt < BATTING_REPOSITION_RETRY_ATTEMPTS; attempt++)
            {
                if (IsWarmupPhase()) break;
                try
                {
                    PositionBattingTeam(InningManager.BattingTeam, announce: false);
                }
                catch (System.Exception ex)
                {
                    Debug.LogError($"[{Plugin.MOD_NAME}] BatterManager: reposition pass error: {ex.Message}");
                }
                yield return new WaitForSeconds(BATTING_REPOSITION_RETRY_SECONDS);
            }

            battingTeamRepositionRoutine = null;
        }

        private static void OnInningStateChanged()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            int inning = InningManager.Inning;
            int half = InningManager.Half;
            bool halfInningChanged = observedInning >= 0
                && (observedInning != inning || observedHalf != half);

            observedInning = inning;
            observedHalf = half;
            // Half-inning changed — rebuild lineup for new batting team
            if (!InningManager.GameOver && halfInningChanged && !IsWarmupPhase())
                SetupHalfInningIfNeeded();
        }

        // ── Core logic ───────────────────────────────────────────────────────

        private static void SetupHalfInning()
        {
            var battingTeam = InningManager.BattingTeam;
            if (!pendingAdvance) TakeBackTurn();
            pendingAdvance = false;
            pendingRetire = false;
            stickTossWatchActive = false;
            stickTossWatchClientId = ulong.MaxValue;
            RestoreAllTossedSticks();
            sticklessRunners.Clear();
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: configuring half-inning {InningManager.Inning} {(InningManager.Half == 0 ? "TOP" : "BOT")} for batting {battingTeam}");
            BuildLineup(battingTeam);
            BuildBotQueue(battingTeam);
            ServerHooks.RefreshRolesForHalf();
            PositionBattingTeam(battingTeam);
            AtBatManager.Server_Resend(); // the one on deck changed too
            foreach (var player in PuckPlayers.All)
                if (player.Team == InningManager.FieldingTeam) GameTips.Fielder(player);
        }

        // The batter who made the third out doesn't lead off the next inning. One who was still at
        // bat when a runner was put out does.
        private static void TakeBackTurn()
        {
            foreach (var team in new[] { PlayerTeam.Blue, PlayerTeam.Red })
            {
                int index = GetIndex(team);
                if (index >= 0 && Lineup(team)[index] == CurrentBatterClientId) SetIndex(team, index - 1);
            }
        }

        private static void BuildBotQueue(PlayerTeam team)
        {
            botBatterQueue.Clear();
            botBatterIndex = 0;
            foreach (var p in PuckPlayers.All
                .Where(p => p != null && p.Team == team && BotIdentity.IsFakeClientId(p.OwnerClientId))
                .OrderBy(p => SpawnPointManager.GetSlotIndex(PositionManager.GetPositionForPlayer(p))))
            {
                botBatterQueue.Add(p.OwnerClientId);
            }
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: bot queue built for {team} ({botBatterQueue.Count} bots)");
        }

        private static int  GetIndex(PlayerTeam t) => t == PlayerTeam.Blue ? indexBlue : indexRed;
        private static void SetIndex(PlayerTeam t, int v) { if (t == PlayerTeam.Blue) indexBlue = v; else indexRed = v; }

        private static void SetupHalfInningIfNeeded()
        {
            int inning = InningManager.Inning;
            int half = InningManager.Half;

            observedInning = inning;
            observedHalf = half;

            if (configuredInning == inning && configuredHalf == half)
                return;

            configuredInning = inning;
            configuredHalf = half;
            SetupHalfInning();
        }

        // Called after auto-spawn fills bots so the lineup and positions are rebuilt
        // with the full roster in place.
        public static void ForceRefreshHalfInning()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            configuredInning = -1;
            configuredHalf   = -1;
            SetupHalfInningIfNeeded();
        }

        private static bool IsWarmupPhase()
        {
            var gm = Managers.Game;
            return gm != null && gm.Phase == GamePhase.Warmup;
        }

        // Adds the new players, by their numbers, and goes on to whoever leads off.
        private static void BuildLineup(PlayerTeam team)
        {
            var lineup = Lineup(team);
            lineup.AddRange(PuckPlayers.All
                .Where(p => p != null
                         && p.Team == team
                         && HasPosition(p.OwnerClientId)
                         && !BotIdentity.IsFakeClientId(p.OwnerClientId)
                         && !lineup.Contains(p.OwnerClientId))
                .OrderBy(p => p.Number)
                .Select(p => p.OwnerClientId)
                .ToList());

            int first = NextSlot(team);
            if (first >= 0) SetIndex(team, first);
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: lineup built for {team} ({lineup.Count} players)");
        }

        private static bool HasPosition(ulong id)
        {
            Player player = PuckPlayers.ByClientId(id);
            return player != null && PositionManager.GetPositionForPlayer(player) != BaseballPosition.None;
        }

        // The next in the order who is there and not on base, or -1.
        private static int NextSlot(PlayerTeam team)
        {
            var lineup = Lineup(team);
            for (int i = 1; i <= lineup.Count; i++)
            {
                int slot = (GetIndex(team) + i) % lineup.Count;
                if (HasPosition(lineup[slot]) && !ServerHooks.IsLiveRunner(lineup[slot])) return slot;
            }
            return -1;
        }

        // A player who takes a position while their team bats goes to the end of the order.
        public static void AddToLineup(Player player)
        {
            ulong id = player.OwnerClientId;
            if (configuredInning < 0 || player.Team != InningManager.BattingTeam) return;
            var order = BotIdentity.IsFakeClientId(id) ? botBatterQueue : Lineup(player.Team);
            if (!order.Contains(id)) order.Add(id);
            if (!CurrentBatterClientId.HasValue) QueueBatterAdvance();
            AtBatManager.Server_Resend();
        }

        // They left the team or the server.
        public static void RemoveFromLineup(ulong id)
        {
            foreach (var team in new[] { PlayerTeam.Blue, PlayerTeam.Red })
            {
                int slot = Lineup(team).IndexOf(id);
                if (slot < 0) continue;
                Lineup(team).RemoveAt(slot);
                // Keep pointing at the same player; if it was this one, at the player before,
                // because the search for a batter starts one further on.
                if (slot <= GetIndex(team)) SetIndex(team, GetIndex(team) - 1);
            }
            StopBatting(id);
        }

        // They gave up their position. If they were up, the next one takes over.
        public static void StopBatting(ulong id)
        {
            botBatterQueue.Remove(id);
            if (CurrentBatterClientId == id)
            {
                CurrentBatterClientId = null;
                QueueBatterAdvance();
            }
            AtBatManager.Server_Resend();
        }

        private static void PositionBattingTeam(PlayerTeam battingTeam, bool announce = true)
        {
            // When a match starts, the last players may get their position only after the first look.
            int slot = GetIndex(battingTeam);
            if (slot < 0 || !HasPosition(Lineup(battingTeam)[slot])) slot = NextSlot(battingTeam);
            Player batter = null;
            if (slot >= 0)
            {
                SetIndex(battingTeam, slot);
                batter = PuckPlayers.ByClientId(Lineup(battingTeam)[slot]);
                CurrentBatterClientId = batter.OwnerClientId;
                TeleportToBatterBox(batter);
                Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: {batter.Username} up to bat");
                if (announce) GameTips.Batter(batter.OwnerClientId);
            }

            // The rest sit in the dugout. When no real players bat, the first available bot does.
            foreach (var player in PuckPlayers.All)
            {
                if (player == null || player == batter || player.Team != battingTeam) continue;

                // No real batter — promote first bot to batter's box
                if (batter == null && BotIdentity.IsFakeClientId(player.OwnerClientId))
                {
                    batter = player;
                    botBatterIndex = botBatterQueue.IndexOf(player.OwnerClientId) + 1; // or the same one is next again
                    CurrentBatterClientId = player.OwnerClientId;
                    TeleportToBatterBox(player);
                    Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: bot {player.Username} up to bat");
                    continue;
                }

                TeleportToBench(player);
            }
        }

        // ── Public API ───────────────────────────────────────────────────────

        public static Player GetCurrentBatter()
        {
            if (CurrentBatterClientId == null) return null;
            return PuckPlayers.ByClientId(CurrentBatterClientId.Value);
        }

        // From 1, or 0 for someone who isn't in it. Bots come after the people.
        public static int PlaceInOrder(ulong clientId)
        {
            var lineup = Lineup(InningManager.BattingTeam);
            int place = lineup.IndexOf(clientId);
            if (place >= 0) return place + 1;
            place = botBatterQueue.IndexOf(clientId);
            return place >= 0 ? lineup.Count + place + 1 : 0;
        }

        // Who bats next, as things are now (FindNextEligibleBatter). Null when it depends on the batter: with
        // everybody else on base they come again, unless they get there too.
        public static ulong? GetOnDeckBatterClientId()
        {
            var team = InningManager.BattingTeam;
            var lineup = Lineup(team);
            for (int i = 1; i <= lineup.Count; i++)
            {
                ulong id = lineup[(GetIndex(team) + i) % lineup.Count];
                if (id == CurrentBatterClientId) return null;
                if (HasPosition(id) && !ServerHooks.IsLiveRunner(id)) return id;
            }

            for (int i = 0; i < botBatterQueue.Count; i++)
            {
                ulong id = botBatterQueue[(botBatterIndex + i) % botBatterQueue.Count];
                if (id != CurrentBatterClientId && !ServerHooks.IsLiveRunner(id)) return id;
            }
            return null;
        }

        public static void BeginStickTossWatch()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!CurrentBatterClientId.HasValue) return;

            stickTossWatchActive = true;
            stickTossWatchClientId = CurrentBatterClientId.Value;
        }

        public static void CancelStickTossWatch(bool restoreStick)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            ulong watchedId = stickTossWatchClientId;
            stickTossWatchActive = false;
            stickTossWatchClientId = ulong.MaxValue;

            if (restoreStick && watchedId != ulong.MaxValue)
                RestoreStickForPlayerId(watchedId);
        }

        public static void RestoreStickForPlayerId(ulong clientId)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            bool wasStickless = sticklessRunners.Contains(clientId) || tossedStickStates.ContainsKey(clientId);
            var player = PuckPlayers.ByClientId(clientId);
            if (player == null) return;
            RestoreTossedStick(player);
            EnsureStickSpawned(player);
            sticklessRunners.Remove(clientId);
            if (wasStickless)
                BroadcastStickTossState(clientId, false, Vector3.zero, Quaternion.identity, player.Team);
        }

        // Nobody holds a stick on the bench or on a base.
        public static void TakeStick(ulong clientId)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            var player = PuckPlayers.ByClientId(clientId);
            if (player == null) return;

            DespawnRunnerStick(player);
            tossedStickStates.Remove(clientId);
            sticklessRunners.Add(clientId);
            BroadcastStickTossState(clientId, true, Vector3.zero, Quaternion.identity, player.Team);
        }

        public static void RestoreAllTossedSticks()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            foreach (ulong id in sticklessRunners.ToArray())
                RestoreStickForPlayerId(id);
            sticklessRunners.Clear();
            tossedStickStates.Clear();
            stickTossWatchActive = false;
            stickTossWatchClientId = ulong.MaxValue;
        }

        public static bool TryGetBattingSpawnForPlayer(Player player, out Vector3 spawn)
        {
            spawn = Vector3.zero;
            if (player == null) return false;
            if (IsWarmupPhase()) return false;
            if (player.Team != InningManager.BattingTeam) return false;

            // Without a batter the next one is fetched from their seat in a moment.
            spawn = IsBatter(player.OwnerClientId)
                ? SpawnPointManager.GetBatterSpawnForPlayer(player)
                : SpawnPointManager.GetBenchPosition(player);
            BaseballSpawnDiagnostics.Log($"TryGetBattingSpawn id={player.OwnerClientId} name={player.Username} target={spawn} currentBatter={CurrentBatterClientId?.ToString() ?? "none"}");
            return spawn != Vector3.zero;
        }

        public static void AdvanceBatter(bool retireCurrentBatter = false)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (InningManager.GameOver) return;

            ulong? nextId = FindNextEligibleBatter(InningManager.BattingTeam);

            // Retire current batter to bench on strikeout. Someone who bats alone is next again, and stays.
            if (retireCurrentBatter && CurrentBatterClientId.HasValue && CurrentBatterClientId != nextId)
            {
                var retired = PuckPlayers.ByClientId(CurrentBatterClientId.Value);
                if (retired != null) TeleportToBench(retired);
            }

            if (!nextId.HasValue)
            {
                // No one left to bat (everyone real is on base, no bots queued). Clear
                // the slot so downstream systems (swing detector, locks, audio) stop
                // treating the just-retired player as the active batter.
                if (retireCurrentBatter)
                {
                    CurrentBatterClientId = null;
                    Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: no eligible next batter — cleared CurrentBatterClientId");
                }
                return;
            }

            var next = PuckPlayers.ByClientId(nextId.Value);
            if (next == null) return;

            CurrentBatterClientId = nextId;
            TeleportToBatterBox(next);
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: {next.Username} up to bat");
            GameTips.Batter(next.OwnerClientId);
        }

        private static ulong? FindNextEligibleBatter(PlayerTeam team)
        {
            var lineup = Lineup(team);
            int index = GetIndex(team);

            // 1. Try real players in order — skip any currently on base as runners
            int next = NextSlot(team);
            if (next >= 0)
            {
                SetIndex(team, next);
                return lineup[next];
            }

            // 2. All real players are on base — cycle through bot queue
            if (botBatterQueue.Count > 0)
            {
                for (int attempts = 0; attempts < botBatterQueue.Count; attempts++)
                {
                    ulong botId = botBatterQueue[botBatterIndex % botBatterQueue.Count];
                    botBatterIndex++;
                    if (!ServerHooks.IsLiveRunner(botId))
                        return botId;
                }
            }

            // 3. Lineup exhausted — every batter on this team is currently on base.
            //    Recycle the next-in-order runner back to the box (HCBB-style) so
            //    short rosters don't softlock with bases loaded. Their base claim
            //    is dropped silently.
            for (int i = 1; i <= lineup.Count; i++)
            {
                int slot = (index + i) % lineup.Count;
                ulong id = lineup[slot];
                if (ServerHooks.IsLiveRunner(id))
                {
                    SetIndex(team, slot);
                    ServerHooks.RecycleRunnerAsBatter(id);
                    return id;
                }
            }
            if (botBatterQueue.Count > 0)
            {
                for (int attempts = 0; attempts < botBatterQueue.Count; attempts++)
                {
                    ulong botId = botBatterQueue[botBatterIndex % botBatterQueue.Count];
                    botBatterIndex++;
                    if (ServerHooks.IsLiveRunner(botId))
                    {
                        ServerHooks.RecycleRunnerAsBatter(botId);
                        return botId;
                    }
                }
            }

            return null;
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private static void TeleportToBatterBox(Player player)
        {
            Vector3    pos = SpawnPointManager.GetBatterSpawnForPlayer(player);
            Quaternion rot = Batting.Facing(player.Handedness);
            BaseballSpawnDiagnostics.Log($"TeleportToBatterBox start id={player?.OwnerClientId} name={player?.Username} target={pos}");
            satDown = false;
            ServerHooks.ApplyRoleForHalf(player);
            if (IsReadyInBox(player)) return;
            sticklessRunners.Remove(player.OwnerClientId);
            tossedStickStates.Remove(player.OwnerClientId);
            EnsureStickSpawned(player);
            RestoreStickForAtBat(player);

            if (player.PlayerBody != null)
            {
                bool alreadyHere = Batting.IsInBox(player.PlayerBody.transform.position, player.Handedness);
                if (!alreadyHere)
                {
                    PreparePlayerBodyForTeleport(player.PlayerBody);
                    player.PlayerBody.Server_Teleport(pos, rot);
                    BaseballSpawnDiagnostics.Log($"TeleportToBatterBox teleported id={player.OwnerClientId} body={player.PlayerBody.transform.position}");
                    BroadcastStickTossState(player.OwnerClientId, false, pos, rot, player.Team);
                }
                LockPlayerBody(player.PlayerBody, keepStickFree: true);
            }
            else
            {
                BaseballSpawnDiagnostics.Log($"TeleportToBatterBox respawn id={player.OwnerClientId}");
                PuckApiCompat.RespawnCharacter(player, pos, rot, player.Role);
            }
        }

        // In the box with the bat in hand, where BattingServer keeps them. There is nothing to put right, and
        // everything that puts a player in place would only stop the bat in the middle of a move.
        private static bool IsReadyInBox(Player player) =>
            player.PlayerBody != null
            && player.Stick != null && player.Stick.NetworkObject != null && player.Stick.NetworkObject.IsSpawned
            && !sticklessRunners.Contains(player.OwnerClientId)
            && Batting.IsInBox(player.PlayerBody.transform.position, player.Handedness);

        // Puts a batter who isn't there back into the box, where BattingServer keeps them until they hit
        // the ball.
        public static void LockBatterInBox()
        {
            if (!CurrentBatterClientId.HasValue) return;
            ulong id = CurrentBatterClientId.Value;
            // Don't yank a batter who's already become a runner (walk path before
            // AdvanceBatter runs), or sits down.
            if (satDown || ServerHooks.IsLiveRunner(id)) return;

            var batter = PuckPlayers.ByClientId(id);
            if (batter?.PlayerBody == null || IsReadyInBox(batter)) return;
            Vector3 spawn = SpawnPointManager.GetBatterSpawnForPlayer(batter);
            Quaternion rot = Batting.Facing(batter.Handedness);
            EnsureStickSpawned(batter);
            RestoreStickForAtBat(batter);

            bool alreadyHere = Batting.IsInBox(batter.PlayerBody.transform.position, batter.Handedness);
            if (!alreadyHere)
            {
                PreparePlayerBodyForTeleport(batter.PlayerBody);
                batter.PlayerBody.Server_Teleport(spawn, rot);
                BroadcastStickTossState(batter.OwnerClientId, false, spawn, rot, batter.Team);
            }
            LockPlayerBody(batter.PlayerBody, keepStickFree: true);
        }

        // Queue a batter advance — fires on next Update once state returns to PrePitch.
        public static void QueueBatterAdvance(bool retire = false)
        {
            pendingAdvance = true;
            pendingRetire  = retire;
        }

        private void Update()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            UpdateStickTossWatch();

            if (!pendingAdvance) return;
            if (GameStateManager.CurrentState != BaseballState.PrePitch) return;

            pendingAdvance = false;
            bool retire    = pendingRetire;
            pendingRetire  = false;
            AdvanceBatter(retire);
        }

        private static void UpdateStickTossWatch()
        {
            if (!stickTossWatchActive || stickTossWatchClientId == ulong.MaxValue) return;
            if (sticklessRunners.Contains(stickTossWatchClientId)) return;

            var player = PuckPlayers.ByClientId(stickTossWatchClientId);
            if (player?.PlayerBody == null)
            {
                stickTossWatchActive = false;
                stickTossWatchClientId = ulong.MaxValue;
                return;
            }

            Vector3 pos = player.PlayerBody.transform.position;
            Vector3 flatDelta = new Vector3(pos.x - HomePlate.x, 0f, pos.z - HomePlate.z);
            float distanceDownLine = Vector3.Dot(flatDelta, FirstBaseLineDir);
            if (distanceDownLine < STICK_TOSS_DISTANCE_TO_FIRST) return;

            Vector3 closestOnLine = new Vector3(HomePlate.x, 0f, HomePlate.z) + FirstBaseLineDir * distanceDownLine;
            Vector3 flatPos = new Vector3(pos.x, 0f, pos.z);
            if (Vector3.Distance(flatPos, closestOnLine) > STICK_TOSS_MAX_LINE_DRIFT) return;

            TossStickForRunner(player);
            stickTossWatchActive = false;
            stickTossWatchClientId = ulong.MaxValue;
        }

        private static void TossStickForRunner(Player player)
        {
            if (player == null) return;
            ulong id = player.OwnerClientId;
            if (sticklessRunners.Contains(id)) return;
            Stick stick = player.Stick;

            try
            {
                if (stick != null)
                    tossedStickStates[id] = CaptureTossedStickState(stick);

                DespawnRunnerStick(player);

                sticklessRunners.Add(id);
                BroadcastStickTossState(id, true, Vector3.zero, Quaternion.identity, player.Team);
                Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: {player.Username} tossed stick on way to first");
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BatterManager: failed to toss stick for {player.Username}: {ex.Message}");
            }
        }

        private static void DespawnRunnerStick(Player player)
        {
            Stick stick = player?.Stick;
            if (stick == null) return;

            if (stick.Rigidbody != null)
            {
                stick.Rigidbody.isKinematic = false;
                stick.Rigidbody.constraints = RigidbodyConstraints.None;
                stick.Rigidbody.linearVelocity = Vector3.zero;
                stick.Rigidbody.angularVelocity = Vector3.zero;
            }

            if (stick.NetworkObject != null && stick.NetworkObject.IsSpawned)
                stick.NetworkObject.Despawn(true);

            if (player != null && player.Stick == stick)
                player.Stick = null;
        }

        private static void BroadcastStickTossState(
            ulong clientId,
            bool tossed,
            Vector3 propPosition,
            Quaternion propRotation,
            PlayerTeam team)
        {
            var nm = NetworkManager.Singleton;
            var messaging = nm?.CustomMessagingManager;
            if (nm == null || messaging == null) return;

            if (nm.IsClient)
                ApplyClientStickTossState(clientId, tossed);

            foreach (ulong targetId in nm.ConnectedClientsIds)
            {
                using var writer = new FastBufferWriter(64, Allocator.Temp);
                writer.WriteValueSafe(clientId);
                writer.WriteByte(tossed ? (byte)1 : (byte)0);
                writer.WriteValueSafe(propPosition.x);
                writer.WriteValueSafe(propPosition.y);
                writer.WriteValueSafe(propPosition.z);
                writer.WriteValueSafe(propRotation.x);
                writer.WriteValueSafe(propRotation.y);
                writer.WriteValueSafe(propRotation.z);
                writer.WriteValueSafe(propRotation.w);
                writer.WriteByte((byte)team);
                messaging.SendNamedMessage(MSG_STICK_TOSS, targetId, writer);
            }
        }

        private static void ApplyClientStickTossState(ulong clientId, bool tossed)
        {
            var player = PuckPlayers.ByClientId(clientId);
            Stick stick = player?.Stick;

            if (tossed)
                sticklessRunners.Add(clientId);
            else
                sticklessRunners.Remove(clientId);

            if (stick == null)
            {
                clientTossedStickStates.Remove(clientId);
                return;
            }

            if (tossed)
            {
                clientTossedStickStates.Remove(clientId);
                if (player != null && player.Stick == stick)
                    player.Stick = null;
            }
            else
            {
                if (clientTossedStickStates.TryGetValue(clientId, out var state))
                {
                    RestoreEnabled(state.Colliders, state.ColliderStates);
                    RestoreEnabled(state.Renderers, state.RendererStates);
                    SetStickSystemSuppressed(state, false);
                    clientTossedStickStates.Remove(clientId);
                }
                else
                {
                    SetEnabled(stick.GetComponentsInChildren<Collider>(true), true);
                    SetEnabled(stick.GetComponentsInChildren<Renderer>(true), true);
                }
            }
        }

        private static void SetStickSystemSuppressed(TossedStickState state, bool suppressed)
        {
            if (state == null) return;

            StickPositioner positioner = state.Positioner;
            if (state.PositionerAudioSources != null)
            {
                for (int i = 0; i < state.PositionerAudioSources.Length; i++)
                {
                    var source = state.PositionerAudioSources[i];
                    if (source == null) continue;

                    if (suppressed)
                    {
                        source.Stop();
                        source.volume = 0f;
                    }
                    else if (state.PositionerAudioVolumes != null && i < state.PositionerAudioVolumes.Length)
                    {
                        source.volume = state.PositionerAudioVolumes[i];
                    }
                }
            }

            if (positioner == null) return;
            var syncedAudios = positioner.GetComponentsInChildren<SynchronizedAudio>(true);
            for (int i = 0; i < syncedAudios.Length; i++)
            {
                if (syncedAudios[i] != null && suppressed)
                    syncedAudios[i].Server_SetVolume(0f);
            }
        }

        private static TossedStickState CaptureTossedStickState(Stick stick)
        {
            var state = new TossedStickState
            {
                Stick = stick,
                WasKinematic = stick.Rigidbody != null && stick.Rigidbody.isKinematic,
                Constraints = stick.Rigidbody != null ? stick.Rigidbody.constraints : RigidbodyConstraints.None,
                Colliders = stick.GetComponentsInChildren<Collider>(true),
                Renderers = stick.GetComponentsInChildren<Renderer>(true),
                Positioner = stick.Player != null ? stick.Player.StickPositioner : null
            };
            state.PositionerWasEnabled = state.Positioner == null || state.Positioner.enabled;
            CapturePositionerAudioState(state);

            state.ColliderStates = new bool[state.Colliders.Length];
            for (int i = 0; i < state.Colliders.Length; i++)
                state.ColliderStates[i] = state.Colliders[i] != null && state.Colliders[i].enabled;

            state.RendererStates = new bool[state.Renderers.Length];
            for (int i = 0; i < state.Renderers.Length; i++)
                state.RendererStates[i] = state.Renderers[i] != null && state.Renderers[i].enabled;

            return state;
        }

        private static void RestoreTossedStick(Player player)
        {
            if (player == null) return;
            ulong id = player.OwnerClientId;
            if (!tossedStickStates.TryGetValue(id, out var state))
                return;

            Stick stick = state.Stick != null ? state.Stick : player.Stick;
            if (stick?.Rigidbody == null)
            {
                tossedStickStates.Remove(id);
                sticklessRunners.Remove(id);
                return;
            }

            RestoreEnabled(state.Colliders, state.ColliderStates);
            RestoreEnabled(state.Renderers, state.RendererStates);
            SetStickSystemSuppressed(state, false);

            Vector3 stickPos = player.StickPositioner != null
                ? player.StickPositioner.RaycastOriginPosition
                : (player.PlayerBody != null ? player.PlayerBody.transform.position : stick.transform.position);
            Quaternion stickRot = player.PlayerBody != null
                ? Quaternion.LookRotation(player.PlayerBody.transform.right, Vector3.up)
                : stick.transform.rotation;

            stick.Rigidbody.isKinematic = false;
            stick.Rigidbody.constraints = RigidbodyConstraints.None;
            stick.Server_Teleport(stickPos, stickRot);
            stick.Rigidbody.isKinematic = state.WasKinematic;
            stick.Rigidbody.constraints = state.Constraints;
            stick.Server_Unfreeze();

            tossedStickStates.Remove(id);
            sticklessRunners.Remove(id);
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: restored tossed stick for {player.Username}");
        }

        private static void RestoreStickForAtBat(Player player)
        {
            if (player == null) return;

            if (player.Stick == null || player.Stick.NetworkObject == null || !player.Stick.NetworkObject.IsSpawned)
                EnsureStickSpawned(player);
            else
                RestoreTossedStick(player);

            sticklessRunners.Remove(player.OwnerClientId);
            tossedStickStates.Remove(player.OwnerClientId);

            Stick stick = player.Stick;
            if (stick?.Rigidbody != null)
            {
                SetEnabled(stick.GetComponentsInChildren<Collider>(true), true);
                SetEnabled(stick.GetComponentsInChildren<Renderer>(true), true);
                stick.Rigidbody.isKinematic = false;
                stick.Rigidbody.constraints = RigidbodyConstraints.None;
                stick.Rigidbody.linearVelocity = Vector3.zero;
                stick.Rigidbody.angularVelocity = Vector3.zero;
                stick.Server_Unfreeze();
            }

            if (player.PlayerBody != null)
            {
                player.PlayerBody.Server_SetSliding(false);
                player.PlayerBody.Server_SetExtendedLeft(false);
                player.PlayerBody.Server_SetExtendedRight(false);
            }

            BroadcastStickTossState(player.OwnerClientId, false, Vector3.zero, Quaternion.identity, player.Team);
        }

        private static void CapturePositionerAudioState(TossedStickState state)
        {
            if (state?.Positioner == null) return;

            state.PositionerAudioSources = state.Positioner.GetComponentsInChildren<AudioSource>(true);
            state.PositionerAudioVolumes = new float[state.PositionerAudioSources.Length];
            for (int i = 0; i < state.PositionerAudioSources.Length; i++)
                state.PositionerAudioVolumes[i] = state.PositionerAudioSources[i] != null
                    ? state.PositionerAudioSources[i].volume
                    : 0f;
        }

        private static void SetEnabled(Collider[] colliders, bool enabled)
        {
            if (colliders == null) return;
            for (int i = 0; i < colliders.Length; i++)
                if (colliders[i] != null)
                    colliders[i].enabled = enabled;
        }

        private static void SetEnabled(Renderer[] renderers, bool enabled)
        {
            if (renderers == null) return;
            for (int i = 0; i < renderers.Length; i++)
                if (renderers[i] != null)
                    renderers[i].enabled = enabled;
        }

        private static void RestoreEnabled(Collider[] colliders, bool[] states)
        {
            if (colliders == null || states == null) return;
            for (int i = 0; i < colliders.Length && i < states.Length; i++)
                if (colliders[i] != null)
                    colliders[i].enabled = states[i];
        }

        private static void RestoreEnabled(Renderer[] renderers, bool[] states)
        {
            if (renderers == null || states == null) return;
            for (int i = 0; i < renderers.Length && i < states.Length; i++)
                if (renderers[i] != null)
                    renderers[i].enabled = states[i];
        }

        public static void TeleportToBench(Player player)
        {
            Vector3 bench = SpawnPointManager.GetBenchPosition(player);
            if (bench == Vector3.zero) return; // still choosing a position
            Quaternion rot = SpawnPointManager.GetSpawnRotation(bench);
            BaseballSpawnDiagnostics.Log($"TeleportToBench start id={player?.OwnerClientId} name={player?.Username} target={bench}");
            if (CurrentBatterClientId == player.OwnerClientId) satDown = true;
            ServerHooks.ApplyRoleForHalf(player);
            if (player.PlayerBody != null)
            {
                TakeStick(player.OwnerClientId);
                bool alreadyHere = Vector3.Distance(player.PlayerBody.transform.position, bench) <= ALREADY_AT_TARGET_TOLERANCE;
                if (!alreadyHere)
                {
                    PreparePlayerBodyForTeleport(player.PlayerBody);
                    player.PlayerBody.Server_Teleport(bench, rot);
                    BaseballSpawnDiagnostics.Log($"TeleportToBench teleported id={player.OwnerClientId} body={player.PlayerBody.transform.position}");
                }
                LockPlayerBody(player.PlayerBody, keepStickFree: false);
            }
            else
            {
                BaseballSpawnDiagnostics.Log($"TeleportToBench respawn id={player.OwnerClientId}");
                PuckApiCompat.RespawnCharacter(player, bench, rot, player.Role);
            }
        }

        private static void Teleport(Player player, Vector3 pos)
        {
            EnsureStickSpawned(player);
            if (player.PlayerBody != null)
            {
                PreparePlayerBodyForTeleport(player.PlayerBody);
                player.PlayerBody.Server_Teleport(pos, Quaternion.identity);
            }
            else
                PuckApiCompat.RespawnCharacter(player, pos, Quaternion.identity, player.Role);
        }

        private static void EnsureStickSpawned(Player player)
        {
            if (player?.PlayerBody == null) return;
            if (player.Stick != null && player.Stick.NetworkObject != null && player.Stick.NetworkObject.IsSpawned)
                return;
            if (player.StickPositioner == null) return;

            Vector3 stickPos = player.StickPositioner.RaycastOriginPosition;
            Quaternion stickRot = Quaternion.LookRotation(player.PlayerBody.transform.right, Vector3.up);
            player.Server_SpawnStick(stickPos, stickRot, player.Role);
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: restored stick for {player.Username}");
        }

        private static void PreparePlayerBodyForTeleport(PlayerBody body)
        {
            if (body == null) return;
            if (body.Rigidbody != null)
            {
                body.Rigidbody.isKinematic = false;
                body.Rigidbody.constraints = RigidbodyConstraints.None;
                body.Rigidbody.linearVelocity = Vector3.zero;
                body.Rigidbody.angularVelocity = Vector3.zero;
            }
            body.Server_Unfreeze();
            ResetUprightPose(body);

            Stick stick = body.Stick;
            if (stick?.Rigidbody != null)
            {
                stick.Rigidbody.isKinematic = false;
                stick.Rigidbody.constraints = RigidbodyConstraints.None;
                stick.Rigidbody.linearVelocity = Vector3.zero;
                stick.Rigidbody.angularVelocity = Vector3.zero;
                stick.Server_Unfreeze();
            }
        }

        // Clears slide / extend / slipped / fallen state and snaps KeepUpright
        // back to a balanced pose. Without this, freezing a player mid-slip or
        // mid-fall leaves them visually face-down or sideways on the bench.
        public static void ResetUprightPose(PlayerBody body)
        {
            if (body == null) return;
            try { body.Server_StandUp(); } catch { }
            if (body.KeepUpright != null) body.KeepUpright.Balance = 1f;
            body.Server_SetSliding(false);
            body.Server_SetExtendedLeft(false);
            body.Server_SetExtendedRight(false);
        }

        private static void LockPlayerBody(PlayerBody body, bool keepStickFree)
        {
            if (body == null) return;
            if (body.Rigidbody != null)
                body.Rigidbody.isKinematic = false;
            body.Server_Freeze();

            Stick stick = body.Stick;
            if (stick?.Rigidbody != null)
            {
                stick.Rigidbody.isKinematic = false;
                if (keepStickFree)
                    stick.Server_Unfreeze();
                else
                    stick.Server_Freeze();
            }
        }

        private static void Reset()
        {
            CurrentBatterClientId = null;
            satDown = false;
            indexBlue = -1;
            indexRed  = -1;
            configuredInning = -1;
            configuredHalf = -1;
            observedInning = -1;
            observedHalf = -1;
            lineupBlue.Clear();
            lineupRed.Clear();
            botBatterQueue.Clear();
            botBatterIndex  = 0;
            pendingAdvance  = false;
            pendingRetire   = false;
            stickTossWatchActive = false;
            stickTossWatchClientId = ulong.MaxValue;
            sticklessRunners.Clear();
            tossedStickStates.Clear();
            clientTossedStickStates.Clear();
        }
    }
}

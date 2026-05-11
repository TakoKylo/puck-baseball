using System.Collections.Generic;
using System.Linq;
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

        // Ordered client IDs per team (real players only, sorted by Number)
        private static List<ulong> lineupBlue = new List<ulong>();
        private static List<ulong> lineupRed  = new List<ulong>();

        // Current position in each team's lineup (wraps around)
        private static int indexBlue = 0;
        private static int indexRed  = 0;

        // Bot batting queue — filled when all real players are on base
        private static List<ulong> botBatterQueue = new List<ulong>();
        private static int         botBatterIndex  = 0;

        // Deferred batter advance — fires on next Update when state returns to PrePitch
        private static bool pendingAdvance = false;
        private static bool pendingRetire  = false;
        private static int configuredInning = -1;
        private static int configuredHalf = -1;
        private static int observedInning = -1;
        private static int observedHalf = -1;

        public static ulong? CurrentBatterClientId { get; private set; } = null;

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballBatterManager");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BatterManager>();

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnGamePhaseChanged", OnGamePhaseChanged);

            InningManager.OnStateChanged += OnInningStateChanged;

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnGamePhaseChanged", OnGamePhaseChanged);
                InningManager.OnStateChanged -= OnInningStateChanged;
            }
            catch { }

            Reset();

            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager shutdown");
        }

        // ── Event hooks ──────────────────────────────────────────────────────

        private static void OnGamePhaseChanged(System.Collections.Generic.Dictionary<string, object> msg)
        {
            if (!NetworkManager.Singleton.IsServer) return;

            var phase = (GamePhase)msg["newGamePhase"];

            if (phase == GamePhase.FaceOff)
                SetupHalfInningIfNeeded();
            else if (phase == GamePhase.Warmup)
                Reset();
        }

        private static void OnInningStateChanged()
        {
            if (!NetworkManager.Singleton.IsServer) return;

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
            BuildLineup(battingTeam);
            BuildBotQueue(battingTeam);
            PositionBattingTeam(battingTeam);
        }

        private static void BuildBotQueue(PlayerTeam team)
        {
            botBatterQueue.Clear();
            botBatterIndex = 0;
            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            foreach (var p in pm.GetPlayers()
                .Where(p => p != null && p.Team.Value == team && DebugCommandHandler.IsFakeClientId(p.OwnerClientId))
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
            if (!NetworkManager.Singleton.IsServer) return;
            configuredInning = -1;
            configuredHalf   = -1;
            SetupHalfInningIfNeeded();
        }

        private static bool IsWarmupPhase()
        {
            var gm = NetworkBehaviourSingleton<GameManager>.Instance;
            return gm != null && gm.GameState.Value.Phase == GamePhase.Warmup;
        }

        private static void BuildLineup(PlayerTeam team)
        {
            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            var players = pm.GetPlayers()
                .Where(p => p != null
                         && p.Team.Value == team
                         && !DebugCommandHandler.IsFakeClientId(p.OwnerClientId))
                .OrderBy(p => p.Number.Value)
                .Select(p => p.OwnerClientId)
                .ToList();

            if (team == PlayerTeam.Blue) lineupBlue = players;
            else                         lineupRed  = players;

            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: lineup built for {team} ({players.Count} players)");
        }

        private static void PositionBattingTeam(PlayerTeam battingTeam)
        {
            var lineup = battingTeam == PlayerTeam.Blue ? lineupBlue : lineupRed;
            var index  = battingTeam == PlayerTeam.Blue ? indexBlue  : indexRed;

            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            // Real-player lineup: first bats, rest fill ordered bench slots
            for (int i = 0; i < lineup.Count; i++)
            {
                int slot   = (index + i) % lineup.Count;
                var player = pm.GetPlayerByClientId(lineup[slot]);
                if (player == null) continue;

                if (i == 0)
                {
                    CurrentBatterClientId = lineup[slot];
                    TeleportToBatterBox(player);
                    Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: {player.Username.Value} up to bat");
                    GameChat.Send($"[BATTER] {player.Username.Value} is up to bat");
                }
                else
                {
                    Vector3 bench = SpawnPointManager.GetBenchPosition(battingTeam, i - 1);
                    if (bench != Vector3.zero)
                        TeleportToBench(player, bench);
                }
            }

            // Non-lineup players (bots) go to their position-based bench slot.
            // This matches TryGetBattingSpawnForPlayer so Puck's own FaceOff respawn
            // lands at the same position as our explicit teleport.
            // When no real players bat, designate the first available bot as batter.
            var lineupSet = new System.Collections.Generic.HashSet<ulong>(lineup);
            ulong botBatterId = 0;
            foreach (var player in pm.GetPlayers())
            {
                if (player == null) continue;
                if (player.Team.Value != battingTeam) continue;
                if (lineupSet.Contains(player.OwnerClientId)) continue;

                // No real batter — promote first bot to batter's box
                if (lineup.Count == 0 && botBatterId == 0 && DebugCommandHandler.IsFakeClientId(player.OwnerClientId))
                {
                    botBatterId = player.OwnerClientId;
                    CurrentBatterClientId = botBatterId;
                    TeleportToBatterBox(player);
                    Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: bot {player.Username.Value} up to bat");
                    GameChat.Send($"[BATTER] {player.Username.Value} is up to bat");
                    continue;
                }

                var claimedPos = PositionManager.GetPositionForPlayer(player);
                if (claimedPos == BaseballPosition.None) continue;

                int benchIdx = SpawnPointManager.GetBenchIndexForPosition(claimedPos);
                Vector3 bench = SpawnPointManager.GetBenchPosition(battingTeam, benchIdx);
                if (bench == Vector3.zero) continue;
                TeleportToBench(player, bench);
            }
        }

        // ── Public API ───────────────────────────────────────────────────────

        public static Player GetCurrentBatter()
        {
            if (CurrentBatterClientId == null) return null;
            return NetworkBehaviourSingleton<PlayerManager>.Instance
                ?.GetPlayerByClientId(CurrentBatterClientId.Value);
        }

        public static ulong? GetOnDeckBatterClientId()
        {
            var battingTeam = InningManager.BattingTeam;
            var lineup = battingTeam == PlayerTeam.Blue ? lineupBlue : lineupRed;

            if (CurrentBatterClientId.HasValue && lineup.Count > 0)
            {
                int currentIndex = lineup.IndexOf(CurrentBatterClientId.Value);
                if (currentIndex >= 0)
                {
                    for (int offset = 1; offset < lineup.Count; offset++)
                    {
                        ulong id = lineup[(currentIndex + offset) % lineup.Count];
                        if (!BaseRunnerTracker.IsLiveRunner(id))
                            return id;
                    }
                }
            }

            if (botBatterQueue.Count == 0) return null;

            for (int attempts = 0; attempts < botBatterQueue.Count; attempts++)
            {
                ulong id = botBatterQueue[(botBatterIndex + attempts) % botBatterQueue.Count];
                if (CurrentBatterClientId.HasValue && id == CurrentBatterClientId.Value) continue;
                if (!BaseRunnerTracker.IsLiveRunner(id))
                    return id;
            }

            return null;
        }

        public static bool TryGetBattingSpawnForPlayer(Player player, out Vector3 spawn)
        {
            spawn = Vector3.zero;
            if (player == null) return false;
            if (IsWarmupPhase()) return false;
            if (player.Team.Value != InningManager.BattingTeam) return false;

            var lineup = player.Team.Value == PlayerTeam.Blue ? lineupBlue : lineupRed;
            int index = player.Team.Value == PlayerTeam.Blue ? indexBlue : indexRed;

            int playerIndex = lineup.IndexOf(player.OwnerClientId);
            if (playerIndex < 0)
            {
                // If this bot was designated the batter, send to batter's box
                if (CurrentBatterClientId.HasValue && CurrentBatterClientId.Value == player.OwnerClientId)
                {
                    spawn = SpawnPointManager.BatterSpawn;
                    return true;
                }

                // Otherwise bench by claimed position
                var claimedPos = PositionManager.GetPositionForPlayer(player);
                if (claimedPos == BaseballPosition.None) return false;

                spawn = SpawnPointManager.GetBenchPosition(
                    player.Team.Value,
                    SpawnPointManager.GetBenchIndexForPosition(claimedPos));
                return spawn != Vector3.zero;
            }

            if (!CurrentBatterClientId.HasValue || CurrentBatterClientId.Value == player.OwnerClientId)
            {
                spawn = SpawnPointManager.BatterSpawn;
                return true;
            }

            for (int offset = 1; offset < lineup.Count; offset++)
            {
                int slot = (index + offset) % lineup.Count;
                if (lineup[slot] != player.OwnerClientId) continue;

                spawn = SpawnPointManager.GetBenchPosition(player.Team.Value, offset - 1);
                return spawn != Vector3.zero;
            }

            return false;
        }

        public static void AdvanceBatter(bool retireCurrentBatter = false)
        {
            if (!NetworkManager.Singleton.IsServer) return;

            var battingTeam = InningManager.BattingTeam;
            var lineup      = battingTeam == PlayerTeam.Blue ? lineupBlue : lineupRed;
            var pm          = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            // Retire current batter to bench on strikeout
            if (retireCurrentBatter && CurrentBatterClientId.HasValue)
            {
                var retired = pm.GetPlayerByClientId(CurrentBatterClientId.Value);
                if (retired != null)
                {
                    Vector3 bench;
                    if (lineup.Contains(CurrentBatterClientId.Value))
                        bench = SpawnPointManager.GetBenchPosition(battingTeam, System.Math.Max(0, lineup.Count - 2));
                    else
                    {
                        var rPos = PositionManager.GetPositionForPlayer(retired);
                        bench = SpawnPointManager.GetBenchPosition(battingTeam, SpawnPointManager.GetBenchIndexForPosition(rPos));
                    }
                    if (bench != Vector3.zero) TeleportToBench(retired, bench);
                }
            }

            ulong? nextId = FindNextEligibleBatter(battingTeam, lineup);
            if (!nextId.HasValue) return;

            var next = pm.GetPlayerByClientId(nextId.Value);
            if (next == null) return;

            CurrentBatterClientId = nextId;
            TeleportToBatterBox(next);
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: {next.Username.Value} up to bat");
            GameChat.Send($"[BATTER] {next.Username.Value} is up to bat");
        }

        private static ulong? FindNextEligibleBatter(PlayerTeam team, List<ulong> lineup)
        {
            int index = GetIndex(team);

            // 1. Try real players in order — skip any currently on base as runners
            for (int i = 1; i <= lineup.Count; i++)
            {
                int slot = (index + i) % lineup.Count;
                ulong id = lineup[slot];
                if (!BaseRunnerTracker.IsLiveRunner(id))
                {
                    SetIndex(team, slot);
                    return id;
                }
            }

            // 2. All real players are on base — cycle through bot queue
            if (botBatterQueue.Count == 0) return null;
            for (int attempts = 0; attempts < botBatterQueue.Count; attempts++)
            {
                ulong botId = botBatterQueue[botBatterIndex % botBatterQueue.Count];
                botBatterIndex++;
                if (!BaseRunnerTracker.IsLiveRunner(botId))
                    return botId;
            }

            return null;
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private static readonly Vector3 PitcherMound = new Vector3(-13.576f, 1.289f, 13.581f);

        private static Quaternion BatterBoxRotation()
        {
            Vector3 dir = new Vector3(PitcherMound.x - SpawnPointManager.BatterSpawn.x, 0f,
                                      PitcherMound.z - SpawnPointManager.BatterSpawn.z).normalized;
            return Quaternion.LookRotation(dir);
        }

        private static void TeleportToBatterBox(Player player)
        {
            Vector3    pos = SpawnPointManager.BatterSpawn;
            Quaternion rot = BatterBoxRotation();

            if (player.PlayerBody != null)
            {
                PreparePlayerBodyForTeleport(player.PlayerBody);
                player.PlayerBody.Server_Teleport(pos, rot);
                LockPlayerBody(player.PlayerBody, keepStickFree: true); // body locked until pitch fires, stick stays playable
            }
            else
            {
                player.Server_RespawnCharacter(pos, rot, player.Role.Value);
            }
        }

        // Called when a pitch fires — unfreeze the batter so they can swing.
        public static void UnlockCurrentBatter()
        {
            if (!CurrentBatterClientId.HasValue) return;
            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            var batter = pm?.GetPlayerByClientId(CurrentBatterClientId.Value);
            if (batter?.PlayerBody != null)
            {
                if (DebugCommandHandler.IsFakeClientId(CurrentBatterClientId.Value))
                    LockPlayerBody(batter.PlayerBody, keepStickFree: true);
                else
                    UnlockPlayerBody(batter.PlayerBody);
            }
        }

        // Snap batter back to box and lock — used after foul, strike, or ball.
        public static void LockBatterInBox()
        {
            if (!CurrentBatterClientId.HasValue) return;
            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            var batter = pm?.GetPlayerByClientId(CurrentBatterClientId.Value);
            if (batter?.PlayerBody == null) return;
            PreparePlayerBodyForTeleport(batter.PlayerBody);
            batter.PlayerBody.Server_Teleport(SpawnPointManager.BatterSpawn, BatterBoxRotation());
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
            if (!NetworkManager.Singleton.IsServer) return;
            if (!pendingAdvance) return;
            if (GameStateManager.CurrentState != BaseballState.PrePitch) return;

            pendingAdvance = false;
            bool retire    = pendingRetire;
            pendingRetire  = false;
            AdvanceBatter(retire);
        }

        public static void SendPlayerToBench(Player player, Vector3 bench)
        {
            TeleportToBench(player, bench);
        }

        private static void TeleportToBench(Player player, Vector3 bench)
        {
            Quaternion rot = SpawnPointManager.GetSpawnRotation(bench);
            if (player.PlayerBody != null)
            {
                PreparePlayerBodyForTeleport(player.PlayerBody);
                player.PlayerBody.Server_Teleport(bench, rot);
                LockPlayerBody(player.PlayerBody, keepStickFree: false);
            }
            else
            {
                player.Server_RespawnCharacter(bench, rot, player.Role.Value);
            }
        }

        private static void Teleport(Player player, Vector3 pos)
        {
            if (player.PlayerBody != null)
            {
                PreparePlayerBodyForTeleport(player.PlayerBody);
                player.PlayerBody.Server_Teleport(pos, Quaternion.identity);
            }
            else
                player.Server_RespawnCharacter(pos, Quaternion.identity, player.Role.Value);
        }

        private static void PreparePlayerBodyForTeleport(PlayerBodyV2 body)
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

        private static void LockPlayerBody(PlayerBodyV2 body, bool keepStickFree)
        {
            if (body == null) return;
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

        private static void UnlockPlayerBody(PlayerBodyV2 body)
        {
            if (body == null) return;
            body.Rigidbody.isKinematic = false;
            body.Server_Unfreeze();

            Stick stick = body.Stick;
            if (stick?.Rigidbody != null)
            {
                stick.Rigidbody.isKinematic = false;
                stick.Server_Unfreeze();
            }
        }

        private static void Reset()
        {
            CurrentBatterClientId = null;
            indexBlue = 0;
            indexRed  = 0;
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
        }
    }
}

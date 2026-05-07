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
            PositionBattingTeam(battingTeam);
        }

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

            if (lineup.Count == 0) return;

            ulong? retiredClientId = retireCurrentBatter ? CurrentBatterClientId : null;

            if (battingTeam == PlayerTeam.Blue) indexBlue = (indexBlue + 1) % lineup.Count;
            else                                indexRed  = (indexRed  + 1) % lineup.Count;

            int index  = battingTeam == PlayerTeam.Blue ? indexBlue : indexRed;
            var pm     = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            var next = pm.GetPlayerByClientId(lineup[index]);
            if (next == null) return;

            if (retiredClientId.HasValue && lineup.Count > 1)
            {
                var retired = pm.GetPlayerByClientId(retiredClientId.Value);
                Vector3 bench = SpawnPointManager.GetBenchPosition(battingTeam, lineup.Count - 2);
                if (retired != null && bench != Vector3.zero)
                    TeleportToBench(retired, bench);
            }

            CurrentBatterClientId = lineup[index];
            TeleportToBatterBox(next);
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: {next.Username.Value} up to bat (index {index})");
            GameChat.Send($"[BATTER] {next.Username.Value} is up to bat");
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private static readonly Vector3 PitcherMound = new Vector3(-13.576f, 1.289f, 13.581f);

        private static void TeleportToBatterBox(Player player)
        {
            Vector3 pos = SpawnPointManager.BatterSpawn;
            Vector3 dir = new Vector3(PitcherMound.x - pos.x, 0f, PitcherMound.z - pos.z).normalized;
            Quaternion rot = Quaternion.LookRotation(dir);

            if (player.PlayerBody != null)
            {
                player.PlayerBody.Server_Teleport(pos, rot);
                player.PlayerBody.Rigidbody.isKinematic = false;
            }
            else
            {
                player.Server_RespawnCharacter(pos, rot, player.Role.Value);
            }
        }

        private static void TeleportToBench(Player player, Vector3 bench)
        {
            if (player.PlayerBody != null)
            {
                player.PlayerBody.Server_Teleport(bench, Quaternion.identity);
                player.PlayerBody.Rigidbody.isKinematic = true;
            }
            else
            {
                player.Server_RespawnCharacter(bench, Quaternion.identity, player.Role.Value);
            }
        }

        private static void Teleport(Player player, Vector3 pos)
        {
            if (player.PlayerBody != null)
                player.PlayerBody.Server_Teleport(pos, Quaternion.identity);
            else
                player.Server_RespawnCharacter(pos, Quaternion.identity, player.Role.Value);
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
        }
    }
}

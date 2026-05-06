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
                SetupHalfInning();
            else if (phase == GamePhase.Warmup)
                Reset();
        }

        private static void OnInningStateChanged()
        {
            if (!NetworkManager.Singleton.IsServer) return;
            // Half-inning changed — rebuild lineup for new batting team
            if (!InningManager.GameOver)
                SetupHalfInning();
        }

        // ── Core logic ───────────────────────────────────────────────────────

        private static void SetupHalfInning()
        {
            var battingTeam = InningManager.BattingTeam;
            BuildLineup(battingTeam);
            PositionBattingTeam(battingTeam);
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

            if (lineup.Count == 0)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: no real players on {battingTeam} — skipping");
                return;
            }

            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            for (int i = 0; i < lineup.Count; i++)
            {
                int slot   = (index + i) % lineup.Count;
                var player = pm.GetPlayerByClientId(lineup[slot]);
                if (player == null) continue;

                if (i == 0)
                {
                    CurrentBatterClientId = lineup[slot];
                    Teleport(player, SpawnPointManager.BatterSpawn);
                    Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: {player.Username.Value} up to bat");
                    GameChat.Send($"[BATTER] {player.Username.Value} is up to bat");
                }
                else
                {
                    Vector3 bench = SpawnPointManager.GetBenchPosition(battingTeam, i - 1);
                    if (bench != Vector3.zero)
                        Teleport(player, bench);
                }
            }
        }

        // ── Public API ───────────────────────────────────────────────────────

        public static Player GetCurrentBatter()
        {
            if (CurrentBatterClientId == null) return null;
            return NetworkBehaviourSingleton<PlayerManager>.Instance
                ?.GetPlayerByClientId(CurrentBatterClientId.Value);
        }

        public static void AdvanceBatter()
        {
            if (!NetworkManager.Singleton.IsServer) return;

            var battingTeam = InningManager.BattingTeam;
            var lineup      = battingTeam == PlayerTeam.Blue ? lineupBlue : lineupRed;

            if (lineup.Count == 0) return;

            if (battingTeam == PlayerTeam.Blue) indexBlue = (indexBlue + 1) % lineup.Count;
            else                                indexRed  = (indexRed  + 1) % lineup.Count;

            int index  = battingTeam == PlayerTeam.Blue ? indexBlue : indexRed;
            var pm     = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            var next = pm.GetPlayerByClientId(lineup[index]);
            if (next == null) return;

            CurrentBatterClientId = lineup[index];
            Teleport(next, SpawnPointManager.BatterSpawn);
            Debug.Log($"[{Plugin.MOD_NAME}] BatterManager: {next.Username.Value} up to bat (index {index})");
            GameChat.Send($"[BATTER] {next.Username.Value} is up to bat");
        }

        // ── Helpers ──────────────────────────────────────────────────────────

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
            lineupBlue.Clear();
            lineupRed.Clear();
        }
    }
}

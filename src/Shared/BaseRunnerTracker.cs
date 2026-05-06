using System.Collections.Generic;
using System.Linq;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-side base runner tracker.
    // Each frame, checks every player's position against the four base trigger spheres.
    // Tracks which bases each player has touched in order (Home→1B→2B→3B→Home).
    // A run scores when a runner who left home completes the circuit and re-touches home.
    public class BaseRunnerTracker : MonoBehaviour
    {
        // ── Base positions (from SpawnPointManager / BallManager) ────────────
        // Actual base bag positions (from spawn_points.json), not fielder spawn positions
        private static readonly Vector3 PosHome = new Vector3( -0.257f, 0.150f,  0.253f);
        private static readonly Vector3 Pos1B   = new Vector3( -0.665f, 0.150f, 26.530f);
        private static readonly Vector3 Pos2B   = new Vector3(-27.081f, 0.150f, 27.071f);
        private static readonly Vector3 Pos3B   = new Vector3(-26.526f, 0.150f,  0.674f);

        private static readonly Vector3[] Bases = { PosHome, Pos1B, Pos2B, Pos3B };
        private static readonly string[]  BaseNames = { "Home", "1B", "2B", "3B" };

        private const float BASE_RADIUS = 2.5f; // units — how close to count as touching

        // Per player: highest base index reached in correct sequence (0=Home/start, 1=1B, …)
        // Value = last base touched. Only advances when next base in sequence is touched.
        private static readonly Dictionary<ulong, int> runnerProgress
            = new Dictionary<ulong, int>();

        private static BaseRunnerTracker instance;
        private static bool initialized = false;

        private float checkTimer = 0f;
        private const float CHECK_INTERVAL = 0.1f; // 10 Hz is plenty

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballBaseRunnerTracker");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BaseRunnerTracker>();

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnGamePhaseChanged", OnPhaseChanged);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnGamePhaseChanged", OnPhaseChanged);
            }
            catch { }

            runnerProgress.Clear();

            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker shutdown");
        }

        private static void OnPhaseChanged(Dictionary<string, object> msg)
        {
            // Clear runners between half-innings
            var phase = (GamePhase)msg["newGamePhase"];
            if (phase == GamePhase.FaceOff || phase == GamePhase.Warmup)
                runnerProgress.Clear();
        }

        // ── Per-frame check ──────────────────────────────────────────────────

        private void Update()
        {
            if (!NetworkManager.Singleton.IsServer) return;

            checkTimer += Time.deltaTime;
            if (checkTimer < CHECK_INTERVAL) return;
            checkTimer = 0f;

            CheckRunners();
        }

        private static void CheckRunners()
        {
            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            var battingTeam = InningManager.BattingTeam;

            foreach (var player in pm.GetPlayers())
            {
                if (player == null || player.PlayerBody == null) continue;
                if (player.Team.Value != battingTeam) continue;

                ulong id = player.OwnerClientId;
                Vector3 pos = player.PlayerBody.transform.position;

                // Bots are frozen at fielding positions which happen to be at the bases —
                // auto-tracking them as runners causes false [BASE] messages.
                if (!runnerProgress.ContainsKey(id))
                {
                    if (DebugCommandHandler.IsFakeClientId(id)) continue;
                    runnerProgress[id] = 0;
                }

                int current = runnerProgress[id];
                int next    = (current + 1) % 4; // 0→1→2→3→0

                if (Vector3.Distance(pos, Bases[next]) <= BASE_RADIUS)
                {
                    runnerProgress[id] = next;

                    if (next == 0)
                    {
                        // Runner completed the circuit — RUN SCORES
                        Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: {player.Username.Value} scores!");
                        GameChat.Send($"[RUN] {player.Username.Value} scores!");
                        InningManager.Server_AddRun();
                        runnerProgress.Remove(id); // done with this runner
                    }
                    else
                    {
                        Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: {player.Username.Value} touched {BaseNames[next]}");
                        GameChat.Send($"[BASE] {player.Username.Value} on {BaseNames[next]}");
                    }
                }
            }
        }

        // ── Debug / public access ────────────────────────────────────────────

        public static string GetRunnerStatus()
        {
            if (runnerProgress.Count == 0) return "bases empty";
            return string.Join(", ", runnerProgress.Select(
                kv => $"id:{kv.Key}@{BaseNames[kv.Value]}"));
        }
    }
}

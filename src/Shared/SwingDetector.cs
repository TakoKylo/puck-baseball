using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-side swing detector. Monitors every active stick's angular velocity.
    // When the blade exceeds SWING_THRESHOLD rad/s, it counts as a swing.
    // Detected swings are broadcast to clients so the debug menu stays in sync.
    public class SwingDetector : MonoBehaviour
    {
        public const float SWING_THRESHOLD = 8f;   // rad/s angular velocity
        private const float HIT_RADIUS = 4.0f;      // units — blade-to-ball distance that counts as contact
        private const float SWING_COOLDOWN  = 0.4f; // seconds between swings per stick
        private const string MSG_SWING = "baseball:SwingEvent";

        // Horizontal direction from home plate toward pitcher's mound.
        // Only swings whose blade velocity has a positive component along this direction count.
        private static readonly Vector3 SwingDirection =
            Vector3.Normalize(new Vector3(-13.576f - (-0.257f), 0f, 13.581f - 0.253f));

        private static SwingDetector instance;
        private static bool initialized = false;

        // Per-stick: time of last detected swing
        private readonly Dictionary<Stick, float> cooldowns = new Dictionary<Stick, float>();

        // Public read-outs for the debug menu — updated on both server and clients
        public static int    TotalSwings { get; private set; } = 0;
        public static string LastSwing   { get; private set; } = "—";

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballSwingDetector");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<SwingDetector>();

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnStickSpawned", OnStickSpawned);
            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnStickDespawned", OnStickDespawned);
            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnLevelStarted", OnLevelStarted);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] SwingDetector initialized (threshold={SWING_THRESHOLD} rad/s)");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnStickSpawned", OnStickSpawned);
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnStickDespawned", OnStickDespawned);
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnLevelStarted", OnLevelStarted);
            }
            catch { }

            try
            {
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MSG_SWING);
            }
            catch { }

            TotalSwings = 0;
            LastSwing   = "—";

            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] SwingDetector shutdown");
        }

        // ── Level started — register client message handler ─────────────────

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
            if (NetworkManager.Singleton?.CustomMessagingManager == null) return;
            if (!NetworkManager.Singleton.IsServer)
            {
                NetworkManager.Singleton.CustomMessagingManager
                    .RegisterNamedMessageHandler(MSG_SWING, OnSwingMessageReceived);
            }
        }

        private static void OnSwingMessageReceived(ulong _, FastBufferReader reader)
        {
            reader.ReadValueSafe(out string playerName);
            reader.ReadValueSafe(out string teamName);
            reader.ReadValueSafe(out int total);

            TotalSwings = total;
            LastSwing   = $"{playerName} ({teamName})";
        }

        // ── Stick tracking ───────────────────────────────────────────────────

        private static void OnStickSpawned(System.Collections.Generic.Dictionary<string, object> msg)
        {
            if (!NetworkManager.Singleton.IsServer) return;
            if (instance == null) return;

            var stick = msg["stick"] as Stick;
            if (stick != null && !instance.cooldowns.ContainsKey(stick))
                instance.cooldowns[stick] = -999f;
        }

        private static void OnStickDespawned(System.Collections.Generic.Dictionary<string, object> msg)
        {
            if (instance == null) return;
            var stick = msg["stick"] as Stick;
            if (stick != null)
                instance.cooldowns.Remove(stick);
        }

        // ── Per-frame detection ──────────────────────────────────────────────

        private void FixedUpdate()
        {
            if (!NetworkManager.Singleton.IsServer) return;

            var sticks = cooldowns.Keys.ToArray();

            // ── Passive contact check ─────────────────────────────────────────
            // If the ball is within HIT_RADIUS of any stick while a pitch is live
            // and no swing was detected, the stick deflected the ball passively.
            if (StrikeZone.IsPitchActive && !FoulDetector.BallInPlay)
            {
                var ball = BallManager.CurrentBall;
                if (ball != null)
                {
                    var battingTeam = InningManager.BattingTeam;
                    foreach (var stick in sticks)
                    {
                        if (stick == null || stick.Player == null) continue;
                        if (stick.Player.Team.Value != battingTeam) continue;
                        // Only check the current batter's stick
                        if (BatterManager.CurrentBatterClientId.HasValue &&
                            stick.Player.OwnerClientId != BatterManager.CurrentBatterClientId.Value) continue;
                        float d = Vector3.Distance(stick.BladeHandlePosition, ball.transform.position);
                        if (d <= HIT_RADIUS)
                        {
                            string who = stick.Player.Username.Value.ToString();
                            Debug.Log($"[{Plugin.MOD_NAME}] SwingDetector: passive contact (dist={d:F2}) by {who}");
                            StrikeZone.OnHit(who);
                            break;
                        }
                    }
                }
            }

            // ── Swing detection ───────────────────────────────────────────────
            foreach (var stick in sticks)
            {
                if (stick == null || stick.Rigidbody == null || stick.Player == null)
                    continue;

                float angVel = stick.Rigidbody.angularVelocity.magnitude;
                float timeSinceLast = Time.time - cooldowns[stick];

                if (angVel < SWING_THRESHOLD || timeSinceLast < SWING_COOLDOWN)
                    continue;

                // Require the blade to be moving toward the mound, not on the backswing.
                var positioner = stick.StickPositioner;
                if (positioner != null)
                {
                    var vel = positioner.BladeTargetVelocity;
                    var horizontal = new Vector3(vel.x, 0f, vel.z);
                    if (Vector3.Dot(horizontal.normalized, SwingDirection) < 0.2f)
                        continue;
                }

                cooldowns[stick] = Time.time;
                RegisterSwing(stick, angVel);
            }
        }

        private static void RegisterSwing(Stick stick, float velocity)
        {
            string playerName = stick.Player?.Username.Value.ToString() ?? "unknown";
            PlayerTeam team   = stick.Player?.Team.Value ?? PlayerTeam.None;
            string teamName   = team.ToString();

            TotalSwings++;
            LastSwing = $"{playerName} ({teamName}) vel={velocity:F1}";
            Debug.Log($"[{Plugin.MOD_NAME}] SwingDetector: SWING — {LastSwing}");

            if (StrikeZone.IsPitchActive)
            {
                // Only the current batter's swing affects pitch outcome
                bool isBatter = !BatterManager.CurrentBatterClientId.HasValue ||
                                stick.Player.OwnerClientId == BatterManager.CurrentBatterClientId.Value;

                if (!isBatter)
                {
                    GameChat.Send($"[SWING] {playerName} ({teamName})");
                }
                else
                {
                    var ball = BallManager.CurrentBall;
                    float dist = ball != null
                        ? Vector3.Distance(stick.BladeHandlePosition, ball.transform.position)
                        : float.MaxValue;

                    Debug.Log($"[{Plugin.MOD_NAME}] SwingDetector: dist={dist:F2}");

                    if (dist <= HIT_RADIUS)
                        StrikeZone.OnHit(playerName);
                    else
                        StrikeZone.OnSwingAndMiss(playerName);
                }
            }
            else
            {
                GameChat.Send($"[SWING] {playerName} ({teamName})");
            }

            BroadcastSwing(playerName, teamName, TotalSwings);
        }

        private static void BroadcastSwing(string playerName, string teamName, int total)
        {
            var mgr = NetworkManager.Singleton?.CustomMessagingManager;
            if (mgr == null) return;

            foreach (ulong clientId in NetworkManager.Singleton.ConnectedClientsIds)
            {
                using var writer = new FastBufferWriter(128, Allocator.Temp);
                writer.WriteValueSafe(playerName);
                writer.WriteValueSafe(teamName);
                writer.WriteValueSafe(total);
                mgr.SendNamedMessage(MSG_SWING, clientId, writer);
            }
        }
    }
}

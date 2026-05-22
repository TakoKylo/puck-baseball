#if !CLIENT_BUILD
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

        // Expose active sticks so BallManager can do last-touch proximity checks
        public static IEnumerable<Stick> ActiveSticks =>
            instance != null ? (IEnumerable<Stick>)instance.cooldowns.Keys : Enumerable.Empty<Stick>();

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

            EventManager.AddEventListener(
                "Event_Everyone_OnStickSpawned", OnStickSpawned);
            EventManager.AddEventListener(
                "Event_Everyone_OnStickDespawned", OnStickDespawned);
            EventManager.AddEventListener(
                "Event_Everyone_OnLevelSpawned", OnLevelStarted);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] SwingDetector initialized (threshold={SWING_THRESHOLD} rad/s)");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnStickSpawned", OnStickSpawned);
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnStickDespawned", OnStickDespawned);
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnLevelSpawned", OnLevelStarted);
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
            if (NetworkManager.Singleton?.IsServer != true)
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
            if (NetworkManager.Singleton?.IsServer != true) return;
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
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!BatterManager.CurrentBatterClientId.HasValue) return;

            ulong batterId = BatterManager.CurrentBatterClientId.Value;
            if (BotIdentity.IsFakeClientId(batterId)) return;

            foreach (var stick in cooldowns.Keys.ToArray())
            {
                if (stick == null || stick.Rigidbody == null || stick.Player == null) continue;
                if (stick.Player.OwnerClientId != batterId) continue;

                float angVel = stick.Rigidbody.angularVelocity.magnitude;
                if (angVel < SWING_THRESHOLD) continue;
                if (Time.time - cooldowns[stick] < SWING_COOLDOWN) continue;

                var positioner = stick.StickPositioner;
                if (positioner != null)
                {
                    var horizontal = new Vector3(positioner.BladeTargetVelocity.x, 0f, positioner.BladeTargetVelocity.z);
                    if (Vector3.Dot(horizontal.normalized, SwingDirection) < 0.2f) continue;
                }

                cooldowns[stick] = Time.time;
                RegisterSwing(stick, angVel);
            }
        }

        private static void RegisterSwing(Stick stick, float velocity)
        {
            string playerName = stick.Player?.Username.Value.ToString() ?? "unknown";
            PlayerTeam team   = stick.Player?.Team ?? PlayerTeam.None;

            TotalSwings++;
            LastSwing = $"{playerName} ({team}) vel={velocity:F1}";
            Debug.Log($"[{Plugin.MOD_NAME}] SwingDetector: SWING — {LastSwing}");

            BaseballAudioManager.PlaySwingWooshForBatterAndOnDeck(velocity);

            if (!StrikeZone.IsPitchActive)
                return;

            // Ignore swings while the ball is still far from the plate — the pitch
            // keeps going, no strike is called, no respawn.
            if (!StrikeZone.IsBallInSwingWindow())
            {
                Debug.Log($"[{Plugin.MOD_NAME}] SwingDetector: ignored early swing (ball not yet in swing window)");
                return;
            }

            // Record the swing but defer the hit/miss decision. A real collision with
            // the batter's stick (reported via StrikeZone.NotifyBatterContact) upgrades
            // it to a hit; otherwise the pitch resolves into a swinging strike when
            // the ball passes the plate.
            StrikeZone.RecordSwing(playerName, velocity);
            BroadcastSwing(playerName, team.ToString(), TotalSwings);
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

#endif

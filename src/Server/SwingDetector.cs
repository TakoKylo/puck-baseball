#if !CLIENT_BUILD
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // The whoosh of the batter's bat: any fast move towards the field. While a pitch is on its way only a real
    // swing at it sounds (BattingServer), so that nobody hears a swing and then a ball called. Clients are told
    // for the debug menu.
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

            ModeEvents.Subscribe<StickSpawned>(OnStickSpawned);
            ModeEvents.Subscribe<StickDespawned>(OnStickDespawned);
            ModeEvents.Subscribe<LevelSpawned>(OnLevelStarted);

            // Players may be on the ice already when the mode starts.
            foreach (var stick in PlayerRegistry.GetSticks()) instance.Track(stick);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] SwingDetector initialized (threshold={SWING_THRESHOLD} rad/s)");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                ModeEvents.Unsubscribe<StickSpawned>(OnStickSpawned);
                ModeEvents.Unsubscribe<StickDespawned>(OnStickDespawned);
                ModeEvents.Unsubscribe<LevelSpawned>(OnLevelStarted);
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
                BaseballMode.Discard(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] SwingDetector shutdown");
        }

        // ── Level started — register client message handler ─────────────────

        private static void OnLevelStarted(LevelSpawned _)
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

        private static void OnStickSpawned(StickSpawned msg)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (instance == null) return;

            instance.Track(msg.Stick);
        }

        private static void OnStickDespawned(StickDespawned msg)
        {
            if (instance == null) return;
            if (msg.Stick != null)
                instance.cooldowns.Remove(msg.Stick);
        }

        private void Track(Stick stick)
        {
            if (stick != null && !cooldowns.ContainsKey(stick))
                cooldowns[stick] = -999f;
        }

        // ── Per-frame detection ──────────────────────────────────────────────

        private void FixedUpdate()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!BatterManager.CurrentBatterClientId.HasValue || StrikeZone.IsPitchActive) return;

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

        // Called by BattingServer for a swing at a pitch.
        public static void OnSwing(Player batter, float velocity)
        {
            if (instance == null || batter?.Stick == null) return;
            instance.cooldowns[batter.Stick] = Time.time;
            RegisterSwing(batter.Stick, velocity);
        }

        private static void RegisterSwing(Stick stick, float velocity)
        {
            string playerName = stick.Player?.Username ?? "unknown";
            PlayerTeam team   = stick.Player?.Team ?? PlayerTeam.None;

            TotalSwings++;
            LastSwing = $"{playerName} ({team}) vel={velocity:F1}";
            Debug.Log($"[{Plugin.MOD_NAME}] SwingDetector: SWING — {LastSwing}");

            BaseballAudioManager.PlaySwingWooshForBatterAndOnDeck(velocity);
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

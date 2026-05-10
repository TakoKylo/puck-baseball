using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-side strike zone detection.
    // Geometry mirrors the Unity scene object the user placed at home plate.
    // Detects when a pitched ball passes through the zone (strike) or misses it (ball).
    public static class StrikeZone
    {
        // Transform from Unity inspector
        private static readonly Vector3    Center     = new Vector3(-0.474f, 1.518f, 0.54f);
        private static readonly Quaternion InvRot     = Quaternion.Inverse(Quaternion.Euler(0f, -44.87f, 0f));
        private static readonly Vector3    HalfExtents = new Vector3(1.65f / 2f, 2.98f / 2f, 1f / 2f);

        // Pitch is live for this many seconds before auto-resolving
        private const float PITCH_TIMEOUT = 4f;

        private static bool  pitchActive    = false;
        private static bool  zoneWasCrossed = false;
        private static bool  wasInZone      = false;
        private static float pitchTimer     = 0f;

        // ── Public API ────────────────────────────────────────────────────────

        public static bool IsPitchActive => pitchActive;

        // Call when a pitch is fired. Resets state and starts the detection window.
        public static void OnPitchFired()
        {
            pitchActive    = true;
            zoneWasCrossed = false;
            wasInZone      = false;
            pitchTimer     = 0f;
            GameStateManager.TransitionTo(BaseballState.Pitching);
            BotAIManager.OnPitchFired();
            BatterManager.UnlockCurrentBatter();
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: pitch window opened");
        }

        // Call from server Update each frame while a pitch may be live.
        public static void Tick(float dt)
        {
            if (!pitchActive) return;
            if (!NetworkManager.Singleton.IsServer) return;

            pitchTimer += dt;

            var ball = BallManager.CurrentBall;
            if (ball != null)
            {
                // ── Strike zone crossing ─────────────────────────────────────────
                bool inZone = Contains(ball.transform.position);
                if (inZone && !wasInZone)
                {
                    zoneWasCrossed = true;
                    Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: ball entered zone");
                }
                wasInZone = inZone;
            }

            // Resolve when ball passes home plate (Z drops below threshold) or timeout
            bool pastPlate = ball == null || ball.transform.position.z < Center.z - 1.5f;
            if (pastPlate || pitchTimer >= PITCH_TIMEOUT)
                Resolve();
        }

        // ── Geometry ──────────────────────────────────────────────────────────

        public static bool Contains(Vector3 world)
        {
            Vector3 local = InvRot * (world - Center);
            return Mathf.Abs(local.x) <= HalfExtents.x
                && Mathf.Abs(local.y) <= HalfExtents.y
                && Mathf.Abs(local.z) <= HalfExtents.z;
        }

        // ── Resolution ────────────────────────────────────────────────────────

        public static void OnHit(string playerName = "", float swingVelocity = 0f)
        {
            if (!pitchActive) return;
            pitchActive = false;
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: HIT (vel={swingVelocity:F1})");
            BaseballAudioManager.PlayContactSound(swingVelocity);
            AtBatManager.OnHit(playerName);
        }

        public static void OnSwingAndMiss(string playerName = "")
        {
            if (!pitchActive) return;
            pitchActive = false;
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: STRIKE (swinging)");
            AtBatManager.OnStrike(swinging: true, playerName: playerName);
        }

        private static void Resolve()
        {
            pitchActive = false;

            if (zoneWasCrossed)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: STRIKE (looking)");
                AtBatManager.OnStrike(swinging: false);
            }
            else
            {
                Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: BALL");
                AtBatManager.OnBall();
            }
        }
    }
}

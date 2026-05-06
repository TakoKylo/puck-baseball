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

        // Horizontal velocity direction change beyond this dot product = deflection by stick.
        // cos(30°) ≈ 0.87 — a natural gravity arc barely changes horizontal direction,
        // but a stick deflection rotates the ball 30°+ in XZ immediately.
        private const float DEFLECT_DOT_THRESHOLD = 0.87f;
        private const float MIN_DEFLECT_SPEED     = 2f;    // ignore when ball is nearly still
        private const float MIN_DEFLECT_DIST      = 2f;    // ignore deflections right at mound

        private static readonly Vector3 PitcherSpawn = new Vector3(-13.576f, 1.289f, 13.581f);

        private static bool    pitchActive      = false;
        private static bool    zoneWasCrossed   = false;
        private static bool    wasInZone        = false;
        private static float   pitchTimer       = 0f;
        private static Vector3 prevBallVelH     = Vector3.zero; // horizontal velocity last frame

        // ── Public API ────────────────────────────────────────────────────────

        public static bool IsPitchActive => pitchActive;

        // Call when a pitch is fired. Resets state and starts the detection window.
        public static void OnPitchFired()
        {
            pitchActive    = true;
            zoneWasCrossed = false;
            wasInZone      = false;
            pitchTimer     = 0f;
            prevBallVelH   = Vector3.zero;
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
                // ── Deflection detection (stick contact without swing) ────────────
                // If the ball's horizontal direction changes sharply the stick touched it
                // without the swing detector firing. Hand off to FoulDetector.
                if (!FoulDetector.BallInPlay)
                {
                    var rb = ball.GetComponent<Rigidbody>();
                    if (rb != null)
                    {
                        Vector3 velH = new Vector3(rb.linearVelocity.x, 0f, rb.linearVelocity.z);
                        float   dist = Vector3.Distance(ball.transform.position, PitcherSpawn);

                        if (prevBallVelH.magnitude >= MIN_DEFLECT_SPEED
                            && velH.magnitude     >= MIN_DEFLECT_SPEED
                            && dist               >= MIN_DEFLECT_DIST)
                        {
                            float dot = Vector3.Dot(prevBallVelH.normalized, velH.normalized);
                            if (dot < DEFLECT_DOT_THRESHOLD)
                            {
                                Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: deflection detected (dot={dot:F2}) — handing to FoulDetector");
                                pitchActive  = false;
                                prevBallVelH = Vector3.zero;
                                FoulDetector.StartBallInPlay();
                                return;
                            }
                        }
                        prevBallVelH = velH;
                    }
                }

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

        public static void OnHit(string playerName = "")
        {
            if (!pitchActive) return;
            pitchActive = false;
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: HIT");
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

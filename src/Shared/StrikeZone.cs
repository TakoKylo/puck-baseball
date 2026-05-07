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

        // Horizontal direction change beyond this dot product = deflection by stick.
        // cos(30°) ≈ 0.87 — gravity arc barely changes XZ direction; a stick deflects 30°+.
        private const float DEFLECT_DOT_THRESHOLD = 0.87f;
        private const float MIN_DEFLECT_DIST      = 2f;    // ignore deflections right at mound
        private const float MAX_DEFLECT_HOME_DIST = 6f;    // passive deflections only near the batter

        private static readonly Vector3 PitcherSpawn = new Vector3(-13.576f, 1.289f, 13.581f);
        private static readonly Vector3 HomePlate = new Vector3(-0.257f, 0f, 0.253f);

        private static bool    pitchActive      = false;
        private static bool    zoneWasCrossed   = false;
        private static bool    wasInZone        = false;
        private static float   pitchTimer       = 0f;
        private static Vector3 prevBallPos      = Vector3.zero; // ball position last frame
        private static Vector3 prevDispH        = Vector3.zero; // horizontal displacement last frame

        // ── Public API ────────────────────────────────────────────────────────

        public static bool IsPitchActive => pitchActive;

        // Call when a pitch is fired. Resets state and starts the detection window.
        public static void OnPitchFired()
        {
            pitchActive    = true;
            zoneWasCrossed = false;
            wasInZone      = false;
            pitchTimer     = 0f;
            prevBallPos    = Vector3.zero;
            prevDispH      = Vector3.zero;
            GameStateManager.TransitionTo(BaseballState.Pitching);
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
                // Track horizontal displacement between frames. A sharp direction change
                // means the stick deflected the ball without a swing being detected.
                // Uses position delta — no Rigidbody access needed.
                if (!zoneWasCrossed && !FoulDetector.BallInPlay && prevBallPos != Vector3.zero)
                {
                    Vector3 pos   = ball.transform.position;
                    Vector3 dispH = new Vector3(pos.x - prevBallPos.x, 0f, pos.z - prevBallPos.z);
                    float   dist  = Vector3.Distance(pos, PitcherSpawn);
                    float   homeDist = Vector3.Distance(
                        new Vector3(pos.x, 0f, pos.z),
                        new Vector3(HomePlate.x, 0f, HomePlate.z));

                    if (dist >= MIN_DEFLECT_DIST
                        && homeDist <= MAX_DEFLECT_HOME_DIST
                        && prevDispH.sqrMagnitude > 0.00001f
                        && dispH.sqrMagnitude    > 0.00001f)
                    {
                        float dot = Vector3.Dot(prevDispH.normalized, dispH.normalized);
                        if (dot < DEFLECT_DOT_THRESHOLD)
                        {
                            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: deflection detected (dot={dot:F2}) — handing to FoulDetector");
                            pitchActive = false;
                            prevBallPos = Vector3.zero;
                            prevDispH   = Vector3.zero;
                            FoulDetector.StartBallInPlay();
                            return;
                        }
                    }
                    prevDispH = dispH;
                }
                prevBallPos = ball.transform.position;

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

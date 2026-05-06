using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-side foul ball detector.
    // After contact is made (AtBatManager.OnHit), monitors the ball until it lands.
    // Cross-product test against the 1B and 3B foul lines determines fair vs foul.
    public static class FoulDetector
    {
        // ── Field geometry ────────────────────────────────────────────────────
        private static readonly Vector3 HomePlate = new Vector3(-0.257f, 0f, 0.253f);

        // Foul lines are axis-aligned from home plate:
        //   Left foul line  → pure -X direction  (Z = home.z)
        //   Right foul line → pure +Z direction  (X = home.x)
        // Fair territory: X < home.x  AND  Z > home.z

        // ── Tuning ────────────────────────────────────────────────────────────
        private const float GROUND_THRESHOLD = 0.8f;  // y ≤ this → treat as landed
        private const float MIN_TRAVEL_DIST  = 3f;    // must leave home plate area first
        private const float FAIR_TIMEOUT     = 10f;   // seconds in air → assume fair (HR arc)

        // ── State ─────────────────────────────────────────────────────────────
        public static bool BallInPlay { get; private set; } = false;

        private static string currentBatter = "";
        private static float  timer         = 0f;

        // ── Public API ────────────────────────────────────────────────────────

        // Called by AtBatManager.OnHit when contact is confirmed.
        public static void StartBallInPlay(string playerName = "")
        {
            BallInPlay    = true;
            currentBatter = playerName;
            timer         = 0f;
            Debug.Log($"[{Plugin.MOD_NAME}] FoulDetector: ball in play — watching for landing");
        }

        // Called by BallManager.Update() every frame (server only).
        public static void Tick(float dt)
        {
            if (!BallInPlay) return;
            if (!NetworkManager.Singleton.IsServer) return;

            timer += dt;

            var ball = BallManager.CurrentBall;
            if (ball == null)
            {
                // Ball disappeared before landing — clean up without resolving
                BallInPlay = false;
                return;
            }

            Vector3 pos  = ball.transform.position;
            float   dist = Vector3.Distance(new Vector3(pos.x, 0f, pos.z),
                                            new Vector3(HomePlate.x, 0f, HomePlate.z));

            if (timer >= FAIR_TIMEOUT)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] FoulDetector: timeout → fair");
                Resolve(fair: true);
                return;
            }

            // Wait until ball has left home plate and is near the ground
            if (pos.y > GROUND_THRESHOLD || dist < MIN_TRAVEL_DIST) return;

            bool isFoul = IsFoulTerritory(pos);
            Debug.Log($"[{Plugin.MOD_NAME}] FoulDetector: landed at {pos} dist={dist:F1} → {(isFoul ? "FOUL" : "FAIR")}");
            Resolve(fair: !isFoul);
        }

        // Called by BallManager.Server_RespawnBall() to cancel detection on forced respawn.
        public static void ClearBallInPlay()
        {
            BallInPlay = false;
        }

        // Returns true if worldPos is in foul territory.
        // Foul: X >= home.x (right of left foul line) OR Z <= home.z (behind right foul line)
        public static bool IsFoulTerritory(Vector3 worldPos)
        {
            return worldPos.x >= HomePlate.x || worldPos.z <= HomePlate.z;
        }

        // ── Internal ──────────────────────────────────────────────────────────

        private static void Resolve(bool fair)
        {
            BallInPlay = false; // set before calling out — ClearBallInPlay becomes a no-op

            if (fair)
            {
                AtBatManager.OnFairHit(currentBatter);
            }
            else
            {
                AtBatManager.OnFoulBall(currentBatter);
                BallManager.Server_RespawnBall();
            }
        }
    }
}

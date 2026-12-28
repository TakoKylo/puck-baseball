#if !CLIENT_BUILD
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

        // ── Tuning ────────────────────────────────────────────────────────────
        private const float GROUND_THRESHOLD    = 0.8f;  // y ≤ this → treat as landed
        private const float MIN_TRAVEL_DIST     = 3f;    // must leave home plate area first
        private const float BUNT_SECONDS        = 1f;    // ... unless it hasn't by then
        private const float FAIR_TIMEOUT        = 10f;   // seconds in air → assume fair (HR arc)
        private const float FOUL_RESOLVE_DELAY  = 2f;    // seconds after foul lands → respawn

        // ── State ─────────────────────────────────────────────────────────────
        public static bool BallInPlay { get; private set; } = false;

        // A foul has landed and the ball is not back yet
        public static bool FoulDead => foulResolveWaiting;

        private static string currentBatter      = "";
        private static float  timer              = 0f;
        private static bool   foulResolveWaiting = false;
        private static float  foulResolveTimer   = 0f;

        // ── Public API ────────────────────────────────────────────────────────

        public static void StartBallInPlay(string playerName = "")
        {
            BallInPlay         = true;
            currentBatter      = playerName;
            timer              = 0f;
            foulResolveWaiting = false;
            foulResolveTimer   = 0f;
            Debug.Log($"[{Plugin.MOD_NAME}] FoulDetector: ball in play — watching for landing");
        }

        // Called by BallManager.Update() every frame (server only).
        public static void Tick(float dt)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            // Count down foul resolve delay (runs even after BallInPlay becomes false)
            if (foulResolveWaiting)
            {
                foulResolveTimer -= dt;
                if (foulResolveTimer <= 0f)
                {
                    foulResolveWaiting = false;
                    BatterManager.LockBatterInBox(); // snap batter back after delay
                    BallManager.Server_RespawnBall();
                }
                return;
            }

            if (!BallInPlay) return;

            timer += dt;

            var ball = BallManager.CurrentBall;
            if (ball == null)
            {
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

            // Wait until ball has left home plate area and dropped near the ground
            if (pos.y > GROUND_THRESHOLD || dist < MIN_TRAVEL_DIST && timer < BUNT_SECONDS) return;

            bool isFoul = IsFoulTerritory(pos);
            Debug.Log($"[{Plugin.MOD_NAME}] FoulDetector: landed at {pos} dist={dist:F1} → {(isFoul ? "FOUL" : "FAIR")}");
            Resolve(fair: !isFoul);
        }

        // A batted ball hit a zone wall before it came down.
        public static void OnZoneHit(ZoneType zone, Vector3 pos)
        {
            if (!BallInPlay) return;
            bool foul = zone == ZoneType.FoulOOB || IsFoulTerritory(pos);
            Debug.Log($"[{Plugin.MOD_NAME}] FoulDetector: left the field at {pos} → {(foul ? "FOUL" : "HOME RUN")}");
            if (foul)
            {
                Resolve(fair: false);
                return;
            }
            BallInPlay = false;
            BallAirCatchWatcher.ClearBattedBall();
            AtBatManager.OnHomeRun(currentBatter);
        }

        // Called by BallManager.Server_RespawnBall() to cancel detection on forced respawn.
        public static void ClearBallInPlay()
        {
            BallInPlay         = false;
            foulResolveWaiting = false;
            foulResolveTimer   = 0f;
            BallAirCatchWatcher.ClearBattedBall();
        }

        public static bool IsFoulTerritory(Vector3 worldPos)
        {
            return worldPos.x >= HomePlate.x || worldPos.z <= HomePlate.z;
        }

        // ── Internal ──────────────────────────────────────────────────────────

        private static void Resolve(bool fair)
        {
            BallInPlay = false;
            BallAirCatchWatcher.ClearBattedBall();

            if (fair)
            {
                AtBatManager.OnFairHit(currentBatter);
            }
            else
            {
                // Foul: sound + count update immediately, respawn after 2-second delay
                AtBatManager.OnFoulBall(currentBatter);
                foulResolveWaiting = true;
                foulResolveTimer   = FOUL_RESOLVE_DELAY;
                // BallManager.Server_RespawnBall() is called by Tick() after the delay
            }
        }
    }
}
#endif

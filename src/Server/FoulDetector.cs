#if !CLIENT_BUILD
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-side foul ball detector.
    // Follows a batted ball (AtBatManager.OnHit) until it comes down, and calls it fair or foul there.
    // The chalk belongs to the field: a ball that touches it is fair. One that comes down before the
    // bases is judged by where it rolls past them, or stops. A ball that somebody touches first is
    // judged by where that was.
    public static class FoulDetector
    {
        // ── Field geometry ────────────────────────────────────────────────────
        // The outer edges of the chalk run from (0, 0), the point of the plate: along z to first base,
        // and along -x to third.
        private static readonly Vector3 HomePlate = new Vector3(-0.257f, 0f, 0.253f);
        private const float TO_THE_BASES = 26.5f;

        // ── Tuning ────────────────────────────────────────────────────────────
        private const float GROUND_THRESHOLD    = 0.8f;  // y ≤ this → treat as landed
        private const float MIN_TRAVEL_DIST     = 3f;    // must leave home plate area first
        private const float BUNT_SECONDS        = 1f;    // ... unless it hasn't by then
        private const float FAIR_TIMEOUT        = 10f;   // seconds in air → assume fair (HR arc)
        private const float FOUL_RESOLVE_DELAY  = 2f;    // seconds after foul lands → respawn
        private const float TOUCHED_ANGLE       = 5f;    // degrees off its way; the ground doesn't turn a ball

        // ── State ─────────────────────────────────────────────────────────────
        public static bool BallInPlay { get; private set; } = false;

        // A foul has landed and the ball is not back yet
        public static bool FoulDead => foulResolveWaiting;

        // Still in the air, but it will come down foul unless a fielder gets to it.
        public static bool GoingFoul => BallInPlay && goingFoul;

        private static bool   goingFoul          = false;
        private static Vector3 way;                        // along the ground, as it left the bat
        private static bool   touchedFoul        = false;
        private static float  timer              = 0f;
        private static bool   foulResolveWaiting = false;
        private static float  foulResolveTimer   = 0f;

        // ── Public API ────────────────────────────────────────────────────────

        // Called when the ball has left the bat.
        public static void StartBallInPlay()
        {
            BallInPlay         = true;
            timer              = 0f;
            foulResolveWaiting = false;
            foulResolveTimer   = 0f;
            touchedFoul        = false;
            var ball = BallManager.CurrentBall;
            way = ball != null ? AlongGround(ball.Rigidbody.linearVelocity) : Vector3.zero;
            goingFoul = ball != null && ComesDownFoul(ball.Rigidbody.position, ball.Rigidbody.linearVelocity, ball.Rigidbody.linearDamping);
            Debug.Log($"[{Plugin.MOD_NAME}] FoulDetector: ball in play — watching for landing{(goingFoul ? ", going foul" : "")}");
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

            if (timer >= FAIR_TIMEOUT)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] FoulDetector: timeout → fair");
                Resolve(fair: true);
                return;
            }

            Vector3 pos = ball.transform.position, velocity = ball.Rigidbody.linearVelocity;
            if (!touchedFoul && Vector3.Angle(AlongGround(velocity), way) > TOUCHED_ANGLE)
            {
                touchedFoul = IsFoulTerritory(pos);
                Debug.Log($"[{Plugin.MOD_NAME}] FoulDetector: touched at {pos} → {(touchedFoul ? "foul unless it is caught" : "FAIR")}");
                if (!touchedFoul)
                {
                    Resolve(fair: true);
                    return;
                }
            }
            if (!HasLanded(pos, timer)) return;

            bool isFoul = touchedFoul || IsFoulTerritory(WhereItCounts(pos, velocity, ball.Rigidbody.linearDamping));
            Debug.Log($"[{Plugin.MOD_NAME}] FoulDetector: landed at {pos} dist={FromHome(pos):F1} → {(isFoul ? "FOUL" : "FAIR")}");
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
            AtBatManager.OnHomeRun();
        }

        // A fielder holds the ball on their stick, and didn't catch it in the air. So it doesn't go anywhere else.
        public static void OnHeld(Vector3 at)
        {
            if (!BallInPlay) return;
            bool foul = touchedFoul || IsFoulTerritory(at);
            Debug.Log($"[{Plugin.MOD_NAME}] FoulDetector: held at {at} → {(foul ? "FOUL" : "FAIR")}");
            Resolve(fair: !foul);
        }

        // Called by BallManager.Server_RespawnBall() to cancel detection on forced respawn.
        public static void ClearBallInPlay()
        {
            BallInPlay         = false;
            foulResolveWaiting = false;
            foulResolveTimer   = 0f;
            BallAirCatchWatcher.ClearBattedBall();
        }

        // For the middle of the ball
        public static bool IsFoulTerritory(Vector3 ball) => ball.x > BallBody.Radius || ball.z < -BallBody.Radius;

        // ── Internal ──────────────────────────────────────────────────────────

        private static float FromHome(Vector3 at) => new Vector2(at.x - HomePlate.x, at.z - HomePlate.z).magnitude;

        private static Vector3 AlongGround(Vector3 velocity) => new Vector3(velocity.x, 0f, velocity.z);

        // Down on the ground, and away from the plate unless it stays there
        private static bool HasLanded(Vector3 at, float seconds) =>
            at.y <= GROUND_THRESHOLD && (FromHome(at) >= MIN_TRAVEL_DIST || seconds >= BUNT_SECONDS);

        // For a ball that is almost down: where it touches the ground, or further on if that is before the
        // bases. On the ground it only slows down, and keeps its direction.
        private static Vector3 WhereItCounts(Vector3 at, Vector3 velocity, float damping)
        {
            Vector3 along = AlongGround(velocity);
            if (velocity.y < 0f)
            {
                float height = Mathf.Max(0f, at.y - BallBody.Radius), pull = -Physics.gravity.y;
                at += along * ((velocity.y + Mathf.Sqrt(velocity.y * velocity.y + 2f * pull * height)) / pull);
            }
            float go = 1f / Mathf.Max(damping, 0.01f); // seconds at this speed until it stops
            if (along.z > 0f) go = Mathf.Min(go, Mathf.Max(0f, TO_THE_BASES - at.z) / along.z);
            if (along.x < 0f) go = Mathf.Min(go, Mathf.Max(0f, TO_THE_BASES + at.x) / -along.x);
            return at + along * go;
        }

        // Step by step, as the physics engine does it: the pull, the damping, the move.
        private static bool ComesDownFoul(Vector3 at, Vector3 velocity, float damping)
        {
            float step = Time.fixedDeltaTime;
            for (float seconds = 0f; seconds < FAIR_TIMEOUT; seconds += step)
            {
                velocity = (velocity + Physics.gravity * step) * (1f - damping * step);
                at += velocity * step;
                if (at.y < BallBody.Radius)
                {
                    at.y = BallBody.Radius;
                    velocity.y = 0f;
                }
                if (HasLanded(at, seconds)) return IsFoulTerritory(WhereItCounts(at, velocity, damping));
            }
            return false;
        }

        private static void Resolve(bool fair)
        {
            BallInPlay = false;
            BallAirCatchWatcher.ClearBattedBall();

            if (fair)
            {
                AtBatManager.OnFairHit();
            }
            else
            {
                // Foul: sound + count update immediately, respawn after 2-second delay
                AtBatManager.OnFoulBall();
                foulResolveWaiting = true;
                foulResolveTimer   = FOUL_RESOLVE_DELAY;
                // BallManager.Server_RespawnBall() is called by Tick() after the delay
            }
        }
    }
}
#endif

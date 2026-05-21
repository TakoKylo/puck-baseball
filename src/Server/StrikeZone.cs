#if !CLIENT_BUILD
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
        private static bool  hasPreviousBallPos = false;
        private static float pitchTimer     = 0f;
        private static Vector3 previousBallPos = Vector3.zero;

        // ── Public API ────────────────────────────────────────────────────────

        public static bool IsPitchActive => pitchActive;

        // Call when a pitch is fired. Resets state and starts the detection window.
        public static void OnPitchFired(float pitchSpeedOverride = -1f)
        {
            if (BallManager.IsWarmupPhase())
            {
                Reset();
                Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: ignored pitch fire during warmup");
                return;
            }

            if (pitchActive)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] StrikeZone: OnPitchFired called while already active; ignoring");
                return;
            }

            pitchActive    = true;
            zoneWasCrossed = false;
            wasInZone      = false;
            hasPreviousBallPos = false;
            pitchTimer     = 0f;
            var ball = BallManager.CurrentBall;
            if (ball != null)
            {
                previousBallPos = ball.transform.position;
                hasPreviousBallPos = true;
            }
            BallAudioCollisionWatcher.BeginPitch(ball);
            float pitchSpeed = pitchSpeedOverride >= 0f
                ? pitchSpeedOverride
                : (ball?.Rigidbody != null ? ball.Rigidbody.linearVelocity.magnitude : 0f);
            BaseballAudioManager.PlayPitchForEveryone(pitchSpeed);
            GameStateManager.TransitionTo(BaseballState.Pitching);
            BotAIManager.OnPitchFired();
            // Snap a wandering batter back to the box so the strike/ball call always
            // judges a pitch with a real batter at the plate.
            BatterManager.LockBatterInBox();
            BatterManager.UnlockCurrentBatter();
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: pitch window opened");
        }

        // Call from server Update each frame while a pitch may be live.
        public static void Tick(float dt)
        {
            if (BallManager.IsWarmupPhase())
            {
                Reset();
                return;
            }

            if (!pitchActive) return;
            if (!NetworkManager.Singleton.IsServer) return;

            pitchTimer += dt;

            var ball = BallManager.CurrentBall;
            if (ball != null)
            {
                // ── Strike zone crossing ─────────────────────────────────────────
                Vector3 currentBallPos = ball.transform.position;
                bool inZone = Contains(currentBallPos);
                bool sweptZone = hasPreviousBallPos && SegmentIntersects(previousBallPos, currentBallPos);
                if ((inZone || sweptZone) && !wasInZone)
                {
                    zoneWasCrossed = true;
                    Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: ball entered zone{(sweptZone && !inZone ? " (swept)" : "")}");
                }
                wasInZone = inZone;
                previousBallPos = currentBallPos;
                hasPreviousBallPos = true;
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

        private static bool SegmentIntersects(Vector3 startWorld, Vector3 endWorld)
        {
            Vector3 start = InvRot * (startWorld - Center);
            Vector3 end = InvRot * (endWorld - Center);
            Vector3 delta = end - start;

            float tMin = 0f;
            float tMax = 1f;
            return Slab(start.x, delta.x, HalfExtents.x, ref tMin, ref tMax)
                && Slab(start.y, delta.y, HalfExtents.y, ref tMin, ref tMax)
                && Slab(start.z, delta.z, HalfExtents.z, ref tMin, ref tMax);
        }

        private static bool Slab(float start, float delta, float halfExtent, ref float tMin, ref float tMax)
        {
            if (Mathf.Abs(delta) < 0.0001f)
                return Mathf.Abs(start) <= halfExtent;

            float inv = 1f / delta;
            float t1 = (-halfExtent - start) * inv;
            float t2 = ( halfExtent - start) * inv;
            if (t1 > t2)
            {
                float temp = t1;
                t1 = t2;
                t2 = temp;
            }

            tMin = Mathf.Max(tMin, t1);
            tMax = Mathf.Min(tMax, t2);
            return tMin <= tMax;
        }

        // ── Resolution ────────────────────────────────────────────────────────

        public static void OnHit(string playerName = "", float swingVelocity = 0f)
        {
            OnHitInternal(playerName, swingVelocity, Vector3.zero, hasKnownExitVelocity: false);
        }

        public static void OnHitWithExitVelocity(string playerName, float swingVelocity, Vector3 exitVelocity)
        {
            OnHitInternal(playerName, swingVelocity, exitVelocity, hasKnownExitVelocity: true);
        }

        private static void OnHitInternal(string playerName, float swingVelocity, Vector3 exitVelocity, bool hasKnownExitVelocity)
        {
            if (!pitchActive) return;
            pitchActive = false;
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: HIT (vel={swingVelocity:F1})");
            BallManager.RegisterBatterHit();
            BotAIManager.OnBattedBallHit();
            if (hasKnownExitVelocity)
                BallAudioCollisionWatcher.MarkBatterHitImmediate(BallManager.CurrentBall, swingVelocity, exitVelocity);
            else
                BallAudioCollisionWatcher.MarkBatterHit(BallManager.CurrentBall, swingVelocity);
            AtBatManager.OnHit(playerName);
        }

        public static void OnSwingAndMiss(string playerName = "")
        {
            if (!pitchActive) return;
            pitchActive = false;
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: STRIKE (swinging)");
            AtBatManager.OnStrike(swinging: true, playerName: playerName);
        }

        public static void Reset()
        {
            pitchActive = false;
            zoneWasCrossed = false;
            wasInZone = false;
            hasPreviousBallPos = false;
            pitchTimer = 0f;
            previousBallPos = Vector3.zero;
        }

        private static void Resolve()
        {
            if (!pitchActive) return;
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
#endif

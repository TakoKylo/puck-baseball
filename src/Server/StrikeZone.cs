#if !CLIENT_BUILD
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-side strike zone detection (the zone itself is StrikeZoneShape).
    // Detects when a pitched ball passes through the zone (strike) or misses it (ball).
    public static class StrikeZone
    {
        // The middle of the ball may be this far outside.
        private const float EDGE = BallBody.Radius * 0.5f;
        private static readonly Vector3 Reach = StrikeZoneShape.Half + new Vector3(EDGE, EDGE, 0f);
        // A pitch that has been this low has touched the ground, and is a ball wherever it bounces to.
        private const float BOUNCED_HEIGHT = BallBody.Radius + 0.05f;

        // Pitch is live for this many seconds before auto-resolving
        private const float PITCH_TIMEOUT = 4f;

        // Swing-window: ball must be within this distance of the plate before a
        // swing can count as a strike. Earlier swings are ignored (pitch keeps going).
        private const float SWING_WINDOW_DISTANCE = 6f;

        private static bool  pitchActive    = false;
        private static bool  zoneWasCrossed = false;
        private static bool  wasInZone      = false;
        private static bool  bounced        = false;
        private static bool  crossedPlate   = false;
        private static bool  hasPreviousBallPos = false;
        private static float pitchTimer     = 0f;
        private static Vector3 previousBallPos = Vector3.zero;

        // Pending-swing state. A swing is recorded here when the batter swings inside
        // the swing window, but the hit/miss decision is deferred until either a real
        // collision is reported (NotifyBatterContact) or the pitch resolves (ball past
        // plate or timeout). This avoids guessing hit vs miss from blade distance.
        private static bool   hasPendingSwing      = false;
        private static string pendingSwingPlayer   = "";
        private static float  pendingSwingVelocity = 0f;

        // ── Public API ────────────────────────────────────────────────────────

        public static bool IsPitchActive => pitchActive;

        // True once the live pitch's ball is close enough to the plate that a
        // swing could plausibly make contact. Returns false during the wind-up
        // and early flight, so very early swings can be ignored.
        public static bool IsBallInSwingWindow()
        {
            var ball = BallManager.CurrentBall;
            if (ball == null) return false;
            return Vector3.Distance(ball.transform.position, StrikeZoneShape.Center) <= SWING_WINDOW_DISTANCE;
        }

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
            bounced        = false;
            crossedPlate   = false;
            hasPreviousBallPos = false;
            pitchTimer     = 0f;
            ClearPendingSwing();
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
            BaseRunnerTracker.OnPitch();
            SpawnPointManager.RememberFieldersAtPitch();
            BotAIManager.OnPitchFired(pitchSpeed);
            PitchingServer.OnPitchFired(pitchSpeed);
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
            if (NetworkManager.Singleton?.IsServer != true) return;

            pitchTimer += dt;

            var ball = BallManager.CurrentBall;
            if (ball != null)
            {
                // ── Strike zone crossing ─────────────────────────────────────────
                Vector3 currentBallPos = ball.transform.position;
                bounced |= currentBallPos.y < BOUNCED_HEIGHT;
                bool inZone = Contains(currentBallPos);
                bool sweptZone = hasPreviousBallPos && SegmentIntersects(previousBallPos, currentBallPos);
                if ((inZone || sweptZone) && !wasInZone && !bounced)
                {
                    zoneWasCrossed = true;
                    Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: ball entered zone{(sweptZone && !inZone ? " (swept)" : "")}");
                }
                wasInZone = inZone;
                if (hasPreviousBallPos && !crossedPlate) TellCrossing(previousBallPos, currentBallPos);
                previousBallPos = currentBallPos;
                hasPreviousBallPos = true;
            }

            // Resolve when ball passes home plate (Z drops below threshold) or timeout
            bool pastPlate = ball == null || ball.transform.position.z < StrikeZoneShape.Center.z - 1.5f;
            if (pastPlate || pitchTimer >= PITCH_TIMEOUT)
                Resolve();
        }

        // Where it came past the plate, for the clients to show.
        private static void TellCrossing(Vector3 from, Vector3 to)
        {
            Vector3 start = StrikeZoneShape.ToLocal(from);
            Vector3 end = StrikeZoneShape.ToLocal(to);
            if (start.z <= 0f || end.z > 0f) return;
            crossedPlate = true;
            Vector3 at = Vector3.Lerp(start, end, start.z / (start.z - end.z));
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: past the plate at {at.x / StrikeZoneShape.Half.x:F2} across {at.y / StrikeZoneShape.Half.y:F2} up");
            PitchingServer.OnPitchCrossed(at);
        }

        // ── Geometry ──────────────────────────────────────────────────────────

        public static bool Contains(Vector3 world)
        {
            Vector3 local = StrikeZoneShape.ToLocal(world);
            return Mathf.Abs(local.x) <= Reach.x
                && Mathf.Abs(local.y) <= Reach.y
                && Mathf.Abs(local.z) <= Reach.z;
        }

        private static bool SegmentIntersects(Vector3 startWorld, Vector3 endWorld)
        {
            Vector3 start = StrikeZoneShape.ToLocal(startWorld);
            Vector3 end = StrikeZoneShape.ToLocal(endWorld);
            Vector3 delta = end - start;

            float tMin = 0f;
            float tMax = 1f;
            return Slab(start.x, delta.x, Reach.x, ref tMin, ref tMax)
                && Slab(start.y, delta.y, Reach.y, ref tMin, ref tMax)
                && Slab(start.z, delta.z, Reach.z, ref tMin, ref tMax);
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
            ClearPendingSwing();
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
            ClearPendingSwing();
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: STRIKE (swinging)");
            AtBatManager.OnStrike(swinging: true, playerName: playerName);
        }

        // Called by SwingDetector when a swing fires inside the swing window. The
        // hit/miss decision is deferred — NotifyBatterContact upgrades it to a hit
        // if the batter's stick actually collides with the ball; otherwise Resolve
        // calls it a swinging strike when the pitch passes.
        public static void RecordSwing(string playerName, float swingVelocity)
        {
            if (!pitchActive) return;
            hasPendingSwing      = true;
            pendingSwingPlayer   = playerName ?? "";
            pendingSwingVelocity = swingVelocity;
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: swing recorded by {pendingSwingPlayer} (vel={swingVelocity:F1}) — waiting for contact or pass");
        }

        // Called by BallAudioCollisionWatcher when the current batter's stick
        // collides with the ball during a live pitch. Upgrades a pending swing
        // into a hit; ignored if no swing was recorded.
        public static void NotifyBatterContact()
        {
            if (!pitchActive) return;
            if (!hasPendingSwing) return;

            string player = pendingSwingPlayer;
            float velocity = pendingSwingVelocity;
            OnHitInternal(player, velocity, Vector3.zero, hasKnownExitVelocity: false);
        }

        private static void ClearPendingSwing()
        {
            hasPendingSwing      = false;
            pendingSwingPlayer   = "";
            pendingSwingVelocity = 0f;
        }

        public static void Reset()
        {
            pitchActive = false;
            zoneWasCrossed = false;
            wasInZone = false;
            bounced = false;
            crossedPlate = false;
            hasPreviousBallPos = false;
            pitchTimer = 0f;
            previousBallPos = Vector3.zero;
            ClearPendingSwing();
        }

        private static void Resolve()
        {
            if (!pitchActive) return;
            pitchActive = false;

            // Pending swing without a registered contact = swinging strike.
            if (hasPendingSwing)
            {
                string player = pendingSwingPlayer;
                ClearPendingSwing();
                Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: STRIKE (swinging — pitch passed without contact)");
                AtBatManager.OnStrike(swinging: true, playerName: player);
                return;
            }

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

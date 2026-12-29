#if !CLIENT_BUILD
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Calls the pitch. Three things decide, and nothing else:
    //   - the bat met the ball: a hit
    //   - the batter swung and missed: a strike
    //   - otherwise where the ball came past the middle of the zone (StrikeZoneShape), which is the mark
    //     that players see. In the air and at least a quarter of it inside the frame is a strike.
    public static class StrikeZone
    {
        // The middle of the ball may be this far outside.
        private const float EDGE = BallBody.Radius * 0.5f;
        // A pitch that has been this low has touched the ground, and is a ball wherever it bounces to.
        private const float BOUNCED_HEIGHT = BallBody.Radius + 0.05f;

        // A ball that has stopped, or bounced back off something, isn't coming any more.
        private const float SLOWEST = 5f;           // m/s towards the plate; the slowest pitch still has 12 there
        private const float STOPPED_SECONDS = 0.15f;
        private const float PITCH_TIMEOUT = 3f;
        // Behind the batter nobody can hit the ball any more, but they can still swing at it: too late.
        private const float LATE_SWING = 0.2f;      // seconds
        private const float SWING_TIME = 0.25f;     // seconds more to see how a swing ends that has begun by then

        private static bool  pitchActive;
        private static float pitchTimer;
        private static float stoppedTimer;
        private static float pastTimer;             // since the ball went past the batter
        private static bool  bounced;
        private static bool  crossedPlate;
        private static bool  inZone;
        private static bool  hasPreviousBallPos;
        private static Vector3 previousBallPos;     // in the zone's space

        private static bool   swung;
        private static string swinger = "";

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

            Reset();
            pitchActive = true;
            var ball = BallManager.CurrentBall;
            BallAudioCollisionWatcher.BeginPitch(ball);
            float pitchSpeed = pitchSpeedOverride >= 0f
                ? pitchSpeedOverride
                : (ball?.Rigidbody != null ? ball.Rigidbody.linearVelocity.magnitude : 0f);
            BaseballAudioManager.PlayPitchForEveryone(pitchSpeed);
            GameStateManager.TransitionTo(BaseballState.Pitching);
            BaseRunnerTracker.OnPitch();
            SpawnPointManager.RememberFieldersAtPitch();
            BatterManager.LockBatterInBox();
            BattingServer.OnPitchFired();
            BotAIManager.OnPitchFired(pitchSpeed);
            PitchingServer.OnPitchFired(pitchSpeed);
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: pitch window opened");
        }

        // Call from the server's FixedUpdate: at this speed the ball is far away by the next frame.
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
            if (ball == null || ball.Rigidbody == null)
            {
                // Taken away in the middle of the pitch, so there is nothing to call. BallManager brings a new one.
                Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: the ball is gone, no call");
                Reset();
                return;
            }

            Vector3 world = ball.Rigidbody.position;
            Vector3 at = StrikeZoneShape.ToLocal(world);
            if (hasPreviousBallPos)
            {
                if (!crossedPlate && previousBallPos.z > 0f && at.z <= 0f) Cross(Vector3.Lerp(previousBallPos, at, previousBallPos.z / (previousBallPos.z - at.z)));
                stoppedTimer = (previousBallPos.z - at.z) / dt < SLOWEST ? stoppedTimer + dt : 0f;
            }
            bounced |= world.y < BOUNCED_HEIGHT;
            previousBallPos = at;
            hasPreviousBallPos = true;

            // A late swing can still get a ball that is past the middle of the zone.
            if (BattingServer.MeetBall(world, dt)) return;
            if (BattingServer.IsPastBatter) pastTimer += dt;
            float patience = BattingServer.IsSwinging ? LATE_SWING + SWING_TIME : LATE_SWING;
            bool over = pastTimer > 0f ? swung || pastTimer >= patience : stoppedTimer >= STOPPED_SECONDS;
            if (over || pitchTimer >= PITCH_TIMEOUT) Resolve();
        }

        // at: from the middle of the zone. The clients show it too.
        private static void Cross(Vector3 at)
        {
            crossedPlate = true;
            inZone = !bounced && Mathf.Abs(at.x) <= StrikeZoneShape.Half.x + EDGE && Mathf.Abs(at.y) <= StrikeZoneShape.Half.y + EDGE;
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: past the plate at {at.x / StrikeZoneShape.Half.x:F2} across {at.y / StrikeZoneShape.Half.y:F2} up, {(inZone ? "in the zone" : bounced ? "after a bounce" : "outside")}");
            PitchingServer.OnPitchCrossed(at);
        }

        // ── Resolution ────────────────────────────────────────────────────────

        public static void OnHitWithExitVelocity(string playerName, float swingVelocity, Vector3 exitVelocity)
        {
            if (!pitchActive) return;
            pitchActive = false;
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: HIT (vel={swingVelocity:F1})");
            BattingServer.OnHit();
            BallManager.RegisterBatterHit();
            BotAIManager.OnBattedBallHit();
            BallAudioCollisionWatcher.MarkBatterHit(BallManager.CurrentBall, exitVelocity);
            AtBatManager.OnHit(playerName);
        }

        // The batter swung at this pitch. It is a strike if the ball gets past them, wherever it was.
        public static void RecordSwing(string playerName, float swingVelocity)
        {
            if (!pitchActive || swung) return;
            swung = true;
            swinger = playerName ?? "";
            Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: swing recorded by {swinger} (vel={swingVelocity:F1})");
        }

        public static void Reset()
        {
            pitchActive = false;
            pitchTimer = 0f;
            stoppedTimer = 0f;
            pastTimer = 0f;
            bounced = false;
            crossedPlate = false;
            inZone = false;
            hasPreviousBallPos = false;
            swung = false;
            swinger = "";
        }

        private static void Resolve()
        {
            pitchActive = false;
            if (swung)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] StrikeZone: STRIKE (swinging)");
                AtBatManager.OnStrike(swinging: true, playerName: swinger);
            }
            else if (inZone)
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

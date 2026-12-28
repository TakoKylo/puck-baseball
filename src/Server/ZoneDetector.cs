#if !CLIENT_BUILD
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // ZoneType lives in Shared/ZoneType.cs so the stadium loader can tag
    // zones during scene setup without depending on this server-only file.

    // MonoBehaviour attached to the user-built zone meshes (HomerunZone / OOBZone).
    // The meshes are solid (non-trigger) walls on the Goal Net layer; the puck physically
    // collides with them and OnCollisionEnter fires here.
    public class ZoneDetector : MonoBehaviour
    {
        public ZoneType Zone;

        private const float MIN_BALL_SPEED     = 2f;
        private const float FENCE_HEIGHT       = 3f;

        // Module-wide cooldown — after any zone fires, suppress all detectors briefly
        // so the post-respawn ball can't immediately re-trigger.
        private static float globalCooldown = 0f;

        public static void Tick(float dt)
        {
            if (globalCooldown > 0f) globalCooldown -= dt;
        }

        public static void Reset()
        {
            globalCooldown = 0f;
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;
            if (globalCooldown > 0f) return;

            var other = collision.collider;
            if (other == null) return;

            var puck = other.GetComponent<Puck>() ?? other.GetComponentInParent<Puck>();
            if (puck == null || puck != BallManager.CurrentBall) return;

            // Not the puck's own speed: the game has already slowed it down for hitting a net.
            float speed = collision.relativeVelocity.magnitude;
            if (speed < MIN_BALL_SPEED || BallManager.IsWarmupPhase()) return;

            Vector3 pos = puck.transform.position;
            Debug.Log($"[{Plugin.MOD_NAME}] ZoneDetector: {Zone} HIT at {pos} speed={speed:F1}");
            globalCooldown = 1f;

            // Straight off the bat: a home run or a foul
            if (FoulDetector.BallInPlay)
            {
                FoulDetector.OnZoneHit(Zone, pos);
                return;
            }

            if (GameStateManager.CurrentState == BaseballState.InPlay)
            {
                // Bounced over the fence. Anything else just comes back off the wall.
                if (Zone == ZoneType.HomeRun && pos.y > FENCE_HEIGHT && BallManager.PuckLastTouchedByTeam != InningManager.FieldingTeam)
                {
                    GameChat.Send("[GROUND RULE DOUBLE] The ball bounced over the fence. Everyone gets two bases.", GameChat.Gold);
                    BaseRunnerTracker.AwardBases(2, "ground rule double");
                }
                return;
            }

            // Knocked away between pitches
            if (GameStateManager.CurrentState == BaseballState.PrePitch && !FoulDetector.FoulDead)
                BallManager.Server_RespawnBall();
        }
    }
}

#endif

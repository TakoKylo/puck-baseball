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
        private const float AIRBORNE_THRESHOLD = 0.8f;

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

            if (puck.Rigidbody.linearVelocity.magnitude < MIN_BALL_SPEED) return;

            Vector3 pos = puck.transform.position;
            Debug.Log($"[{Plugin.MOD_NAME}] ZoneDetector: {Zone} HIT at {pos} speed={puck.Rigidbody.linearVelocity.magnitude:F1}");

            globalCooldown = 3f;

            switch (Zone)
            {
                case ZoneType.HomeRun:
                    if (pos.y >= AIRBORNE_THRESHOLD)
                    {
                        GameChat.Send("[HOME RUN!] Ball cleared the fence!");
                        BaseballResultSplash.Broadcast(BaseballResultSplashType.HomeRun);
                    }
                    else
                    {
                        GameChat.Send("[Ground Rule Double] Ball bounced over the fence.");
                        BaseballResultSplash.Broadcast(BaseballResultSplashType.Double);
                    }
                    BallManager.Server_RespawnBall();
                    break;

                case ZoneType.FoulOOB:
                    GameChat.Send("[FOUL OOB] Ball out of bounds — respawning.");
                    BaseballResultSplash.Broadcast(BaseballResultSplashType.Foul);
                    BallManager.Server_RespawnBall();
                    break;
            }
        }
    }
}

#endif

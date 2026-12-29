#if !CLIENT_BUILD
using System;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Attached to the active baseball puck. Handles pitch/catch/contact SFX that need
    // immediate collision timing instead of queued announcer playback.
    public class BallAudioCollisionWatcher : MonoBehaviour
    {
        private Puck puck;
        private bool pitchAudioLive;
        private float pitchAudioGraceTimer;
        private bool catcherCatchLive;
        private float catcherCatchTimer;

        private const float CATCHER_CATCH_WINDOW = 4f;
        private const float PITCH_AUDIO_COLLISION_GRACE = 0.12f;

        public static void Attach(Puck puck) => WatcherOf(puck);

        private static BallAudioCollisionWatcher WatcherOf(Puck puck)
        {
            if (puck == null) return null;
            var watcher = puck.GetComponent<BallAudioCollisionWatcher>();
            if (watcher == null)
                watcher = puck.gameObject.AddComponent<BallAudioCollisionWatcher>();
            watcher.puck = puck;
            return watcher;
        }

        public static void BeginPitch(Puck puck)
        {
            var watcher = WatcherOf(puck);
            if (watcher == null) return;

            watcher.pitchAudioLive = true;
            watcher.pitchAudioGraceTimer = PITCH_AUDIO_COLLISION_GRACE;
            watcher.catcherCatchLive = true;
            watcher.catcherCatchTimer = CATCHER_CATCH_WINDOW;
        }

        public static void MarkBatterHit(Puck puck, Vector3 exitVelocity)
        {
            var watcher = WatcherOf(puck);
            if (watcher == null) return;

            watcher.catcherCatchLive = false;
            watcher.StopPitchAudio();
            BaseballAudioManager.PlayBattedBallContactForBatterAndOnDeck(exitVelocity);
        }

        private void StopPitchAudio()
        {
            if (!pitchAudioLive) return;
            pitchAudioLive = false;
            BaseballAudioManager.StopPitchForEveryone();
        }

        private void Awake()
        {
            puck = GetComponent<Puck>();
        }

        private void FixedUpdate()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            if (catcherCatchLive)
            {
                catcherCatchTimer -= Time.fixedDeltaTime;
                if (catcherCatchTimer <= 0f)
                    catcherCatchLive = false;
            }

            if (pitchAudioGraceTimer > 0f)
                pitchAudioGraceTimer -= Time.fixedDeltaTime;
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (pitchAudioGraceTimer <= 0f) StopPitchAudio();

            Stick stick = GetOtherStick(collision);
            if (catcherCatchLive && IsCatcherCollision(collision, stick))
            {
                catcherCatchLive = false;
                BaseballAudioManager.PlayCatcherCatchForEveryone();
            }

            // Not a pitch that has been called already and only flies on to the catcher
            if (puck == null || puck != BallManager.CurrentBall) return;
            PitchingServer.OnBallTouched();
            BallManager.RegisterTouch(GetOtherPlayer(collision, stick), stick);
        }

        // Someone who has the ball at their stick throws it without a new contact.
        private void OnCollisionExit(Collision collision)
        {
            if (NetworkManager.Singleton?.IsServer != true || puck == null || puck != BallManager.CurrentBall) return;
            Stick stick = GetOtherStick(collision);
            if (stick != null) BallManager.RegisterTouch(stick.Player, stick);
        }

        private static Stick GetOtherStick(Collision collision)
        {
            return collision.collider?.GetComponentInParent<Stick>()
                ?? collision.gameObject?.GetComponentInParent<Stick>();
        }

        private static Player GetOtherPlayer(Collision collision, Stick stick)
        {
            if (stick?.Player != null) return stick.Player;

            var body = collision.collider?.GetComponentInParent<PlayerBody>()
                ?? collision.gameObject?.GetComponentInParent<PlayerBody>();
            return body?.Player;
        }

        private static bool IsCatcherCollision(Collision collision, Stick stick)
        {
            Player player = GetOtherPlayer(collision, stick);
            if (player == null) return false;
            if (player.Team != InningManager.FieldingTeam) return false;

            if (PositionManager.GetPositionForPlayer(player) == BaseballPosition.Catcher)
                return true;

            if (player.Role == PlayerRole.Goalie)
                return true;

            string username = player.Username;
            return username.IndexOf("Catcher", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}

#endif

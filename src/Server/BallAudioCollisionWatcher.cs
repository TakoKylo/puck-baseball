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
        private bool pitchCollisionPending;
        private float pitchAudioGraceTimer;
        private bool catcherCatchLive;
        private bool catcherCatchPlayed;
        private bool batterStickTouched;
        private bool battedSoundArmed;
        private bool battedSoundPlayed;
        private float battedSoundTimer;
        private float hitSwingVelocity;
        private Vector3 velocityAtHit;
        private Vector3 bestBattedContactVelocity;
        private Vector3 bestBattedFlyVelocity;
        private float catcherCatchTimer;

        private const float CATCHER_CATCH_WINDOW = 4f;
        private const float PITCH_AUDIO_COLLISION_GRACE = 0.12f;
        private const float BATTED_SOUND_SAMPLE_WINDOW = 0.18f;
        private const float MIN_BATTED_DIRECTION_DOT = 0.45f;
        private const float MIN_BATTED_HORIZONTAL_SPEED = 10f;
        private const float MIN_BATTED_FLY_SPEED = 18f;
        private const float MIN_BATTED_FLY_ANGLE = -8f;
        private static readonly Vector3 BattedBallForward =
            new Vector3(-50.080f - (-0.257f), 0f, 50.080f - 0.253f).normalized;

        public static void Attach(Puck puck)
        {
            if (puck == null) return;
            var watcher = puck.GetComponent<BallAudioCollisionWatcher>();
            if (watcher == null)
                watcher = puck.gameObject.AddComponent<BallAudioCollisionWatcher>();
            watcher.puck = puck;
        }

        public static void BeginPitch(Puck puck)
        {
            if (puck == null) return;
            Attach(puck);
            var watcher = puck.GetComponent<BallAudioCollisionWatcher>();
            if (watcher == null) return;

            watcher.pitchAudioLive = true;
            watcher.pitchCollisionPending = true;
            watcher.pitchAudioGraceTimer = PITCH_AUDIO_COLLISION_GRACE;
            watcher.catcherCatchLive = true;
            watcher.catcherCatchTimer = CATCHER_CATCH_WINDOW;
            watcher.catcherCatchPlayed = false;
            watcher.batterStickTouched = false;
            watcher.battedSoundArmed = false;
            watcher.battedSoundPlayed = false;
            watcher.battedSoundTimer = 0f;
            watcher.hitSwingVelocity = 0f;
            watcher.velocityAtHit = Vector3.zero;
            watcher.bestBattedContactVelocity = Vector3.zero;
            watcher.bestBattedFlyVelocity = Vector3.zero;
        }

        public static void MarkBatterHit(Puck puck, float swingVelocity)
        {
            if (puck == null) return;
            Attach(puck);
            var watcher = puck.GetComponent<BallAudioCollisionWatcher>();
            if (watcher == null) return;

            watcher.catcherCatchLive = false;
            watcher.batterStickTouched = true;
            watcher.battedSoundArmed = true;
            watcher.battedSoundPlayed = false;
            watcher.battedSoundTimer = BATTED_SOUND_SAMPLE_WINDOW;
            watcher.hitSwingVelocity = swingVelocity;
            watcher.velocityAtHit = watcher.puck?.Rigidbody != null
                ? watcher.puck.Rigidbody.linearVelocity
                : Vector3.zero;
            watcher.bestBattedContactVelocity = Vector3.zero;
            watcher.bestBattedFlyVelocity = Vector3.zero;
        }

        public static void MarkBatterHitImmediate(Puck puck, float swingVelocity, Vector3 exitVelocity)
        {
            if (puck == null) return;
            Attach(puck);
            var watcher = puck.GetComponent<BallAudioCollisionWatcher>();
            if (watcher == null) return;

            watcher.catcherCatchLive = false;
            watcher.batterStickTouched = true;
            watcher.battedSoundArmed = false;
            watcher.battedSoundPlayed = true;
            watcher.battedSoundTimer = 0f;
            watcher.hitSwingVelocity = swingVelocity;
            watcher.velocityAtHit = exitVelocity;
            watcher.bestBattedContactVelocity = exitVelocity;
            watcher.bestBattedFlyVelocity = exitVelocity;

            Debug.Log($"[{Plugin.MOD_NAME}] BallAudioCollisionWatcher: immediate batted sound exit={exitVelocity.magnitude:F1}");
            BaseballAudioManager.PlayBattedBallContactForBatterAndOnDeck(
                exitVelocity,
                exitVelocity,
                hasFlyVelocity: true);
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

            if (!battedSoundArmed || puck?.Rigidbody == null) return;

            SampleBattedVelocity(puck.Rigidbody.linearVelocity);
            if (bestBattedFlyVelocity != Vector3.zero)
            {
                PlayBattedContactSound();
                return;
            }

            battedSoundTimer -= Time.fixedDeltaTime;
            if (battedSoundTimer > 0f) return;

            PlayBattedContactSound();
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (puck == null || puck != BallManager.CurrentBall) return;
            PitchingServer.OnBallTouched();

            if (pitchAudioLive && pitchAudioGraceTimer <= 0f)
            {
                pitchAudioLive = false;
                BaseballAudioManager.StopPitchForEveryone();
            }

            Stick stick = GetOtherStick(collision);
            if (stick != null)
                BallManager.TryRegisterStickPlay(stick, "stick-collision");

            bool catcherCollision = IsCatcherCollision(collision, stick);

            if (pitchCollisionPending)
            {
                pitchCollisionPending = false;
            }

            if (IsCurrentBatterStick(stick))
            {
                batterStickTouched = true;
                pitchCollisionPending = false;
                catcherCatchLive = false;
                // Tell the strike zone the batter actually made contact, so a
                // pending swing resolves as a hit rather than a swinging strike.
                StrikeZone.NotifyBatterContact();
            }

            if (!catcherCatchPlayed && catcherCatchLive && catcherCollision)
            {
                catcherCatchPlayed = true;
                catcherCatchLive = false;
                BaseballAudioManager.PlayCatcherCatchForEveryone();
            }
        }

        private void OnCollisionExit(Collision collision)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (puck == null || puck != BallManager.CurrentBall) return;
            if (!battedSoundArmed || battedSoundPlayed || !batterStickTouched) return;

            Stick stick = GetOtherStick(collision);
            if (!IsCurrentBatterStick(stick)) return;

            SampleBattedVelocity(puck.Rigidbody.linearVelocity);
            if (bestBattedFlyVelocity != Vector3.zero)
                PlayBattedContactSound();
        }

        private void SampleBattedVelocity(Vector3 velocity)
        {
            if (!LooksLikePostContactVelocity(velocity)) return;

            if (velocity.sqrMagnitude > bestBattedContactVelocity.sqrMagnitude)
                bestBattedContactVelocity = velocity;

            if (velocity.magnitude < MIN_BATTED_FLY_SPEED) return;

            Vector3 horizontal = new Vector3(velocity.x, 0f, velocity.z);
            if (horizontal.magnitude < MIN_BATTED_HORIZONTAL_SPEED) return;
            if (Vector3.Dot(horizontal.normalized, BattedBallForward) < MIN_BATTED_DIRECTION_DOT) return;
            float angle = Mathf.Atan2(velocity.y, horizontal.magnitude) * Mathf.Rad2Deg;
            if (angle < MIN_BATTED_FLY_ANGLE) return;
            if (velocity.sqrMagnitude <= bestBattedFlyVelocity.sqrMagnitude) return;
            bestBattedFlyVelocity = velocity;
        }

        private bool LooksLikePostContactVelocity(Vector3 velocity)
        {
            if (velocity.sqrMagnitude < 0.25f) return false;
            if (velocityAtHit.sqrMagnitude < 0.25f) return true;

            float sameDirection = Vector3.Dot(velocity.normalized, velocityAtHit.normalized);
            float speed = velocity.magnitude;
            float hitSpeed = velocityAtHit.magnitude;
            return sameDirection < 0.85f || speed > hitSpeed * 1.15f;
        }

        private void PlayBattedContactSound()
        {
            if (battedSoundPlayed) return;

            battedSoundArmed = false;
            battedSoundPlayed = true;

            Vector3 contactVelocity = bestBattedContactVelocity != Vector3.zero
                ? bestBattedContactVelocity
                : Vector3.forward * Mathf.Max(0f, hitSwingVelocity * 1.5f);
            bool hasFlyVelocity = bestBattedFlyVelocity != Vector3.zero;
            Debug.Log($"[{Plugin.MOD_NAME}] BallAudioCollisionWatcher: batted sound contact={contactVelocity.magnitude:F1}, fly={(hasFlyVelocity ? bestBattedFlyVelocity.magnitude.ToString("F1") : "none")}");
            BaseballAudioManager.PlayBattedBallContactForBatterAndOnDeck(
                contactVelocity,
                bestBattedFlyVelocity,
                hasFlyVelocity);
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

        private static bool IsCurrentBatterStick(Stick stick)
        {
            return stick?.Player != null
                && BatterManager.CurrentBatterClientId.HasValue
                && stick.Player.OwnerClientId == BatterManager.CurrentBatterClientId.Value;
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

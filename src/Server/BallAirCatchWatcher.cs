#if !CLIENT_BUILD
using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-side airborne catches. Only a fly ball off the bat stays on a fielder's stick, until it
    // touches the field/stadium. Any other ball in the air bounces off a stick as in hockey: a throw, a
    // bounce, or one that somebody lifts to throw it.
    // The caught ball drops after a moment. Until then a person can throw it on with a swing (StickThrow).
    public class BallAirCatchWatcher : MonoBehaviour
    {
        private const float AIRBORNE_MIN_Y = 0.8f;
        private const float MIN_CATCH_SPEED = 3f;
        private const float HOLD_SECONDS = 1f;
        // While runners may go, people have some time to turn and throw. The swing they caught it with is no throw.
        private const float HOLD_TO_THROW = 2f, CATCH_SECONDS = 0.25f;
        private const float DROP_BEFORE_OUT_SECONDS = 0.25f;
        private const float THROW_CLEAR_SECONDS = 0.4f;

        private static bool battedAirCatchable;

        private Puck puck;
        private bool holding;
        private Coroutine holdCoroutine;
        private readonly StickThrow swing = new StickThrow();
        private Collider[] heldColliders;
        private bool[] heldColliderStates;

        public static void Attach(Puck puck)
        {
            if (puck == null) return;

            var watcher = puck.GetComponent<BallAirCatchWatcher>();
            if (watcher == null)
                watcher = puck.gameObject.AddComponent<BallAirCatchWatcher>();
            watcher.puck = puck;
        }

        public static void BeginBattedBall(Puck puck)
        {
            if (puck == null) return;

            Attach(puck);
            battedAirCatchable = true;
            Debug.Log($"[{Plugin.MOD_NAME}] BallAirCatchWatcher: batted air catch armed");
        }

        public static void ClearBattedBall()
        {
            battedAirCatchable = false;

            // Cancel any in-progress catch hold on the current ball so a hold begun
            // before the play was cancelled doesn't keep running and later fire
            // OnFlyOut for a play that no longer exists.
            var puck = BallManager.CurrentBall;
            if (puck != null)
                puck.GetComponent<BallAirCatchWatcher>()?.CancelHold();
        }

        // Stops the active hold coroutine (if any) and releases the puck physics
        // back to a normal, non-kinematic state.
        internal void CancelHold()
        {
            if (holdCoroutine != null)
            {
                StopCoroutine(holdCoroutine);
                holdCoroutine = null;
            }

            if (!holding) return;

            RestorePuckColliders();
            if (puck?.Rigidbody != null)
            {
                puck.Rigidbody.isKinematic = false;
                puck.Rigidbody.constraints = RigidbodyConstraints.None;
            }
            holding = false;
        }

        public static bool TryBotCatch(Stick stick, Puck targetPuck)
        {
            if (NetworkManager.Singleton?.IsServer != true) return false;
            if (stick?.Player == null || targetPuck == null) return false;
            if (targetPuck != BallManager.CurrentBall) return false;
            if (stick.Player.Team != InningManager.FieldingTeam) return false;
            if (!battedAirCatchable) return false;
            if (targetPuck.transform.position.y <= AIRBORNE_MIN_Y) return false;

            Attach(targetPuck);
            var watcher = targetPuck.GetComponent<BallAirCatchWatcher>();
            if (watcher == null || watcher.holding) return false;

            battedAirCatchable = false;
            BallManager.RegisterStickControl(stick, "bot-fly-catch");
            Debug.Log($"[{Plugin.MOD_NAME}] BallAirCatchWatcher: bot fly out by {stick.Player.Username}");
            bool outAfterHold = CallFlyOut(stick.Player.OwnerClientId);

            watcher.holdCoroutine = watcher.StartCoroutine(watcher.HoldAtStickThenDrop(
                stick,
                targetPuck.transform.position,
                outAfterHold));
            return true;
        }

        // For a moment after a throw the ball goes through the thrower, who would stop it otherwise.
        public static void PassThrower(Puck ball, Stick stick)
        {
            Attach(ball);
            var watcher = ball.GetComponent<BallAirCatchWatcher>();
            watcher.CancelHold();
            watcher.StartCoroutine(watcher.IgnoreThrower(stick));
        }

        private IEnumerator IgnoreThrower(Stick stick)
        {
            Collider[] own = GetComponentsInChildren<Collider>();
            var thrower = new List<Collider>(stick.GetComponentsInChildren<Collider>());
            if (stick.PlayerBody != null) thrower.AddRange(stick.PlayerBody.GetComponentsInChildren<Collider>());
            SetIgnored(own, thrower, true);
            yield return new WaitForSeconds(THROW_CLEAR_SECONDS);
            SetIgnored(own, thrower, false);
        }

        private static void SetIgnored(Collider[] own, List<Collider> others, bool ignored)
        {
            foreach (Collider a in own)
                foreach (Collider b in others)
                    if (a != null && b != null) Physics.IgnoreCollision(a, b, ignored);
        }

        // Runners on base may tag up as soon as the ball is caught, so the batter is out right away.
        // Returns true if nothing else can happen: the out is then called after the fielder has shown
        // the catch.
        private static bool CallFlyOut(ulong fielder)
        {
            FoulDetector.ClearBallInPlay();
            if (BaseRunnerTracker.HasRunners && InningManager.Outs + 1 < 3)
            {
                AtBatManager.OnFlyOut(fielder);
                return false;
            }
            GameStateManager.TransitionTo(BaseballState.PlayDead);
            return true;
        }

        private void Awake()
        {
            puck = GetComponent<Puck>();
        }

        private void OnDestroy()
        {
            if (holdCoroutine != null)
                StopCoroutine(holdCoroutine);
            RestorePuckColliders();
            holding = false;
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (holding || puck == null || puck != BallManager.CurrentBall) return;

            Stick stick = GetOtherStick(collision);
            if (stick != null)
            {
                TryCatchWithStick(stick, collision);
                return;
            }

            if (battedAirCatchable && IsEnvironmentCollision(collision))
            {
                battedAirCatchable = false;
                Debug.Log($"[{Plugin.MOD_NAME}] BallAirCatchWatcher: batted air catch cleared by environment contact");
            }
        }

        private void TryCatchWithStick(Stick stick, Collision collision)
        {
            if (!battedAirCatchable) return;
            if (stick?.Player == null) return;
            if (stick.Player.Team != InningManager.FieldingTeam) return;
            if (!IsAirborne()) return;
            if (!IsPuckComingIntoStick(collision)) return;

            Vector3 holdPosition = GetStickyHoldPosition(collision);
            battedAirCatchable = false;
            BallManager.RegisterStickControl(stick, "fly-catch");

            Debug.Log($"[{Plugin.MOD_NAME}] BallAirCatchWatcher: fly out by {stick.Player.Username}");
            bool outAfterHold = CallFlyOut(stick.Player.OwnerClientId);
            holdCoroutine = StartCoroutine(HoldAtStickThenDrop(
                stick,
                holdPosition,
                outAfterHold));
        }

        private IEnumerator HoldAtStickThenDrop(Stick stick, Vector3 holdPosition, bool outAfterHold)
        {
            ulong fielder = stick.Player.OwnerClientId;
            holding = true;

            Rigidbody rb = puck?.Rigidbody;
            if (rb == null)
            {
                holding = false;
                yield break;
            }

            Vector3 localHoldPosition = stick.transform.InverseTransformPoint(holdPosition);
            Quaternion heldRotation = puck.transform.rotation;

            DisablePuckCollidersForHold();
            rb.isKinematic = true;
            rb.constraints = RigidbodyConstraints.None;
            rb.linearVelocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;

            bool byPerson = !BotIdentity.IsFakeClientId(fielder);
            float holdSeconds = byPerson && !outAfterHold ? HOLD_TO_THROW : HOLD_SECONDS;
            bool thrown = false;
            swing.Reset();

            // Also over when the fielder leaves: the catch counts all the same.
            float timer = 0f;
            while (timer < holdSeconds && !thrown && IsThere(stick))
            {
                if (puck == null || puck != BallManager.CurrentBall)
                {
                    RestorePuckColliders();
                    rb.isKinematic = false;
                    rb.constraints = RigidbodyConstraints.None;
                    holding = false;
                    holdCoroutine = null;
                    yield break;
                }

                rb.MovePosition(BallManager.AboveGround(stick.transform.TransformPoint(localHoldPosition)));
                rb.MoveRotation(heldRotation);

                timer += Time.fixedDeltaTime;
                yield return new WaitForFixedUpdate();
                thrown = byPerson && IsThere(stick)
                    && swing.Step(stick.Player, rb.position, Facing(stick)) && timer >= CATCH_SECONDS;
            }

            RestorePuckColliders();
            rb.isKinematic = false;
            rb.constraints = RigidbodyConstraints.None;
            rb.angularVelocity = Vector3.zero;
            if (thrown)
            {
                rb.linearVelocity = stick.PlayerBody.Rigidbody.linearVelocity + Facing(stick) * swing.Throw;
                BallManager.RegisterStickControl(stick, "throw", thrown: true);
                StartCoroutine(IgnoreThrower(stick));
            }
            else
            {
                Vector3 releasePosition = stick != null
                    ? stick.transform.TransformPoint(localHoldPosition) + Vector3.down * 0.25f
                    : rb.position + Vector3.down * 0.25f;
                rb.position = BallManager.AboveGround(releasePosition);
                rb.linearVelocity = Vector3.down * 0.5f;
            }
            holding = false;
            holdCoroutine = null;

            if (!outAfterHold) yield break;

            yield return new WaitForSeconds(DROP_BEFORE_OUT_SECONDS);
            if (puck == null || puck != BallManager.CurrentBall) yield break;
            AtBatManager.OnFlyOut(fielder);
        }

        private static bool IsThere(Stick stick) => stick != null && stick.PlayerBody != null;

        private static Quaternion Facing(Stick stick) =>
            Quaternion.Euler(0f, stick.PlayerBody.transform.eulerAngles.y, 0f);

        private void DisablePuckCollidersForHold()
        {
            RestorePuckColliders();
            if (puck == null) return;

            heldColliders = puck.GetComponentsInChildren<Collider>();
            heldColliderStates = new bool[heldColliders.Length];
            for (int i = 0; i < heldColliders.Length; i++)
            {
                Collider col = heldColliders[i];
                if (col == null) continue;

                heldColliderStates[i] = col.enabled;
                col.enabled = false;
            }
        }

        private void RestorePuckColliders()
        {
            if (heldColliders == null || heldColliderStates == null)
                return;

            for (int i = 0; i < heldColliders.Length && i < heldColliderStates.Length; i++)
            {
                Collider col = heldColliders[i];
                if (col != null)
                    col.enabled = heldColliderStates[i];
            }

            heldColliders = null;
            heldColliderStates = null;
        }

        private bool IsAirborne()
        {
            if (puck == null) return false;
            return puck.transform.position.y > AIRBORNE_MIN_Y;
        }

        private bool IsPuckComingIntoStick(Collision collision)
        {
            Rigidbody rb = puck?.Rigidbody;
            if (rb == null) return false;

            Vector3 velocity = rb.linearVelocity;
            if (velocity.magnitude >= MIN_CATCH_SPEED)
            {
                Vector3 toContact = GetContactPoint(collision) - puck.transform.position;
                if (toContact.sqrMagnitude < 0.01f)
                    return true;
                if (Vector3.Dot(velocity.normalized, toContact.normalized) > 0.2f)
                    return true;
            }

            return collision.relativeVelocity.magnitude >= MIN_CATCH_SPEED;
        }

        private static Vector3 GetContactPoint(Collision collision)
        {
            return collision.contactCount > 0
                ? collision.GetContact(0).point
                : collision.transform.position;
        }

        private Vector3 GetStickyHoldPosition(Collision collision)
        {
            Vector3 contactPoint = GetContactPoint(collision);
            Vector3 fromContact = puck.transform.position - contactPoint;
            float separatedDistance = fromContact.magnitude;

            if (separatedDistance < 0.01f)
            {
                Vector3 velocity = puck.Rigidbody != null ? -puck.Rigidbody.linearVelocity : Vector3.up;
                fromContact = velocity.sqrMagnitude > 0.01f ? velocity.normalized : Vector3.up;
                separatedDistance = BallBody.Radius;
            }

            float targetDistance = Mathf.Min(separatedDistance, BallBody.Radius * 0.45f);
            targetDistance = Mathf.Max(0.03f, targetDistance);
            return contactPoint + fromContact.normalized * targetDistance;
        }

        private static Stick GetOtherStick(Collision collision)
        {
            return collision.collider?.GetComponentInParent<Stick>()
                ?? collision.gameObject?.GetComponentInParent<Stick>();
        }

        private static Player GetOtherPlayer(Collision collision)
        {
            var body = collision.collider?.GetComponentInParent<PlayerBody>()
                ?? collision.gameObject?.GetComponentInParent<PlayerBody>();
            return body?.Player;
        }

        private static bool IsEnvironmentCollision(Collision collision)
        {
            if (GetOtherPlayer(collision) != null) return false;
            return true;
        }
    }
}
#endif

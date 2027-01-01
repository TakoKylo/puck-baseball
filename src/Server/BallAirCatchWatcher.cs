#if !CLIENT_BUILD
using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // The ball on a fielder's stick. Whatever the stick gets hold of stays there for as long as its owner holds the
    // button (PitchInput). Letting go in a swing throws it on, and without one it just comes off (HeldThrow).
    // Without the button only a fly ball off the bat stays on a stick, until it touches the field/stadium. Any other
    // ball bounces off as in hockey: a throw, a bounce, or one that somebody lifts to throw it. The caught ball drops
    // after a moment, and until then a swing throws it on (StickThrow).
    public class BallAirCatchWatcher : MonoBehaviour
    {
        private const float AIRBORNE_MIN_Y = 0.8f;
        private const float MIN_CATCH_SPEED = 3f;
        private const float HOLD_SECONDS = 1f;
        // While runners may go, people have some time to turn and throw. The swing they caught it with is no throw.
        private const float HOLD_TO_THROW = 2f, CATCH_SECONDS = 0.25f;
        private const float DROP_BEFORE_OUT_SECONDS = 0.25f;
        private const float THROW_CLEAR_SECONDS = 0.4f;
        // With the button: how close the middle of the ball has to come to its place on the stick (metres), and how fast
        // it gets there from where the stick touched it
        private const float REACH = 0.55f, SLIDES = 8f;
        private const float A_TOSS = 4f, FASTEST_TOSS = 15f; // m/s without a swing. Slower than that, they only put it down

        // The person who has the ball on their stick in a play. Their client gives them their view back then.
        public static ulong Holder { get; private set; } = PitchProtocol.Nobody;

        private static bool battedAirCatchable;

        private Puck puck;
        private bool holding;
        private Coroutine holdCoroutine;
        private readonly HeldThrow hand = new HeldThrow();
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
            StopHolding();
        }

        private void StopHolding()
        {
            holding = false;
            holdCoroutine = null;
            Holder = PitchProtocol.Nobody;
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

            watcher.Catch(stick, targetPuck.transform.position);
            return true;
        }

        private void Catch(Stick stick, Vector3 holdPosition)
        {
            battedAirCatchable = false;
            BallManager.RegisterStickControl(stick, "fly-catch");
            Debug.Log($"[{Plugin.MOD_NAME}] BallAirCatchWatcher: fly out by {stick.Player.Username}");
            bool outAfterHold = CallFlyOut(stick.Player.OwnerClientId);
            holdCoroutine = StartCoroutine(HoldAtStick(stick, holdPosition, outAfterHold || IsBot(stick) ? HOLD_SECONDS : HOLD_TO_THROW, outAfterHold));
        }

        // ── With the button ──────────────────────────────────────────────────

        private void FixedUpdate()
        {
            if (NetworkManager.Singleton?.IsServer != true || !CanBeHeld()) return;
            foreach (ulong id in PitchingServer.WhoHoldsButton)
            {
                Player player = PuckPlayers.ByClientId(id);
                if (!MayHold(player) || DistanceTo(player.Stick) > REACH) continue;
                Hold(player.Stick);
                return;
            }
        }

        // During a play, and in the warmup to try it. A bot that has the ball keeps it: it throws in a moment.
        private bool CanBeHeld() => !holding && puck != null && puck == BallManager.CurrentBall && !puck.Rigidbody.isKinematic
            && (BallManager.IsWarmupPhase() || IsInPlay && !BotAIManager.HasBall);

        private static bool IsInPlay => BallManager.IsBallLive && (FoulDetector.BallInPlay || GameStateManager.CurrentState == BaseballState.InPlay);

        private static bool MayHold(Player player) => player?.Stick != null && player.PlayerBody != null
            && (player.Team == InningManager.FieldingTeam || BallManager.IsWarmupPhase());

        // The closest the ball comes to its place on this stick in this step: a hard throw moves half a metre in one.
        private float DistanceTo(Stick stick)
        {
            Vector3 place = PitchingServer.OnStick(stick, PitchingServer.BALL_ON_STICK, 0f);
            Vector3 from = puck.Rigidbody.position - place;
            Vector3 way = (puck.Rigidbody.linearVelocity - stick.Rigidbody.GetPointVelocity(place)) * Time.fixedDeltaTime;
            float closest = way.sqrMagnitude < 0.0001f ? 0f : Mathf.Clamp01(-Vector3.Dot(from, way) / way.sqrMagnitude);
            return (from + way * closest).magnitude;
        }

        private void Hold(Stick stick)
        {
            Vector3 at = puck.transform.position;
            if (battedAirCatchable && IsAirborne())
            {
                Catch(stick, at);
                return;
            }
            FoulDetector.OnHeld(at);
            if (!IsInPlay && !BallManager.IsWarmupPhase()) return; // it was foul

            BotAIManager.StopFielding();
            BallManager.RegisterStickControl(stick, "hold");
            BaseballAudioManager.PlayBallHeld(stick.Player.OwnerClientId);
            holdCoroutine = StartCoroutine(HoldAtStick(stick, at, 0f, false));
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
            if (holding) StopHolding();
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (holding || puck == null || puck != BallManager.CurrentBall) return;

            Stick stick = GetOtherStick(collision);
            if (stick != null)
            {
                if (MayHold(stick.Player) && PitchingServer.GripOf(stick.Player.OwnerClientId) == Grip.Held && CanBeHeld()) Hold(stick);
                else TryCatchWithStick(stick, collision);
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

            Catch(stick, GetStickyHoldPosition(collision));
        }

        // seconds: how long it stays there without the button
        private IEnumerator HoldAtStick(Stick stick, Vector3 holdPosition, float seconds, bool outAfterHold)
        {
            ulong fielder = stick.Player.OwnerClientId;
            holding = true;

            Rigidbody rb = puck?.Rigidbody;
            if (rb == null)
            {
                StopHolding();
                yield break;
            }

            Vector3 place = stick.transform.InverseTransformPoint(holdPosition);
            Quaternion heldRotation = puck.transform.rotation;

            DisablePuckCollidersForHold();
            rb.isKinematic = true;
            rb.constraints = RigidbodyConstraints.None;
            rb.linearVelocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;

            // A person can do something with it, unless the play is over.
            bool free = !IsBot(stick) && !outAfterHold;
            bool button = free && PitchingServer.GripOf(fielder) == Grip.Held;
            bool thrown = false, letGo = false;
            if (free) Holder = fielder;
            hand.Reset();

            // Also over when the fielder leaves: the catch counts all the same.
            float timer = 0f;
            while (IsThere(stick) && !thrown && !letGo && (button || timer < seconds))
            {
                if (puck == null || puck != BallManager.CurrentBall)
                {
                    RestorePuckColliders();
                    rb.isKinematic = false;
                    rb.constraints = RigidbodyConstraints.None;
                    StopHolding();
                    yield break;
                }

                if (button) place = Vector3.MoveTowards(place, PitchingServer.BALL_ON_STICK, SLIDES * Time.fixedDeltaTime);
                rb.MovePosition(PitchingServer.OnStick(stick, place, button ? Time.fixedDeltaTime : 0f));
                rb.MoveRotation(heldRotation);

                timer += Time.fixedDeltaTime;
                yield return new WaitForFixedUpdate();
                if (!free || !IsThere(stick)) continue;

                Grip grip = PitchingServer.GripOf(fielder);
                button |= grip == Grip.Held;
                HeldThrow.Ball now = hand.Step(grip, stick.Player, rb.position, Facing(stick));
                thrown = now == HeldThrow.Ball.Thrown || !button && hand.JustSwung && timer >= CATCH_SECONDS;
                if (now != HeldThrow.Ball.LetGo) continue;
                // A caught fly stays for its own time, unless they toss it.
                button = false;
                letGo = timer >= seconds || Tossed(stick) >= A_TOSS;
            }

            RestorePuckColliders();
            rb.isKinematic = false;
            rb.constraints = RigidbodyConstraints.None;
            rb.angularVelocity = Vector3.zero;
            if (thrown || letGo)
            {
                rb.linearVelocity = thrown ? stick.PlayerBody.Rigidbody.linearVelocity + Facing(stick) * hand.Swing.Throw : Vector3.ClampMagnitude(hand.Speed, FASTEST_TOSS);
                BallManager.RegisterStickControl(stick, thrown ? "throw" : "letting go", thrown: thrown || Tossed(stick) >= A_TOSS);
                StartCoroutine(IgnoreThrower(stick));
            }
            else
            {
                Vector3 releasePosition = stick != null
                    ? stick.transform.TransformPoint(place) + Vector3.down * 0.25f
                    : rb.position + Vector3.down * 0.25f;
                rb.position = BallManager.AboveGround(releasePosition);
                rb.linearVelocity = Vector3.down * 0.5f;
            }
            StopHolding();

            if (!outAfterHold) yield break;

            yield return new WaitForSeconds(DROP_BEFORE_OUT_SECONDS);
            if (puck == null || puck != BallManager.CurrentBall) yield break;
            AtBatManager.OnFlyOut(fielder);
        }

        private static bool IsThere(Stick stick) => stick != null && stick.PlayerBody != null;

        private static bool IsBot(Stick stick) => BotIdentity.IsFakeClientId(stick.Player.OwnerClientId);

        // m/s from the stick alone, without the skating
        private float Tossed(Stick stick) => (hand.Speed - stick.PlayerBody.Rigidbody.linearVelocity).magnitude;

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

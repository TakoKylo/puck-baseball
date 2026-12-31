#if !CLIENT_BUILD
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // The batter on the server (see Shared/Batting.cs). Keeps them in their box, keeps everyone else out of
    // it and off the pitch, and works out whether the bat meets the ball.
    //
    // The hockey stick itself touches nothing while its owner bats. It is longer than the bat, and its flat
    // blade sends the ball anywhere.
    public sealed class BattingServer : MonoBehaviour
    {
        private const float STEP_SPEED = 1.2f;      // m/s, in the box
        private const float OUT_OF_PLACE = 0.6f;    // metres from there: put back at once
        private const float TURN_SPEED = 400f;      // degrees per second, for a left-hander off to first base
        private const float TURN_SECONDS = 0.25f;
        private const float PUSH = 8f, HARDEST_PUSH = 4f; // m/s for each metre behind an invisible wall, and at most
        private const float LANE = 3.5f;            // metres to each side of the way from the mound to the plate

        private const float PITCHER_REACH = 3f;     // from the mound; nearer than that the pitcher can touch it
        private const float CATCHERS_BALL = -1.9f;  // metres behind the zone; from there on the pitch is the catcher's
        private const float CLEAR_SECONDS = 0.2f;   // for a hit to get away from the plate

        // There is one swing for each pitch. It counts once the bat has really come round: past square, after a
        // good turn. One that is stopped before that is a checked swing, and counts for nothing. The swing is
        // over when the bat stops, or is on its way back: nobody gets a second try at the same ball.
        private const float SWING_SPEED = 5f;       // rad/s
        private const float UNSEEN = 0.2f;          // seconds; nobody can have swung at a pitch that soon
        private const float THROUGH = 15f, TURNED = 45f; // degrees: past square, and in all
        private const float ROUND = 60f, BACK = 20f, WOBBLE = 10f;

        private static BattingServer instance;
        private static int stickAndBall, everyone;

        private static Player held;                 // in the batter's box
        private static ulong lastUp = AtBatManager.NoBatter;
        private static Vector2 step;                // how far from the middle of it
        // Where everyone stood when they last batted in this game
        private static readonly Dictionary<ulong, (PlayerHandedness hand, Vector2 step)> stood = new Dictionary<ulong, (PlayerHandedness, Vector2)>();
        private static Stick quiet;                 // the batter's
        private static Player turning;
        private static float turnUntil;
        private static float hitAt = -1f;

        // The pitch and the bat, one physics step at a time
        private static float flown;                 // seconds since the throw
        private static Vector3 ballBefore;
        private static float choke;
        private static Batting.Bat before;
        private static bool hasBefore;
        private static bool round, swung, spent;
        private static float from, furthest;        // degrees; where the bat started to come round, and how far it got
        private static float speed;                 // rad/s

        public static bool IsBatterIn => held != null;
        public static bool IsHeld(ulong clientId) => held != null && held.OwnerClientId == clientId;

        // The pitch is behind the batter, and stays there even if it comes back off the catcher.
        public static bool IsPastBatter { get; private set; }

        // The bat is on its way round, and it isn't sure yet whether it goes all the way.
        public static bool IsSwinging => hasBefore && !swung && speed >= SWING_SPEED;

        public static void Initialize()
        {
            if (instance != null) return;
            stickAndBall = LayerMask.GetMask("Stick", "Puck");
            everyone = LayerMask.GetMask("Stick", "Player", "Player Mesh");
            var go = new GameObject("BaseballBattingServer");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BattingServer>();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            LetGo();
            Quiet(null);
            var ball = BallManager.CurrentBall;
            if (ball != null && ball.Rigidbody != null) ball.Rigidbody.excludeLayers = 0;
            turning = null;
            hitAt = -1f;
            IsPastBatter = false;
            lastUp = AtBatManager.NoBatter;
            stood.Clear();
            BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        private void FixedUpdate()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (BallManager.IsWarmupPhase()) stood.Clear();

            Player up = WhoIsUp();
            if (up != held) LetGo();
            if (up != null) Hold(up, Time.fixedDeltaTime);
            Quiet(BatterManager.GetCurrentBatter()?.Stick);
            if (up != null && (GameStateManager.CurrentState == BaseballState.PrePitch || StrikeZone.IsPitchActive)) MakeRoom(up);
            GuardPitch();
            TurnToFirst(Time.fixedDeltaTime);
        }

        // ---- in the box ----

        // The batter who has to stay in the box, or null. Whoever has hit the ball is a runner, unless it is
        // going foul (AtBatManager.OnHit).
        private static Player WhoIsUp()
        {
            if (BallManager.IsWarmupPhase() || InningManager.GameOver || !BatterManager.IsBatterUp) return null;
            Player player = BatterManager.GetCurrentBatter();
            if (player == null || player.PlayerBody == null || player.PlayerBody.Rigidbody == null) return null;
            ulong id = player.OwnerClientId;
            return BaseRunnerTracker.IsLiveRunner(id) || BaseRunnerTracker.IsAirborneBatter(id) ? null : player;
        }

        // The movement keys take small steps to all sides, as the batter sees them.
        private static void Hold(Player player, float dt)
        {
            Rigidbody rb = player.PlayerBody.Rigidbody;
            if (held == null)
            {
                held = player;
                hasBefore = false;
                if (player.OwnerClientId != lastUp)
                {
                    PitchingServer.OnNewBatter();
                    SceneServer.OnNewBatter(player.OwnerClientId);
                }
                lastUp = player.OwnerClientId;
                step = stood.TryGetValue(player.OwnerClientId, out var last) && last.hand == player.Handedness ? last.step : Vector2.zero;
                if (player.PlayerInput != null) choke = Batting.Choke(player.PlayerInput.BladeAngleInput.ServerValue);
            }

            PlayerInput input = player.PlayerInput;
            if (input != null)
            {
                step += input.MoveInput.ServerValue * (STEP_SPEED * dt);
                step = new Vector2(Mathf.Clamp(step.x, -Batting.Steps.x, Batting.Steps.x), Mathf.Clamp(step.y, -Batting.Steps.y, Batting.Steps.y));
                choke = Mathf.MoveTowards(choke, Batting.Choke(input.BladeAngleInput.ServerValue), Batting.ChokeSpeed * dt);
            }

            if (Vector3.Distance(rb.position, Batting.Spot(player.Handedness, step)) > OUT_OF_PLACE) BatterManager.LockBatterInBox();
            if (rb.isKinematic) return;
            if (rb.constraints != RigidbodyConstraints.FreezeAll) player.PlayerBody.Server_Freeze();

            // The transform too: a frozen body never takes it along, and the hands hang on it.
            Vector3 spot = Batting.Spot(player.Handedness, step);
            Quaternion facing = Batting.Facing(player.Handedness);
            Transform body = player.PlayerBody.transform;
            if (body.position == spot && body.rotation == facing && rb.position == spot) return;
            body.SetPositionAndRotation(spot, facing);
            rb.position = spot;
            rb.rotation = facing;
        }

        private static void LetGo()
        {
            Player player = held;
            held = null;
            if (player == null) return;
            stood[player.OwnerClientId] = (player.Handedness, step);
            if (player.PlayerBody == null || player.PlayerBody.Rigidbody == null) return;
            player.PlayerBody.Server_Unfreeze();
            if (!BaseRunnerTracker.IsAirborneBatter(player.OwnerClientId)) return;
            turning = player;
            turnUntil = Time.time + TURN_SECONDS;
        }

        // A right-hander faces first base already.
        private static void TurnToFirst(float dt)
        {
            if (turning == null) return;
            Rigidbody rb = turning.PlayerBody != null ? turning.PlayerBody.Rigidbody : null;
            if (rb == null || rb.isKinematic || Time.time > turnUntil || turning.Handedness != PlayerHandedness.Left)
            {
                turning = null;
                return;
            }
            Vector3 way = BaseRunnerTracker.GetBasePosition(1) - rb.position;
            way.y = 0f;
            rb.rotation = Quaternion.RotateTowards(rb.rotation, Quaternion.LookRotation(way), TURN_SPEED * dt);
        }

        private static void Quiet(Stick stick)
        {
            if (stick == quiet) return;
            if (quiet != null && quiet.Rigidbody != null) quiet.Rigidbody.excludeLayers = 0;
            quiet = stick;
            if (quiet != null && quiet.Rigidbody != null) quiet.Rigidbody.excludeLayers = stickAndBall;
        }

        // ---- the others ----

        private static void MakeRoom(Player batter)
        {
            Vector3 centre = Batting.RoomCentre;
            Vector3 right = StrikeZoneShape.Rotation * Vector3.right, back = StrikeZoneShape.Rotation * Vector3.back;
            float laneEnds = StrikeZoneShape.ToLocal(BallManager.MoundPosition).z + LANE;
            ulong? pitcher = PitchRecorder.IsRecording ? PitchRecorder.RecordingPitcherClientId : BotAIManager.GetFieldingTeamPitcher();
            foreach (var player in PuckPlayers.All)
            {
                if (player == batter || player.PlayerBody == null) continue;
                Rigidbody rb = player.PlayerBody.Rigidbody;
                if (rb == null) continue;
                Vector3 way = rb.position - centre;
                way.y = 0f;
                Vector3 at = StrikeZoneShape.ToLocal(rb.position);
                bool inside = way.magnitude < Batting.RoomRadius;
                if (inside && at.z < 0f && PositionManager.GetPositionForPlayer(player) == BaseballPosition.Catcher)
                {
                    PushBack(rb, back, at.z + Batting.CatcherBehind);
                    PushBack(rb, at.x < 0f ? right : -right, Mathf.Abs(at.x) - Batting.CatcherAside);
                    continue;
                }
                if (inside) PushBack(rb, way.sqrMagnitude > 0.01f ? way.normalized : back, Batting.RoomRadius - way.magnitude);

                // The pitch goes through people, but the batter has to see it come. So only the pitcher stands
                // in its way, or on the mound.
                if (at.z < 0f || at.z > laneEnds || player.OwnerClientId == pitcher) continue;
                PushBack(rb, at.x < 0f ? -right : right, LANE - Mathf.Abs(at.x));
            }
        }

        // Stops people like a wall, but gently: someone who is already behind it slides out.
        public static void PushBack(Rigidbody rb, Vector3 outward, float metresInside)
        {
            if (metresInside <= 0f || rb.isKinematic || rb.constraints == RigidbodyConstraints.FreezeAll) return;
            float push = Mathf.Min(metresInside * PUSH, HARDEST_PUSH) - Vector3.Dot(rb.linearVelocity, outward);
            if (push > 0f) rb.linearVelocity += outward * push;
        }

        // A pitch is between the pitcher and the batter: it goes through everyone else, and through the
        // batter too, until it is past the plate. So does a hit in its first moments.
        private static void GuardPitch()
        {
            var ball = BallManager.CurrentBall;
            if (ball == null || ball.Rigidbody == null) return;
            Vector3 at = ball.Rigidbody.position;
            Vector3 fromMound = at - BallManager.MoundPosition;
            bool guarded = StrikeZone.IsPitchActive
                ? new Vector2(fromMound.x, fromMound.z).magnitude > PITCHER_REACH && StrikeZoneShape.ToLocal(at).z > CATCHERS_BALL
                : FoulDetector.BallInPlay && Time.time - hitAt < CLEAR_SECONDS;
            int wanted = guarded ? everyone : 0;
            if (ball.Rigidbody.excludeLayers != wanted) ball.Rigidbody.excludeLayers = wanted;
        }

        // ---- bat and ball ----

        // Called by StrikeZone when a pitch is thrown.
        public static void OnPitchFired()
        {
            flown = 0f;
            speed = 0f;
            IsPastBatter = hasBefore = round = swung = spent = false;
        }

        // Called by StrikeZone, for bots too.
        public static void OnHit() => hitAt = Time.time;

        // Called by StrikeZone in every step of a pitch. True if the batter hits it.
        //
        // Bat and ball count where they are at this moment, whatever the batter's ping. They see both of
        // them equally late, and the bat they see is this one: moving the ball back in time for them would
        // hit it somewhere else than in their picture.
        public static bool MeetBall(Vector3 ball, float dt)
        {
            flown += dt;
            bool gone = IsPastBatter;
            IsPastBatter |= Batting.IsPast(ball);
            Vector3 ballWas = ballBefore;
            ballBefore = ball;
            if (held == null || held.Stick == null || held.StickPositioner == null || BotIdentity.IsFakeClientId(held.OwnerClientId))
            {
                hasBefore = false;
                return false;
            }

            Batting.Bat now = Batting.Hold(held.StickPositioner.RaycastOriginPosition, held.Stick.BladeHandlePosition, choke);
            Batting.Bat was = before;
            before = now;
            if (!hasBefore)
            {
                hasBefore = true;
                from = furthest = Batting.Angle(now);
                return false;
            }

            FollowSwing(Batting.Angle(was), Batting.Angle(now), dt);
            bool bunting = held.PlayerInput != null && held.PlayerInput.StopInput.ServerValue;
            if (spent || gone || !Batting.Meet(was, now, ballWas, ball, dt, bunting, out var contact)) return false;
            Hit(contact, (ball - ballWas) / dt);
            return true;
        }

        // Degrees ahead of square, before and after this step
        private static void FollowSwing(float was, float now, float dt)
        {
            speed = (now - was) * Mathf.Deg2Rad / dt;
            if (!swung)
            {
                if (now < from || now < furthest - WOBBLE) from = furthest = now; // on its way back
                furthest = Mathf.Max(furthest, now);
                bool already = round;
                round = now >= THROUGH && now - from >= TURNED;
                if (!round || already || speed < SWING_SPEED || flown < UNSEEN) return;
                swung = true;
                StrikeZone.RecordSwing(held.Username.ToString(), speed);
                SwingDetector.OnSwing(held, speed);
            }
            furthest = Mathf.Max(furthest, now);
            spent |= now < furthest - BACK || now > ROUND && speed < SWING_SPEED;
        }

        private static void Hit(in Batting.Contact contact, Vector3 pitch)
        {
            Vector3 off = Batting.Off(contact, pitch, held.Handedness);
            var ball = BallManager.CurrentBall;
            Rigidbody rb = ball.Rigidbody;
            rb.excludeLayers = everyone;
            rb.position = ball.transform.position = contact.Ball;
            rb.linearVelocity = off;
            rb.angularVelocity = Vector3.Cross(Vector3.up, off).normalized * 30f;

            Vector3 way = Quaternion.Inverse(StrikeZoneShape.Rotation) * off;
            Debug.Log($"[{Plugin.MOD_NAME}] BattingServer: hit at {contact.Speed:F1} m/s of bat, {contact.Angle:F0} degrees early, {contact.Along:F2} along, {contact.Under:F2} m under it: "
                + $"{off.magnitude:F1} m/s, {Mathf.Atan2(way.x, way.z) * Mathf.Rad2Deg:F0} degrees across, {Mathf.Asin(way.y / Mathf.Max(way.magnitude, 0.01f)) * Mathf.Rad2Deg:F0} up (ping {held.Ping})");
            StrikeZone.OnHitWithExitVelocity(held.Username.ToString(), contact.Speed, off);
        }
    }
}
#endif

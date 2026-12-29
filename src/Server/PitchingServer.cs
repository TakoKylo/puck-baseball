#if !CLIENT_BUILD
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // The server's half of pitching by hand (see Shared/Pitching.cs). Before a pitch the pitcher has the
    // ball at the end of the stick. A person throws it with the button, a bot after a windup of its own.
    // Once it is thrown it is a pitch like any other, and StrikeZone takes over.
    //
    // Clients with an older version of the mod never send their hand. Their pitchers find the ball on the
    // mound and shoot it with the stick.
    public sealed class PitchingServer : MonoBehaviour
    {
        private static readonly Vector3 BALL_ON_STICK = new Vector3(0f, 0.24f, 1.7f); // in the stick's space
        private const float KEEP_DISTANCE = 4.5f;   // from the mound; they get it closer than that
        private const float SETTLE_SECONDS = 0.8f;  // from getting the ball until it can be thrown
        // Nobody can pitch before the batter is ready: seconds after the last pitch or play, and after a new
        // batter has stepped in. Throwing to a base is always fine.
        private const float AFTER_PITCH = 3f, NEW_BATTER = 5f;
        private const float BALL_SPIN = 25f;        // rad/s, only for the look of it

        private const float PICKOFF_SLOW = 18f, PICKOFF_FAST = 28f; // m/s

        // Bots throw not quite two strikes out of three.
        private const float BOT_STRIKE_RATE = 0.64f;
        private const float BOT_SLOWEST = 21f, BOT_FASTEST = 29f; // m/s, on average to the plate
        private const float BOT_FLOATERS = 0.2f;
        private const float BOT_BREAK = 0.7f;       // of what a person's pitch has
        private const float BOT_WINDUP = 0.9f;      // seconds
        private static readonly Vector2 BOT_REST = new Vector2(35f, 15f), BOT_BACK = new Vector2(-20f, 75f),
            BOT_RELEASE = new Vector2(12f, -25f), BOT_FOLLOW = new Vector2(45f, -60f);

        private struct Hand { public Grip Grip; public int Sort; }

        // Clients that pitch by hand
        private static readonly Dictionary<ulong, Hand> hands = new Dictionary<ulong, Hand>();
        private static readonly Dictionary<ulong, int> pitches = new Dictionary<ulong, int>(); // in this game
        private static readonly Windup windup = new Windup();

        // The ball in hand
        private static bool holding;
        private static Puck ball;
        private static Player pitcher;
        private static float heldSince;
        private static float readyAt;

        // The pitch in the air
        private static byte flyingSort = Pitching.NoSort; // while StrikeZone hears of a pitch that was thrown
        private static Vector3 breaking; // m/s²
        public static float BreakSize { get; private set; } // of the last pitch: 1 is as much as a person's can

        private static readonly (PitchStage stage, ulong holder, byte tired, float readyAt) Nothing = (PitchStage.None, PitchProtocol.Nobody, 0, 0f);
        private static (PitchStage stage, ulong holder, byte tired, float readyAt) told = Nothing;
        private static PitchingServer instance;
        private static bool messageRegistered;

        public static bool BallInHand => holding;
        public static bool HasBall(ulong clientId) => holding && pitcher != null && pitcher.OwnerClientId == clientId;
        public static bool IsWindingUp => holding && pitcher != null && GripOf(pitcher.OwnerClientId) == Grip.Held;
        public static float SecondsToWait => Mathf.Max(0f, readyAt - Time.time);

        // Bots too, unless there are recorded pitches for them to play: those shoot the ball off the mound.
        public static bool PitchesByHand(ulong clientId) =>
            BotIdentity.IsFakeClientId(clientId) ? !PitchRecorder.HasRecordings : hands.ContainsKey(clientId);

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (instance != null) return;
            var go = new GameObject("BaseballPitchingServer");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<PitchingServer>();

            ModeEvents.Subscribe<LevelSpawned>(OnLevelStarted);
            ModeEvents.Subscribe<GameStateChanged>(OnGamePhaseChanged);
            GameStateManager.OnStateChanged += OnStateChanged;
            ServerHooks.PitchesByHand = PitchesByHand;
            ServerHooks.ResendPitching = SendState;
            RegisterMessageHandler();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            ModeEvents.Unsubscribe<LevelSpawned>(OnLevelStarted);
            ModeEvents.Unsubscribe<GameStateChanged>(OnGamePhaseChanged);
            GameStateManager.OnStateChanged -= OnStateChanged;
            ServerHooks.PitchesByHand = _ => false;
            ServerHooks.ResendPitching = _ => { };
            if (messageRegistered) NetworkManager.Singleton?.CustomMessagingManager?.UnregisterNamedMessageHandler(PitchProtocol.Hand);
            messageRegistered = false;

            LetGo();
            breaking = Vector3.zero;
            flyingSort = Pitching.NoSort;
            told = Nothing;
            readyAt = 0f;
            hands.Clear();
            pitches.Clear();
            Destroy(instance.gameObject);
            instance = null;
        }

        private static void OnLevelStarted(LevelSpawned _) => RegisterMessageHandler();

        private static void OnGamePhaseChanged(GameStateChanged message)
        {
            // A new game, and fresh arms
            if (PuckApiCompat.TryGetGamePhaseChange(message, out _, out var phase) && phase == GamePhase.Warmup) pitches.Clear();
        }

        private static void OnStateChanged(BaseballState before, BaseballState now)
        {
            if (now == BaseballState.PrePitch) Wait(AFTER_PITCH);
        }

        // Called by BattingServer when somebody else is at bat than before.
        public static void OnNewBatter() => Wait(NEW_BATTER);

        private static void Wait(float seconds) => readyAt = Mathf.Max(readyAt, Time.time + seconds);

        // ── Messages ─────────────────────────────────────────────────────────

        private static void RegisterMessageHandler()
        {
            var nm = NetworkManager.Singleton;
            if (messageRegistered || nm?.CustomMessagingManager == null || !nm.IsServer) return;
            nm.CustomMessagingManager.RegisterNamedMessageHandler(PitchProtocol.Hand, OnHandReceived);
            messageRegistered = true;
        }

        private static void OnHandReceived(ulong sender, FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte grip);
            reader.ReadValueSafe(out byte sort);
            Server_SetHand(sender, (Grip)grip, sort);
        }

        public static void Server_SetHand(ulong clientId, Grip grip, int sort)
        {
            if (!hands.ContainsKey(clientId)) Debug.Log($"[{Plugin.MOD_NAME}] PitchingServer: client {clientId} pitches by hand");
            hands[clientId] = new Hand { Grip = grip, Sort = Mathf.Clamp(sort, 0, Pitching.Sorts.Length - 1) };
        }

        private static Grip GripOf(ulong clientId) => hands.TryGetValue(clientId, out var hand) ? hand.Grip : Grip.Released;

        private static void TellState()
        {
            var now = (Stage(), holding && pitcher != null ? pitcher.OwnerClientId : PitchProtocol.Nobody,
                (byte)Mathf.RoundToInt(Tired(BotAIManager.GetFieldingTeamPitcher()) * 100f), readyAt);
            if (now == told) return;
            told = now;
            foreach (ulong client in NetworkManager.Singleton.ConnectedClientsIds) SendState(client);
        }

        private static PitchStage Stage()
        {
            if (BallManager.IsWarmupPhase() || InningManager.GameOver) return PitchStage.None;
            if (StrikeZone.IsPitchActive) return PitchStage.Flying;
            if (GameStateManager.CurrentState == BaseballState.PrePitch) return PitchStage.Ready;
            return BattingServer.IsBatterIn ? PitchStage.Played : PitchStage.None;
        }

        private static void SendState(ulong client)
        {
            using var writer = new FastBufferWriter(16, Allocator.Temp);
            writer.WriteValueSafe(PitchProtocol.State);
            writer.WriteValueSafe((byte)told.stage);
            writer.WriteValueSafe(told.holder);
            writer.WriteValueSafe(told.tired);
            writer.WriteValueSafe((byte)Mathf.Min(255, Mathf.CeilToInt(SecondsToWait * 10f))); // added later
            NetworkManager.Singleton?.CustomMessagingManager?.SendNamedMessage(PitchProtocol.View, client, writer);
        }

        // Called by StrikeZone for every pitch, however it was thrown.
        public static void OnPitchFired(float speed)
        {
            if (flyingSort == Pitching.NoSort) BreakSize = 0f;
            ulong? by = BotAIManager.GetFieldingTeamPitcher();
            if (by.HasValue) pitches[by.Value] = PitchesOf(by.Value) + 1;

            foreach (ulong client in NetworkManager.Singleton.ConnectedClientsIds)
            {
                using var writer = new FastBufferWriter(8, Allocator.Temp);
                writer.WriteValueSafe(PitchProtocol.Thrown);
                writer.WriteValueSafe(flyingSort);
                writer.WriteValueSafe(speed);
                NetworkManager.Singleton.CustomMessagingManager.SendNamedMessage(PitchProtocol.View, client, writer);
            }
        }

        // Called by StrikeZone when a pitch comes past the plate.
        public static void OnPitchCrossed(Vector2 at)
        {
            foreach (ulong client in NetworkManager.Singleton.ConnectedClientsIds)
            {
                using var writer = new FastBufferWriter(16, Allocator.Temp);
                writer.WriteValueSafe(PitchProtocol.Crossed);
                writer.WriteValueSafe(at.x);
                writer.WriteValueSafe(at.y);
                NetworkManager.Singleton.CustomMessagingManager.SendNamedMessage(PitchProtocol.View, client, writer);
            }
        }

        private static int PitchesOf(ulong clientId) => pitches.TryGetValue(clientId, out int count) ? count : 0;

        private static float Tired(ulong? clientId) =>
            clientId.HasValue ? Pitching.Tired(PitchesOf(clientId.Value), InningManager.RegulationInnings) : 0f;

        // ── The ball in hand ─────────────────────────────────────────────────

        private void Update()
        {
            if (NetworkManager.Singleton?.IsServer == true) TellState();
        }

        private void FixedUpdate()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            Player due = WhoHasIt();
            if (holding && (due == null || due != pitcher || ball != BallManager.CurrentBall)) LetGo();
            if (!holding && due != null && BallManager.IsBallOnMound()) Take(due);
            if (holding && !BotIdentity.IsFakeClientId(pitcher.OwnerClientId)) WindUp();
            if (holding) Carry();
            Bend();
        }

        // The pitcher who should have the ball in hand now, or null. Off the mound they lose it.
        private static Player WhoHasIt()
        {
            if (GameStateManager.CurrentState != BaseballState.PrePitch || StrikeZone.IsPitchActive) return null;
            if (!BallManager.IsBallLive || InningManager.GameOver || PitchRecorder.IsPlaying || PitchRecorder.IsRecording) return null;

            ulong? id = BotAIManager.GetFieldingTeamPitcher();
            if (!id.HasValue || !PitchesByHand(id.Value)) return null;
            Player player = PuckPlayers.ByClientId(id.Value);
            if (player == null || player.PlayerBody == null || player.Stick == null) return null;

            Vector3 way = player.PlayerBody.transform.position - BallManager.MoundPosition;
            return new Vector2(way.x, way.z).magnitude <= (HasBall(id.Value) ? KEEP_DISTANCE : Pitching.TakeDistance) ? player : null;
        }

        private static void Take(Player player)
        {
            holding = true;
            pitcher = player;
            ball = BallManager.CurrentBall;
            heldSince = Time.time;
            windup.Reset();

            Rigidbody rb = ball.Rigidbody;
            if (!rb.isKinematic)
            {
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            rb.constraints = RigidbodyConstraints.None;
            rb.isKinematic = true;
            rb.detectCollisions = false;
            rb.position = ball.transform.position = BallSpot(0f);
        }

        // Leaves the ball where it is. Whatever else moves the ball between pitches calls this first.
        public static void LetGo()
        {
            if (!holding) return;
            Player player = pitcher;
            Puck held = ball;
            holding = false;
            pitcher = null;
            ball = null;
            windup.Reset();
            if (held == null || held.Rigidbody == null) return;

            // The ball is in the middle of the blade, which would kick it away.
            if (player != null && player.Stick != null) BallAirCatchWatcher.PassThrower(held, player.Stick);
            held.Rigidbody.detectCollisions = true;
            held.Rigidbody.isKinematic = false;
        }

        private static Vector3 BallSpot(float ahead)
        {
            Stick stick = pitcher.Stick;
            Vector3 spot = stick.transform.TransformPoint(BALL_ON_STICK);
            return BallManager.AboveGround(spot + stick.Rigidbody.GetPointVelocity(spot) * ahead);
        }

        private static void Carry()
        {
            ball.Rigidbody.MovePosition(BallSpot(Time.fixedDeltaTime));
            ball.Rigidbody.MoveRotation(pitcher.Stick.transform.rotation);
        }

        // ── A person's throw ─────────────────────────────────────────────────

        private static void WindUp()
        {
            if (Time.time - heldSince < SETTLE_SECONDS)
            {
                windup.Reset();
                return;
            }

            Stick stick = pitcher.Stick;
            Vector3 end = stick.BladeHandlePosition;
            float speed = (stick.Rigidbody.GetPointVelocity(end) - pitcher.PlayerBody.Rigidbody.linearVelocity).magnitude;
            Hand hand = hands[pitcher.OwnerClientId];
            if (!windup.Step(hand.Grip, HandAt(end), speed, Time.fixedDeltaTime, out Vector2 fastestAt, out float peak)) return;

            float effort = Pitching.Effort(peak);
            if (TryPickoff(effort)) return;
            if (SecondsToWait > 0f)
            {
                GameTips.TooSoon(pitcher.OwnerClientId);
                return;
            }

            float tired = Tired(pitcher.OwnerClientId);
            var wild = new Vector2(Random.Range(-1f, 1f), Random.Range(-1f, 1f));
            Throw(Pitching.Target(fastestAt, effort, tired, wild), Pitching.Speed(hand.Sort, effort, tired), hand.Sort, 1f);
        }

        // Metres to the pitcher's left of the line from them to the plate, and above their feet.
        private static Vector2 HandAt(Vector3 end)
        {
            Vector3 body = pitcher.PlayerBody.transform.position;
            Vector3 toPlate = StrikeZoneShape.Center - body;
            toPlate.y = 0f;
            Vector3 hand = end - body;
            return new Vector2(Vector3.Dot(hand, Vector3.Cross(toPlate.normalized, Vector3.up)), hand.y);
        }

        // With runners on, a pitcher who faces a base and not the plate throws there.
        private static bool TryPickoff(float effort)
        {
            if (!BaseRunnerTracker.HasRunners) return false;

            Transform body = pitcher.PlayerBody.transform;
            PlayerInput input = pitcher.PlayerInput;
            float look = input != null && input.LookInput.ServerValue ? input.LookAngleInput.ServerValue.y : 0f;
            Vector3 facing = Quaternion.Euler(0f, body.eulerAngles.y + look, 0f) * Vector3.forward;

            int to = 0;
            float nearest = 360f;
            for (int i = 0; i < 4; i++)
            {
                Vector3 way = BaseRunnerTracker.GetBasePosition(i) - body.position;
                way.y = 0f;
                float angle = Vector3.Angle(facing, way);
                if (angle >= nearest) continue;
                nearest = angle;
                to = i;
            }
            if (to == 0) return false;
            // Nobody to get out there: the ball would only roll away, so they keep it.
            if (!BaseRunnerTracker.HasRunner(to))
            {
                GameTips.NobodyThere(pitcher.OwnerClientId);
                return true;
            }

            Puck thrown = ball;
            Stick stick = pitcher.Stick;
            LetGo();
            BallManager.Server_GiveToFieldingTeam();
            BaseRunnerTracker.BeginPlay($"pickoff throw to {BaseRunnerTracker.GetBaseName(to)}", pickoff: true);
            BotAIManager.ThrowBall(thrown, stick, BaseRunnerTracker.GetBasePosition(to), Mathf.Lerp(PICKOFF_SLOW, PICKOFF_FAST, effort));
            return true;
        }

        // ── A bot's throw ────────────────────────────────────────────────────

        // So that the batter sees the pitch coming. The throw itself is Server_BotPitch.
        public static void MoveBotArm(ulong botId, float secondsLeft)
        {
            if (!HasBall(botId)) return;

            Vector2 aim = BOT_REST;
            float passed = 1f - secondsLeft / BOT_WINDUP;
            if (secondsLeft <= 0f) aim = BOT_FOLLOW;
            else if (passed > 0.78f) aim = Vector2.Lerp(BOT_BACK, BOT_RELEASE, (passed - 0.78f) / 0.17f);
            else if (passed > 0f) aim = Vector2.Lerp(BOT_REST, BOT_BACK, Mathf.SmoothStep(0f, 1f, passed / 0.6f));
            if (pitcher.Handedness == PlayerHandedness.Left) aim.y = -aim.y;
            pitcher.PlayerInput.StickRaycastOriginAngleInput.ServerValue = aim;
        }

        // A bot's pitch, and the server's for a person who has run out of time.
        public static void Server_BotPitch()
        {
            if (BallManager.IsWarmupPhase() || BallManager.CurrentBall?.Rigidbody == null) return;

            int sort = Random.value < BOT_FLOATERS ? Pitching.Floater : Random.Range(0, Pitching.Floater);
            float tired = Tired(BotAIManager.GetFieldingTeamPitcher());
            float speed = Random.Range(BOT_SLOWEST, BOT_FASTEST) * (1f - 0.12f * tired)
                * (sort == Pitching.Floater ? 0.74f : Mathf.Lerp(1.06f, 1.06f * Pitching.Sorts[sort].Speed, 0.6f));

            var target = new Vector2(Random.Range(-0.8f, 0.8f), Random.Range(-0.8f, 0.8f));
            if (Random.value > BOT_STRIKE_RATE)
            {
                // Beside the zone, not into the batter, or over or under it
                float away = BatterManager.GetCurrentBatter()?.Handedness == PlayerHandedness.Left ? -1f : 1f;
                if (Random.value < 0.6f) target.x = Random.value < 0.75f ? Random.Range(1.3f, 1.9f) * away : Random.Range(-1.5f, -1.25f) * away;
                else target.y = Random.value < 0.5f ? Random.Range(1.3f, 1.8f) : Random.Range(-1.5f, -1.3f);
            }
            Throw(target, speed, sort, BOT_BREAK);
        }

        // ── The pitch ────────────────────────────────────────────────────────

        // at: in fractions of the strike zone. speed: on average to the plate.
        private static void Throw(Vector2 at, float speed, int sort, float bend)
        {
            Puck thrown = BallManager.CurrentBall;
            Vector3 from = holding ? ball.Rigidbody.position : BallManager.PitchStart;
            LetGo();

            Rigidbody rb = thrown.Rigidbody;
            Vector2 its = Pitching.Sorts[sort].Break * bend;
            BreakSize = new Vector2(its.x / 8f, its.y / 6f).magnitude;
            Vector3 pull = StrikeZoneShape.Rotation * new Vector3(its.x, its.y, 0f);
            Vector3 way = StrikeZoneShape.PointAt(at.x, at.y) - from;
            Vector3 velocity = StartVelocity(way, way.magnitude / speed, Physics.gravity + pull, rb.linearDamping, Time.fixedDeltaTime);

            rb.isKinematic = false;
            rb.constraints = RigidbodyConstraints.None;
            rb.position = thrown.transform.position = from;
            rb.linearVelocity = velocity;
            rb.angularVelocity = Vector3.Cross(velocity.normalized, pull.sqrMagnitude > 0.01f ? pull.normalized : Vector3.up) * BALL_SPIN;
            breaking = pull;
            flyingSort = (byte)sort;
            Debug.Log($"[{Plugin.MOD_NAME}] PitchingServer: {Pitching.Sorts[sort].Name} at {velocity.magnitude:F1} m/s, aimed at {at.x:F2} across {at.y:F2} up");
            StrikeZone.OnPitchFired(velocity.magnitude);
            flyingSort = Pitching.NoSort;
        }

        // The velocity to start with to be that far away after this time. Worked out step by step, as the
        // physics engine does it: first the pull, then the damping, then the move.
        public static Vector3 StartVelocity(Vector3 way, float seconds, Vector3 pull, float damping, float step)
        {
            double steps = Mathf.Max(1, Mathf.RoundToInt(seconds / step));
            double keep = 1.0 - damping * step;
            double moved, pulled;
            if (keep > 0.999999)
            {
                moved = steps;
                pulled = steps * (steps + 1.0) / 2.0;
            }
            else
            {
                moved = keep * (1.0 - System.Math.Pow(keep, steps)) / (1.0 - keep);
                pulled = keep / (1.0 - keep) * (steps - moved);
            }
            return (way / step - pull * (float)(step * pulled)) / (float)moved;
        }

        // Every pitch bends until it touches something.
        private static void Bend()
        {
            if (breaking == Vector3.zero) return;
            Puck thrown = BallManager.CurrentBall;
            if (!StrikeZone.IsPitchActive || thrown == null || thrown.Rigidbody.isKinematic) breaking = Vector3.zero;
            else thrown.Rigidbody.AddForce(breaking, ForceMode.Acceleration);
        }

        public static void OnBallTouched() => breaking = Vector3.zero;

        // ── The windup ───────────────────────────────────────────────────────

        // Watches the hand while the button is held, and says how it was moving when the ball was let go:
        // the fastest of the last moments, so that letting go a touch late doesn't cost the pitch.
        private sealed class Windup
        {
            private const float SHORTEST_HOLD = 0.12f, MEMORY = 0.25f; // seconds
            private const float SLOWEST_SWING = 3f; // m/s; a click without a swing keeps the ball in hand

            private readonly List<(Vector2 hand, float speed, float at)> moments = new List<(Vector2, float, float)>();
            private float held;

            public void Reset()
            {
                moments.Clear();
                held = 0f;
            }

            // True on the step the ball is let go.
            public bool Step(Grip grip, Vector2 hand, float speed, float dt, out Vector2 fastestAt, out float peak)
            {
                fastestAt = hand;
                peak = 0f;
                if (grip == Grip.Dropped)
                {
                    Reset();
                    return false;
                }
                if (grip == Grip.Held || held > 0f) moments.Add((hand, speed, held));
                if (grip == Grip.Held)
                {
                    held += dt;
                    while (moments[0].at < held - MEMORY) moments.RemoveAt(0);
                    return false;
                }

                foreach (var moment in moments)
                {
                    if (moment.speed <= peak) continue;
                    peak = moment.speed;
                    fastestAt = moment.hand;
                }
                bool thrown = held >= SHORTEST_HOLD && peak >= SLOWEST_SWING;
                Reset();
                return thrown;
            }
        }
    }
}
#endif

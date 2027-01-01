#if !CLIENT_BUILD
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // The server's half of pitching by hand (see Shared/Pitching.cs). Before a pitch the pitcher has the
    // ball at the end of the stick, and it stays there however they wave it about. A person winds up by holding the
    // button, and throws by swinging the stick and letting go (HeldThrow). Bots have a windup of their own. Once the
    // ball is thrown it is a pitch like any other, and StrikeZone takes over.
    //
    // Clients from before pitching by hand never choose a pitch. Their pitchers find the ball on the mound and
    // shoot it with the stick.
    public sealed class PitchingServer : MonoBehaviour
    {
        public static readonly Vector3 BALL_ON_STICK = new Vector3(0f, 0.24f, 1.7f); // in the stick's space
        private const float KEEP_DISTANCE = 4.5f;   // from the mound; they get it closer than that
        private const float SETTLE_SECONDS = 0.8f;  // from getting the ball until it can be thrown to a base
        private const float WINDUP_PAUSE = 0.5f;    // seconds after a windup that came to nothing
        // So early in a windup a quick move is no swing. It is how they bring the stick from one side to the other.
        private const float DRAWS_BACK = 0.35f;
        // Nobody can pitch before the batter is ready: seconds after the last pitch or play, and after a new
        // batter has stepped in. Scenes take longer (SceneServer). Throwing to a base is fine, but not during those.
        private const float AFTER_PITCH = 3f, NEW_BATTER = 5f;
        private const float BALL_SPIN = 25f;        // rad/s, only for the look of it
        // So much higher than on the stick, a pitch starts clear of the ground. One that touches it as it leaves
        // counts as bounced, and doesn't bend.
        private const float OFF_THE_GROUND = 0.1f;

        private const float PICKOFF_SLOW = 18f, PICKOFF_FAST = 28f; // m/s

        // Bots throw not quite two strikes out of three.
        private const float BOT_STRIKE_RATE = 0.64f;
        private const float BOT_SLOWEST = 21f, BOT_FASTEST = 29f; // m/s, on average to the plate
        private const float BOT_FLOATERS = 0.2f;
        private const float BOT_BREAK = 0.7f;       // of what a person's pitch has
        private const float BOT_WINDUP = 0.9f;      // seconds; the ball is ready to leave for the last ones
        private static readonly Vector2 BOT_REST = new Vector2(35f, 15f), BOT_BACK = new Vector2(-20f, 75f),
            BOT_RELEASE = new Vector2(12f, -25f), BOT_FOLLOW = new Vector2(45f, -60f);

        // The sort of pitch chosen by each client that pitches by hand, and what they do with the button
        private static readonly Dictionary<ulong, int> chosen = new Dictionary<ulong, int>();
        private static readonly Dictionary<ulong, Grip> grips = new Dictionary<ulong, Grip>();
        private static readonly Dictionary<ulong, int> pitches = new Dictionary<ulong, int>(); // in this game

        // The ball in hand
        private static bool holding;
        private static Puck ball;
        private static Player pitcher;
        private static float heldSince;
        private static float readyAt;
        private static readonly HeldThrow hand = new HeldThrow();
        private static int swingingAt; // a base

        // The windup of a person, and when the server throws by itself, for a bot or a person who takes too long
        private static WindupStage windup;
        private static float windupFrom, nextWindup;
        private static bool letGoFirst; // this hold of the button has had its windup
        private static float throwsItselfAt;
        private static int throwsItself = -2; // the last frame in which that was so

        // The pitch in the air
        private static byte flyingSort = Pitching.NoSort; // while StrikeZone hears of a pitch that was thrown
        private static Vector3 breaking; // m/s²
        public static float BreakSize { get; private set; } // of the last pitch: 1 is as much as a person's can

        private static readonly (PitchStage stage, ulong holder, byte tired, float readyAt, WindupStage windup) Nothing = (PitchStage.None, PitchProtocol.Nobody, 0, 0f, WindupStage.None);
        private static (PitchStage stage, ulong holder, byte tired, float readyAt, WindupStage windup) told = Nothing;
        private static PitchingServer instance;
        private static bool messageRegistered;

        public static bool BallInHand => holding;
        public static bool HasBall(ulong clientId) => holding && pitcher != null && pitcher.OwnerClientId == clientId;
        public static Grip GripOf(ulong clientId) => grips.TryGetValue(clientId, out Grip grip) ? grip : Grip.Released;
        public static IEnumerable<ulong> WhoHoldsButton => grips.Where(one => one.Value == Grip.Held).Select(one => one.Key);
        public static float SecondsToWait => Mathf.Max(0f, ReadyAt - Time.time);
        private static float ReadyAt => Mathf.Max(readyAt, SceneServer.ReadyAt);

        // Bots too, unless there are recorded pitches for them to play: those shoot the ball off the mound.
        public static bool PitchesByHand(ulong clientId) =>
            BotIdentity.IsFakeClientId(clientId) ? !PitchRecorder.HasRecordings : chosen.ContainsKey(clientId);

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
            readyAt = nextWindup = 0f;
            throwsItself = -2;
            chosen.Clear();
            grips.Clear();
            pitches.Clear();
            BaseballMode.Discard(instance.gameObject);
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
            if (!chosen.ContainsKey(clientId)) Debug.Log($"[{Plugin.MOD_NAME}] PitchingServer: client {clientId} pitches by hand");
            chosen[clientId] = Mathf.Clamp(sort, 0, Pitching.Sorts.Length - 1);
            grips[clientId] = grip;
        }

        private static void TellState()
        {
            var now = (Stage(), holding && pitcher != null ? pitcher.OwnerClientId : BallAirCatchWatcher.Holder,
                (byte)Mathf.RoundToInt(Tired(BotAIManager.GetFieldingTeamPitcher()) * 100f), ReadyAt, Windup());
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
            using var writer = new FastBufferWriter(24, Allocator.Temp);
            writer.WriteValueSafe(PitchProtocol.State);
            writer.WriteValueSafe((byte)told.stage);
            writer.WriteValueSafe(told.holder);
            writer.WriteValueSafe(told.tired);
            writer.WriteValueSafe((byte)Mathf.Min(255, Mathf.CeilToInt(SecondsToWait * 10f))); // added later
            writer.WriteValueSafe((byte)(PitchProtocol.ByButton | PitchProtocol.LongReach));    // added after that
            writer.WriteValueSafe((byte)told.windup);                                          // and after that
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
            if (holding && !BotIdentity.IsFakeClientId(pitcher.OwnerClientId)) FollowSwing();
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
            hand.Reset();
            windup = WindupStage.None;
            letGoFirst = false;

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
            hand.Reset();
            windup = WindupStage.None;
            if (held == null || held.Rigidbody == null) return;

            // The ball is in the middle of the blade, which would kick it away.
            if (player != null && player.Stick != null) BallAirCatchWatcher.PassThrower(held, player.Stick);
            held.Rigidbody.detectCollisions = true;
            held.Rigidbody.isKinematic = false;
        }

        private static Vector3 BallSpot(float ahead) => OnStick(pitcher.Stick, BALL_ON_STICK, ahead);

        // Where a ball at this place on the stick is so many seconds from now
        public static Vector3 OnStick(Stick stick, Vector3 place, float ahead)
        {
            Vector3 spot = stick.transform.TransformPoint(place);
            return BallManager.AboveGround(spot + stick.Rigidbody.GetPointVelocity(spot) * ahead);
        }

        private static void Carry()
        {
            ball.Rigidbody.MovePosition(BallSpot(Time.fixedDeltaTime));
            ball.Rigidbody.MoveRotation(pitcher.Stick.transform.rotation);
        }

        // ── A person's throw ─────────────────────────────────────────────────

        // Straight at home plate, or at the base they face.
        private static void FollowSwing()
        {
            if (SceneServer.IsRunning)
            {
                hand.Reset();
                windup = WindupStage.None;
                return;
            }
            int at = FacedBase();
            if (at != swingingAt)
            {
                hand.Reset();
                windup = WindupStage.None;
            }
            swingingAt = at;
            if (at != 0) windup = WindupStage.FacesBase;

            ulong id = pitcher.OwnerClientId;
            Grip grip = GripOf(id);
            HeldThrow.Ball now = hand.Step(grip, pitcher, BallSpot(0f), Quaternion.LookRotation(WayTo(at)));
            float effort = Pitching.Effort(hand.Swing.Speed.z);
            if (at != 0)
            {
                // A throw to a base needs no windup: the batter has nothing to do with it.
                if (now == HeldThrow.Ball.Thrown && Time.time - heldSince >= SETTLE_SECONDS) ThrowToBase(at, effort);
                return;
            }
            if (SecondsToWait > 0f)
            {
                windup = WindupStage.None;
                if (now == HeldThrow.Ball.Thrown) GameTips.TooSoon(id);
                return;
            }
            if (!WindUp(grip == Grip.Held, now)) return;

            float tired = Tired(id);
            var wild = new Vector2(Random.Range(-1f, 1f), Random.Range(-1f, 1f));
            Throw(Pitching.Target(hand.Swing.Goes, effort, tired, wild), Pitching.Speed(chosen[id], effort, tired), chosen[id], 1f);
        }

        // Nobody can throw a pitch by waving the stick about until the ball comes off it: one hold of the button is one
        // windup, which everyone sees, and the first swing after it has to be the throw. True when that is now.
        private static bool WindUp(bool button, HeldThrow.Ball now)
        {
            if (!button) letGoFirst = false;
            float since = Time.time - windupFrom;
            switch (windup)
            {
                case WindupStage.WindingUp:
                    if (since < DRAWS_BACK) hand.ForgetSwings();
                    if (now != HeldThrow.Ball.OnStick || hand.HasSwung) EndWindup(WindupStage.TooSoon, button);
                    else if (since >= Pitching.WindupSeconds) windup = WindupStage.Ready;
                    return false;

                case WindupStage.Ready:
                    if (now == HeldThrow.Ball.Thrown) return true;
                    if (now == HeldThrow.Ball.LetGo) EndWindup(WindupStage.NoSwing, button);
                    else if (hand.IsWasted || since >= Pitching.WindupSeconds + Pitching.ReadySeconds && !hand.Swing.IsUnderWay) EndWindup(WindupStage.Spent, button);
                    return false;

                default:
                    if (!button || letGoFirst || Time.time < nextWindup) return false;
                    hand.ForgetSwings();
                    windup = WindupStage.WindingUp;
                    windupFrom = Time.time;
                    return false;
            }
        }

        private static void EndWindup(WindupStage why, bool button)
        {
            windup = why;
            nextWindup = Time.time + WINDUP_PAUSE;
            letGoFirst = button;
            GameTips.WindUpFirst(pitcher.OwnerClientId);
        }

        // What everyone gets to see. The server's own throws come with a windup too.
        private static WindupStage Windup()
        {
            WindupStage its = holding ? windup : WindupStage.None;
            float left = throwsItselfAt - Time.time;
            if (its == WindupStage.Ready || Time.frameCount - throwsItself > 1 || left > BOT_WINDUP) return its;
            // If their own was ready until now, it doesn't start all over just before the ball comes.
            return told.windup != WindupStage.Ready && left > BOT_WINDUP - Pitching.WindupSeconds ? WindupStage.WindingUp : WindupStage.Ready;
        }

        // Called in every frame in which the server is going to throw the pitch itself, when this time is over.
        public static void ThrowsItselfIn(float seconds)
        {
            throwsItselfAt = Time.time + seconds;
            throwsItself = Time.frameCount;
        }

        private static Vector3 WayTo(int baseIdx)
        {
            Vector3 way = (baseIdx == 0 ? StrikeZoneShape.Center : BaseRunnerTracker.GetBasePosition(baseIdx)) - pitcher.PlayerBody.transform.position;
            way.y = 0f;
            return way;
        }

        // The base the pitcher faces: home plate (0) as long as nobody is on base.
        private static int FacedBase()
        {
            if (!BaseRunnerTracker.HasRunners) return 0;

            Vector3 facing = pitcher.PlayerBody.transform.forward;
            facing.y = 0f;
            int faced = 0;
            for (int i = 1; i < 4; i++)
                if (Vector3.Angle(facing, WayTo(i)) < Vector3.Angle(facing, WayTo(faced))) faced = i;
            return faced;
        }

        private static void ThrowToBase(int to, float effort)
        {
            // Nobody to get out there: the ball would only roll away, so they keep it.
            if (!BaseRunnerTracker.HasRunner(to))
            {
                GameTips.NobodyThere(pitcher.OwnerClientId);
                return;
            }

            Puck thrown = ball;
            Stick stick = pitcher.Stick;
            LetGo();
            BallManager.Server_GiveToFieldingTeam();
            BaseRunnerTracker.BeginPlay($"pickoff throw to {BaseRunnerTracker.GetBaseName(to)}", pickoff: true);
            BotAIManager.ThrowBall(thrown, stick, BaseRunnerTracker.GetBasePosition(to), Mathf.Lerp(PICKOFF_SLOW, PICKOFF_FAST, effort));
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
            Vector3 from = holding ? ball.Rigidbody.position + Vector3.up * OFF_THE_GROUND : BallManager.PitchStart;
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
    }
}
#endif

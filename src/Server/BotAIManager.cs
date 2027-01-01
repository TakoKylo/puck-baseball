#if !CLIENT_BUILD
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Minimal "stupid" AI for bot players.
    //
    // Batter AI:  when the current batter is a bot, swings the stick at the pitch with the same input a
    //             person has. Whether and where it hits the ball is luck.
    //
    // Fielder AI: the closest bot goes for the ball, another covers the base it is thrown to.
    //
    // Runner AI:  see BotAIManager.Runners.cs. Both feed movement inputs through
    //             PlayerBody/Movement so sprint, stamina, turning, drag, skate traction,
    //             and base touching stay on the normal path.
    public partial class BotAIManager : MonoBehaviour
    {
        // ── Field geometry ───────────────────────────────────────────────────
        private static readonly Vector3 PosHome = new Vector3( -0.257f, 0.150f,  0.253f);
        private static readonly Vector3 Pos1B   = new Vector3( -0.665f, 0.150f, 26.530f);
        private static readonly Vector3 Pos2B   = new Vector3(-27.081f, 0.150f, 27.071f);
        private static readonly Vector3 Pos3B   = new Vector3(-26.526f, 0.150f,  0.674f);

        private static Vector3 GetBasePos(int idx) => idx switch
        {
            0 => PosHome, 1 => Pos1B, 2 => Pos2B, 3 => Pos3B, _ => Pos1B
        };

        // Center-field direction in XZ from home plate (normalized)
        private static readonly Vector3 CenterFieldDir =
            new Vector3(-50.080f - (-0.257f), 0f, 50.080f - 0.253f).normalized;

        // ── Tuning ───────────────────────────────────────────────────────────
        private const float BOT_RUN_TURN_DEADZONE_DEG = 7f;
        private const float BOT_TURN_DEG_PER_SECOND = 79f;
        private const float BOT_RUN_SPRINT_MIN_STAMINA = 0.28f;
        private const float BOT_SWING_DECIDE = 0.22f;  // seconds before the ball is there
        private const float BOT_SWING_LEAD = 0.11f;    // the bat is square this long after the swing starts
        private const float BOT_SWING_FLICK = 0.06f;   // for the aim to get across, like a person's mouse
        private const float BOT_SWING_SECONDS = 0.4f;
        private const float BOT_SWING_FINISH = -60f;   // degrees across, for a right-hander
        private const float BOT_SWING_BEHIND = 0.2f;   // metres behind the middle of the zone the bat meets the ball
        private const float BOT_SWING_SPEED = 12f;     // rad/s
        private const float BOT_HIT_SPEED = 29.4f;
        private const float AUTO_PITCH_DELAY = 3f;
        private const float HUMAN_PITCHER_FALLBACK_DELAY = 15f; // pitch-clock auto-pitch deadline for human pitchers
        private static float lastPitchClockBroadcast = -1f;
        private const float PITCH_CLOCK_BROADCAST_INTERVAL = 0.25f;
        private const float LOCK_TICK       = 0.1f; // how often to refresh player lock states
        // Bot batter realism
        private const float BOT_SWING_ZONE_EDGE   = 1.1f;  // 1 is the frame, but a ball that touches it from outside is a strike too
        private const float BOT_SWING_ZONE_LIMIT  = 1.6f;  // normalized zone-radius beyond which bot always takes the pitch
        private const float BOT_SWING_CHASE_EDGE  = 0.60f; // chase probability at zone edge
        private const float BOT_BASE_MISS_RATE    = 0.20f; // miss chance for dead-center pitch
        private const float BOT_EDGE_MISS_EXTRA   = 0.35f; // added miss chance at zone limit
        private const float BOT_AVERAGE_PITCH     = 1.5f;  // how hard to hit a bot's pitch is on average, see HardToHit
        private const float BOT_HIT_ANGLE_VARIANCE = 38f;  // ±deg horizontal spray
        private const float BOT_HIT_LOFT_MIN      = -0.08f; // grounder loft
        private const float BOT_HIT_LOFT_MAX      =  0.42f; // fly-ball loft
        private const float BOT_HIT_SPEED_MIN_MULT = 0.70f;
        private const float BOT_HIT_SPEED_MAX_MULT = 1.15f;
        private const float PITCHER_HIT_PROTECT_SECONDS = 0.7f;
        private const float BOT_FIELDER_RESELECT_SECONDS = 0.35f;
        private const float BOT_FIELDER_ARRIVE_DIST = 2.3f;
        private const float BOT_FIELDING_DURATION = 0.32f;
        private const float BOT_FIELDING_CONTACT_RADIUS = 1.45f;
        private const float BOT_FIELDING_STICK_SPEED = 28f;
        private const float BOT_FIELDING_BACKUP_DIST = 1.0f;
        private const float BOT_FIELDING_FOLLOW_THROUGH_DIST = 1.7f;
        private const float BOT_FIELDER_MAX_PREDICT_SECONDS = 8f;
        private const float BOT_FIELDER_GROUND_Y = 0.4f;
        private const float BOT_FIELDER_REACH_Y = 2.2f;
        private const float BOT_FIELDER_REACH_SECONDS = 0.2f;
        private const float BOT_FIELDER_THROW_AIM_HEIGHT = 0.45f;
        private const float BOT_FIELDER_THROW_SPIN = 22f;
        private const float BOT_FIELDER_RELEASE_DIST = 1.3f;
        private const float BOT_FIELDER_COVER_RESELECT_SECONDS = 0.75f;
        private const float BOT_FIELDER_COVER_ARRIVE_DIST = 1.2f;
        private const float BOT_FIELDER_RECEIVE_DIST = 2.4f;
        private const float HUMAN_COVER_DIST = 4f;          // a person this close to the base covers it
        private const float ON_THE_WAY = 3f;                // m/s; one who comes slower than that is just walking about
        private const float NOBODY = 99f;                   // seconds, for a base that nobody covers
        private const float RELAY_GAIN = 8f;                // metres closer to the mound, or it isn't worth it
        private const float RELAY_SPEED = 22f;              // m/s; easy to take
        private const float PICKOFF_DELAY = 1.2f;           // bot pitcher looks at the runners
        private const float PICKOFF_CHANCE = 0.12f;         // ... and throws, per pitch
        private const int   MOUND = -2, RELAY = -3;         // BotDefensivePlay.BaseIndex

        // ── State ────────────────────────────────────────────────────────────
        private static bool  swingFired     = false;
        private static float prePitchTimer  = 0f;
        private static ulong? timedPitcher; // whose time that is
        private static bool  pickoffConsidered = false;
        private static float pitchSpeed, pitchSpeedBefore; // of this pitch and the last one
        private static float throwArrives = 0f;
        private static float pitcherHitProtectUntil = -1f;
        private static ulong activeBotFielderId = ulong.MaxValue;
        private static ulong activeCoverFielderId = ulong.MaxValue;
        private static float nextFielderSelectTime = 0f;
        private static float nextCoverSelectTime = 0f;
        private        float lockTimer      = 0f;
        private static BotSwingState activeBotSwing = null;
        private static BotFieldingState activeBotFielding = null;
        private static readonly HashSet<ulong> missingStick = new HashSet<ulong>(); // at the last look

        private static readonly HashSet<ulong> fielderBotsWithInput
            = new HashSet<ulong>();

        private sealed class BotSwingState
        {
            public Player Batter;
            public Puck Ball;
            public float Down;      // the aim that gets the bat to the height of the ball
            public float Elapsed;   // since the swing started, negative before that
            public bool RegisteredHit;
            public bool WillMiss;
        }

        private sealed class BotFieldingState
        {
            public Player Fielder;
            public Stick Stick;
            public Puck Ball;
            public Vector3 StartBlade;
            public Vector3 BallPoint;
            public Vector3 FinishBlade;
            public float Elapsed;
            public bool RegisteredTouch;
            public bool ThrowApplied;
            public BotDefensivePlay PlannedPlay;
        }

        private struct BotDefensivePlay
        {
            public bool HasTarget;
            public Vector3 Target;
            public int BaseIndex;
            public ulong RunnerId;
            public string Reason;
            public float Score;
            public bool IsForce;      // the ball at the base is enough, nobody has to tag
            public float ThrowSeconds;
            public float CoverSeconds; // until a second fielder is there
            public float Speed;       // m/s
        }

        private static BotAIManager instance;
        private static bool initialized = false;

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballBotAIManager");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BotAIManager>();

            ModeEvents.Subscribe<GameStateChanged>(OnPhaseChanged);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                ModeEvents.Unsubscribe<GameStateChanged>(OnPhaseChanged);
            }
            catch { }

            ClearAllRunnerMovement();
            ClearAllFielderMovement();
            swingFired = false;
            missingStick.Clear();
            ClearActiveBotSwing(resetStick: true);

            if (instance != null)
            {
                BaseballMode.Discard(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager shutdown");
        }

        private static void OnPhaseChanged(GameStateChanged msg)
        {
            if (!PuckApiCompat.TryGetGamePhaseChange(msg, out _, out var phase)) return;
            if (phase == GamePhase.FaceOff || phase == GamePhase.Warmup)
            {
                ClearAllRunnerMovement();
                ClearAllFielderMovement();
                swingFired    = false;
                prePitchTimer = 0f;
                pitcherHitProtectUntil = -1f;
                ClearActiveBotSwing(resetStick: true);
            }
        }

        // ── Public API ───────────────────────────────────────────────────────

        // Called by StrikeZone.OnPitchFired so each new pitch resets both swing and pitch timer.
        public static void OnPitchFired(float speed)
        {
            pitchSpeedBefore = pitchSpeed;
            pitchSpeed    = speed;
            swingFired    = false;
            prePitchTimer = 0f;
            pitcherHitProtectUntil = -1f;
            ClearActiveBotSwing(resetStick: true);
        }

        public static void OnBattedBallHit()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            ulong? pitcherId = GetFieldingTeamPitcher();
            if (!pitcherId.HasValue) return;
            if (!BotIdentity.IsFakeClientId(pitcherId.Value)) return;

            pitcherHitProtectUntil = Time.time + PITCHER_HIT_PROTECT_SECONDS;
            Player pitcher = GetPlayerByClientId(pitcherId.Value);
            if (pitcher == null) return;

            SetPlayerLocked(pitcher, true, keepStickFree: false);
            ZeroPlayerMotion(pitcher);
        }

        // ── Per-frame ─────────────────────────────────────────────────────────

        public static void ClearAllFielderMovement()
        {
            ClearActiveBotFielding(resetStick: true);
            foreach (ulong id in fielderBotsWithInput)
                ClearRunnerInput(id, stop: false);

            fielderBotsWithInput.Clear();
            activeBotFielderId = ulong.MaxValue;
            activeCoverFielderId = ulong.MaxValue;
            throwArrives = 0f;
            nextFielderSelectTime = 0f;
            nextCoverSelectTime = 0f;
        }

        private void Update()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            // Refresh lock states at 10 Hz (cheap enough, visual-only effect)
            lockTimer += Time.deltaTime;
            if (lockTimer >= LOCK_TICK)
            {
                lockTimer = 0f;
                UpdatePlayerLocks();
            }

            CheckAutoPitch();
            CheckBotBatterSwing();
        }

        private void FixedUpdate()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            UpdatePitcherHitProtection();
            if (activeBotSwing == null)
                HoldBotBatterReadyPose();
            UpdateBotSwing(Time.fixedDeltaTime);
            UpdateBotFielders();
            UpdateBotRunners();
        }

        // ── Centralized lock system ───────────────────────────────────────────
        private static bool IsMatchActive()
        {
            var gm = Managers.Game;
            return gm != null && gm.Phase != GamePhase.Warmup;
        }
        // Rules:
        //   Runners        → always free, so they can lead off and run; how far is up to BaseRunnerTracker
        //   Bench (batting team, not runner, not batter) → always locked, on their seats
        //   Batter         → locked in the box until they hit the ball (BattingServer)
        //   Fielders       → humans always free, so they can shift and cover bases for a pickoff;
        //                    bots locked unless the ball is in play
        // Sticks are for the batter and the fielders only.
        private static void UpdatePlayerLocks()
        {
            if (!IsMatchActive()) return; // don't freeze anyone during warmup/position select

            // Ball is "active" once the pitch is live (Pitching), during a foul
            // arc, or during InPlay. Including IsPitchActive lets human fielders
            // start reacting the moment the pitch is thrown instead of waiting for
            // contact — players in the multiplayer test reported being locked in
            // place during the pitch itself.
            bool ballActive = StrikeZone.IsPitchActive
                           || FoulDetector.BallInPlay
                           || GameStateManager.CurrentState == BaseballState.InPlay;

            ulong pitcherId = GetFieldingTeamPitcher() ?? ulong.MaxValue;

            foreach (var player in PuckPlayers.All)
            {
                if (player?.PlayerBody == null) continue;

                bool isRunner  = BaseRunnerTracker.IsLiveRunner(player.OwnerClientId)
                              || BaseRunnerTracker.IsAirborneBatter(player.OwnerClientId);
                bool isBatter  = BatterManager.IsBatter(player.OwnerClientId);
                bool isFielder = player.Team == InningManager.FieldingTeam;
                bool isProtectedPitcher = player.OwnerClientId == pitcherId
                                       && BotIdentity.IsFakeClientId(player.OwnerClientId)
                                       && IsPitcherHitProtected();
                bool isBench   = player.Team == InningManager.BattingTeam
                               && !isBatter && !isRunner;
                if (isBench) BatterManager.KeepOnBench(player);

                bool shouldLock;
                if (isRunner)        shouldLock = false;
                else if (isBench)    shouldLock = true;                         // always frozen
                else if (isBatter)   shouldLock = BattingServer.IsHeld(player.OwnerClientId);
                else if (isProtectedPitcher) shouldLock = true;                  // absorb immediate batted-ball impulse
                else if (isFielder)  shouldLock = !ballActive
                                               && BotIdentity.IsFakeClientId(player.OwnerClientId)
                                               && !(PitchRecorder.IsRecording && player.OwnerClientId == PitchRecorder.RecordingPitcherClientId)
                                               && !(PitchRecorder.IsPlaying   && player.OwnerClientId == PitchRecorder.PlaybackPitcherClientId);
                else                 shouldLock = true;

                bool keepStickFree = isBatter
                                  || (isFielder && !BotIdentity.IsFakeClientId(player.OwnerClientId))
                                  || PitchingServer.HasBall(player.OwnerClientId);

                // PlaySequence drives body+stick as kinematic via MovePosition/MoveRotation.
                // SetPlayerLocked unconditionally clears isKinematic before freeze/unfreeze,
                // which causes the pitcher to drop under physics every 0.1s, breaking playback.
                if (PitchRecorder.IsPlaying && player.OwnerClientId == PitchRecorder.PlaybackPitcherClientId)
                    continue;

                SetPlayerLocked(player, shouldLock, keepStickFree);
                if (isProtectedPitcher)
                    ZeroPlayerMotion(player);

                if (isBench || BaseRunnerTracker.TryGetRunnerLastBase(player.OwnerClientId, out int on) && on > 0)
                {
                    if (player.Stick != null) BatterManager.TakeStick(player.OwnerClientId);
                }
                else if (!isRunner)
                {
                    GiveMissingStick(player);
                }
            }
        }

        // Twice in a row without one: it isn't just that the game is still spawning it.
        private static void GiveMissingStick(Player player)
        {
            ulong id = player.OwnerClientId;
            if (player.Stick != null && !BatterManager.IsSticklessRunner(id))
            {
                missingStick.Remove(id);
                return;
            }
            if (missingStick.Add(id)) return;
            missingStick.Remove(id);
            BatterManager.RestoreStickForPlayerId(id);
        }

        private static void SetPlayerLocked(Player player, bool locked, bool keepStickFree)
        {
            if (player?.PlayerBody == null) return;

            var body = player.PlayerBody;
            Stick stick = player.Stick;
            bool targetStickLocked = locked && !keepStickFree;
            bool hasBodyRb = body.Rigidbody != null;
            bool hasStick = stick?.Rigidbody != null;
            bool bodyLocked = !hasBodyRb || body.Rigidbody.constraints == RigidbodyConstraints.FreezeAll;
            bool stickLocked = !hasStick || stick.Rigidbody.constraints == RigidbodyConstraints.FreezeAll;
            bool bodyKinematic = hasBodyRb && body.Rigidbody.isKinematic;
            bool stickKinematic = hasStick && stick.Rigidbody.isKinematic;

            if (!bodyKinematic && !stickKinematic && bodyLocked == locked && stickLocked == targetStickLocked)
                return;

            if (hasBodyRb)
                body.Rigidbody.isKinematic = false;
            if (hasStick)
                stick.Rigidbody.isKinematic = false;

            if (locked)
            {
                body.Server_Freeze();
                if (targetStickLocked)
                    stick?.Server_Freeze();
                else
                    stick?.Server_Unfreeze();
            }
            else
            {
                body.Server_Unfreeze();
                stick?.Server_Unfreeze();
            }
        }

        private static bool IsPitcherHitProtected()
        {
            return Time.time < pitcherHitProtectUntil;
        }

        private static void UpdatePitcherHitProtection()
        {
            if (!IsPitcherHitProtected()) return;

            ulong? pitcherId = GetFieldingTeamPitcher();
            if (!pitcherId.HasValue) return;
            if (!BotIdentity.IsFakeClientId(pitcherId.Value)) return;

            Player pitcher = GetPlayerByClientId(pitcherId.Value);
            if (pitcher == null) return;

            SetPlayerLocked(pitcher, true, keepStickFree: false);
            ZeroPlayerMotion(pitcher);
        }

        private static void ZeroPlayerMotion(Player player)
        {
            Rigidbody bodyRb = player?.PlayerBody?.Rigidbody;
            if (bodyRb != null)
            {
                bodyRb.linearVelocity = Vector3.zero;
                bodyRb.angularVelocity = Vector3.zero;
            }

            Rigidbody stickRb = player?.Stick?.Rigidbody;
            if (stickRb != null)
            {
                stickRb.linearVelocity = Vector3.zero;
                stickRb.angularVelocity = Vector3.zero;
            }
        }

        private static void CheckAutoPitch()
        {
            // Also waits for the ball to come back after a foul or a play
            if (GameStateManager.CurrentState != BaseballState.PrePitch || !BallManager.IsBallLive || InningManager.GameOver)
            {
                prePitchTimer = 0f;
                pickoffConsidered = false;
                BroadcastPitchClock(0, visible: false);
                return;
            }

            ulong? pitcherId = GetFieldingTeamPitcher();
            if (!pitcherId.HasValue)
            {
                BroadcastPitchClock(0, visible: false);
                return;
            }

            // Whoever takes the mound has all of it. With what was left of somebody else's, a bot threw at once and
            // nobody saw it coming.
            if (pitcherId != timedPitcher)
            {
                timedPitcher = pitcherId;
                prePitchTimer = 0f;
            }

            bool isBotPitcher = BotIdentity.IsFakeClientId(pitcherId.Value);

            // Bot pitcher uses a short auto-pitch delay. Human pitcher always runs the
            // pitch clock — auto-pitches at HUMAN_PITCHER_FALLBACK_DELAY so the game
            // can't stall on an idle player, and broadcasts the countdown to clients
            // so the human sees how long they have left.
            float delay = isBotPitcher ? AUTO_PITCH_DELAY : HUMAN_PITCHER_FALLBACK_DELAY;
            prePitchTimer += Time.deltaTime;
            if (PitchingServer.SecondsToWait > 0f) delay = Mathf.Max(delay, prePitchTimer + PitchingServer.SecondsToWait);

            if (isBotPitcher && BotPitcherChecksRunners(pitcherId.Value)) return;

            if (!isBotPitcher)
            {
                int remaining = Mathf.Clamp(Mathf.CeilToInt(delay - prePitchTimer), 0, 255);
                BroadcastPitchClock((byte)remaining, visible: true);
            }
            else
            {
                BroadcastPitchClock(0, visible: false);
            }

            PitchingServer.ThrowsItselfIn(delay - prePitchTimer);
            if (isBotPitcher) PitchingServer.MoveBotArm(pitcherId.Value, delay - prePitchTimer);

            if (prePitchTimer >= delay)
            {
                prePitchTimer = 0f;
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: auto-pitching (botPitcher={isBotPitcher})");
                BroadcastPitchClock(0, visible: false);
                if (!PitchRecorder.Server_PlayRecordedPitch(pitcherId.Value))
                    PitchingServer.Server_BotPitch();
            }
        }

        // Now and then a bot pitcher throws to a base with a lead runner, if someone is there to take the ball.
        private static bool BotPitcherChecksRunners(ulong pitcherId)
        {
            if (PitchRecorder.IsPlaying || !BaseRunnerTracker.HasRunners || SceneServer.IsRunning) return false;

            if (pickoffConsidered || prePitchTimer < PICKOFF_DELAY) return false;
            pickoffConsidered = true;

            Player pitcher = GetPlayerByClientId(pitcherId);
            if (pitcher?.Stick == null || BallManager.CurrentBall?.Rigidbody == null) return false;
            foreach (ulong id in BaseRunnerTracker.GetLiveRunners())
            {
                if (BaseRunnerTracker.IsOnOwnBase(id) || !BaseRunnerTracker.TryGetRunnerLastBase(id, out int last)) continue;
                if (CoverSeconds(GetBasePos(last), pitcher) > 0f || UnityEngine.Random.value > PICKOFF_CHANCE) continue;

                BallManager.Server_GiveToFieldingTeam();
                BaseRunnerTracker.BeginPlay($"pickoff throw to {BaseRunnerTracker.GetBaseName(last)}", pickoff: true);
                ThrowBall(BallManager.CurrentBall, pitcher.Stick, GetBasePos(last));
                return true;
            }
            return false;
        }

        // Pushes the current pitch-clock state to every client. Throttled to
        // PITCH_CLOCK_BROADCAST_INTERVAL so it doesn't flood the named-message
        // channel; the "hide" broadcast goes out at once when the pitch fires or
        // state leaves PrePitch, and only then. A client starts without a clock.
        private static void BroadcastPitchClock(byte remainingSeconds, bool visible)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            var messaging = NetworkManager.Singleton.CustomMessagingManager;
            if (messaging == null || !visible && lastPitchClockBroadcast < 0f) return;

            float now = Time.time;
            if (visible && lastPitchClockBroadcast >= 0f && now - lastPitchClockBroadcast < PITCH_CLOCK_BROADCAST_INTERVAL)
                return;
            lastPitchClockBroadcast = visible ? now : -1f;

            foreach (ulong clientId in NetworkManager.Singleton.ConnectedClientsIds)
            {
                using var writer = new Unity.Netcode.FastBufferWriter(2, Unity.Collections.Allocator.Temp);
                writer.WriteByte(visible ? (byte)1 : (byte)0);
                writer.WriteByte(remainingSeconds);
                messaging.SendNamedMessage(PitchClockProtocol.MessageName, clientId, writer);
            }
        }

        private static void UpdateBotFielders()
        {
            bool ballActive = FoulDetector.BallInPlay
                           || GameStateManager.CurrentState == BaseballState.InPlay;
            Puck ball = BallManager.CurrentBall;
            if (!ballActive || ball == null)
            {
                ClearAllFielderMovement();
                return;
            }

            if (activeBotFielding != null)
            {
                UpdateBotFielding(Time.fixedDeltaTime);
                return;
            }

            BotDefensivePlay projectedPlay = PlanDefensivePlay(ball.transform.position);
            TryReceiveThrow(ball);

            // Nobody chases a throw to a teammate, or a ball that is already where it should be.
            bool thrown = Time.time < throwArrives;
            if (thrown || !ShouldMoveBall(ball, projectedPlay))
            {
                if (activeBotFielderId != activeCoverFielderId) ClearRunnerInput(activeBotFielderId, stop: true);
                UpdateBaseCover(projectedPlay, thrown ? ulong.MaxValue : activeBotFielderId);
                return;
            }

            if (Time.time >= nextFielderSelectTime || !IsEligibleBotFielder(PuckPlayers.ByClientId(activeBotFielderId)))
            {
                ulong previous = activeBotFielderId;
                activeBotFielderId = SelectBestBotFielder(ball);
                nextFielderSelectTime = Time.time + BOT_FIELDER_RESELECT_SECONDS;

                if (previous != activeBotFielderId && previous != ulong.MaxValue)
                {
                    ClearRunnerInput(previous, stop: false);
                    fielderBotsWithInput.Remove(previous);
                }
            }

            if (activeBotFielderId == ulong.MaxValue)
            {
                ClearAllFielderMovement();
                return;
            }

            UpdateBaseCover(projectedPlay, activeBotFielderId);

            Player fielder = PuckPlayers.ByClientId(activeBotFielderId);
            if (!IsEligibleBotFielder(fielder))
            {
                ClearAllFielderMovement();
                return;
            }

            TimeToBall(fielder, ball, out Vector3 target, out _);
            float dist = FlatDistance(fielder.PlayerBody.transform.position, target);
            fielderBotsWithInput.Add(fielder.OwnerClientId);

            bool canReach = CanReachBall(fielder, ball);
            if (canReach || dist <= BOT_FIELDER_ARRIVE_DIST)
            {
                ClearRunnerInput(fielder, stop: true);
                if (canReach) StartBotFielding(fielder, ball);
                return;
            }

            Skate(fielder, target, stopThere: true);
        }

        // Now, or by the time the stick gets there
        private static bool CanReachBall(Player fielder, Puck ball)
        {
            Vector3 pos = ball.transform.position;
            if (pos.y > BOT_FIELDER_REACH_Y) return false;

            Vector3 way = ball.Rigidbody.linearVelocity * BOT_FIELDER_REACH_SECONDS;
            way.y = 0f;
            Vector3 toFielder = fielder.PlayerBody.transform.position - pos;
            toFielder.y = 0f;
            float along = way.sqrMagnitude < 0.01f ? 0f : Mathf.Clamp01(Vector3.Dot(toFielder, way) / way.sqrMagnitude);
            return (toFielder - way * along).magnitude <= BOT_FIELDER_ARRIVE_DIST;
        }

        // Seconds until this fielder can have the ball, and where: as soon as it is low enough to be
        // caught, or rolling. The ball has air drag but hardly slows down on the ground.
        private static float TimeToBall(Player fielder, Puck ball, out Vector3 where, out bool inTheAir)
        {
            where = ball.transform.position;
            inTheAir = false;
            if (ball.Rigidbody == null || ball.Rigidbody.isKinematic) return EstimateRun(fielder, where);

            PuckTrajectory flight = ball.PredictTrajectory(where, ball.Rigidbody.linearVelocity);
            bool landed = where.y < BOT_FIELDER_GROUND_Y;
            for (float time = 0f; time < BOT_FIELDER_MAX_PREDICT_SECONDS; time += 0.1f)
            {
                where = flight.GetPosition(time);
                landed |= where.y < BOT_FIELDER_GROUND_Y;
                if (!landed && where.y > BOT_FIELDER_REACH_Y) continue;
                if (TurnSeconds(fielder, where) + EstimateRun(fielder, where) > time) continue;
                inTheAir = !landed;
                return time;
            }
            return BOT_FIELDER_MAX_PREDICT_SECONDS + EstimateRun(fielder, where);
        }

        // Skaters turn slowly, and stand still until they roughly face the way they want to go.
        private static float TurnSeconds(Player player, Vector3 to)
        {
            Vector3 way = to - player.PlayerBody.transform.position;
            way.y = 0f;
            if (way.magnitude < 7f) return 0f;
            TurnTowards(player, way, out float angle);
            return Mathf.Max(0f, angle - 60f) / BOT_TURN_DEG_PER_SECOND;
        }

        private static ulong SelectBestBotFielder(Puck ball)
        {
            ulong bestId = ulong.MaxValue;
            float bestSeconds = float.MaxValue;

            foreach (var player in PuckPlayers.All)
            {
                if (!IsEligibleBotFielder(player)) continue;

                float seconds = TimeToBall(player, ball, out _, out _);
                // No changes for a few tenths, and whoever covers a base stays there unless he is
                // clearly the first at the ball.
                if (player.OwnerClientId == activeBotFielderId) seconds -= 0.3f;
                if (player.OwnerClientId == activeCoverFielderId) seconds += 0.8f;
                if (seconds >= bestSeconds) continue;

                bestSeconds = seconds;
                bestId = player.OwnerClientId;
            }

            return bestId;
        }

        // A fielder has the ball and there is nothing better to do with it than to keep it.
        private static bool ShouldMoveBall(Puck ball, BotDefensivePlay play)
        {
            // Caught, and still in the stick
            if (ball.Rigidbody == null || ball.Rigidbody.isKinematic) return false;
            if (!BaseRunnerTracker.DefenceHasBall()) return true;
            if (!play.HasTarget) return false;
            if (FlatDistance(ball.transform.position, play.Target) <= BaseRunnerTracker.BASE_RADIUS * 0.8f) return false;
            return IsWorthThrowing(play);
        }

        // Someone is there to take the ball, or it beats a runner who doesn't have to be tagged.
        // Anything else only rolls away.
        private static bool IsWorthThrowing(BotDefensivePlay play) =>
            play.CoverSeconds <= play.ThrowSeconds + 0.3f || (play.IsForce && play.Score >= 100f);

        // Bots catch a teammate's throw: a hockey stick would only deflect it.
        private static void TryReceiveThrow(Puck ball)
        {
            Rigidbody rb = ball.Rigidbody;
            if (rb == null || rb.isKinematic || rb.linearVelocity.magnitude < 8f) return;
            if (BallManager.PuckLastTouchedByTeam != InningManager.FieldingTeam) return;

            Vector3 ballPos = ball.transform.position;
            if (ballPos.y > 3f) return;
            foreach (var player in PuckPlayers.All)
            {
                if (player.OwnerClientId == BallManager.PuckLastTouchedByClientId || !IsEligibleBotFielder(player)) continue;
                Vector3 pos = player.PlayerBody.transform.position;
                if (player.Stick == null || FlatDistance(pos, ballPos) > BOT_FIELDER_RECEIVE_DIST) continue;

                Vector3 side = ballPos - pos;
                side.y = 0f;
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
                ball.transform.position = rb.position = BallManager.AboveGround(new Vector3(pos.x, 0.3f, pos.z) + side.normalized);
                BallManager.RegisterStickControl(player.Stick, "bot-receive");
                throwArrives = 0f;
                nextFielderSelectTime = 0f;
                return;
            }
        }

        private static void UpdateBaseCover(BotDefensivePlay play, ulong primaryFielderId)
        {
            if (!play.HasTarget || IsHumanCovering(play.Target))
            {
                ClearCoverFielder();
                return;
            }

            if (activeCoverFielderId == primaryFielderId)
                ClearCoverFielder();

            Player cover = PuckPlayers.ByClientId(activeCoverFielderId);
            if (Time.time >= nextCoverSelectTime || !IsEligibleBotFielder(cover))
            {
                ulong previous = activeCoverFielderId;
                activeCoverFielderId = SelectCoverFielder(play.Target, primaryFielderId);
                nextCoverSelectTime = Time.time + BOT_FIELDER_COVER_RESELECT_SECONDS;

                if (previous != activeCoverFielderId && previous != ulong.MaxValue)
                {
                    ClearRunnerInput(previous, stop: false);
                    fielderBotsWithInput.Remove(previous);
                }
            }

            if (activeCoverFielderId == ulong.MaxValue)
                return;

            cover = PuckPlayers.ByClientId(activeCoverFielderId);
            if (!IsEligibleBotFielder(cover))
            {
                ClearCoverFielder();
                return;
            }

            Vector3 target = play.Target;
            target.y = cover.PlayerBody.transform.position.y;
            float dist = Vector3.Distance(cover.PlayerBody.transform.position, target);
            fielderBotsWithInput.Add(cover.OwnerClientId);

            if (dist <= BOT_FIELDER_COVER_ARRIVE_DIST)
                ClearRunnerInput(cover, stop: true);
            else
                Skate(cover, target, stopThere: true);
        }

        private static bool IsHumanCovering(Vector3 target)
        {
            foreach (var player in PuckPlayers.All)
                if (player.PlayerBody != null && player.Team == InningManager.FieldingTeam
                    && !BotIdentity.IsFakeClientId(player.OwnerClientId)
                    && FlatDistance(player.PlayerBody.transform.position, target) <= HUMAN_COVER_DIST)
                    return true;
            return false;
        }

        // Until somebody can take a throw there. Bots run to a base that is needed. People only count if they
        // are there or on their way: a ball thrown to an empty base gives the runners everything.
        private static float CoverSeconds(Vector3 target, Player thrower)
        {
            float best = NOBODY;
            foreach (var player in PuckPlayers.All)
            {
                Rigidbody rb = player.PlayerBody != null ? player.PlayerBody.Rigidbody : null;
                if (player == thrower || rb == null || player.Team != InningManager.FieldingTeam) continue;
                Vector3 way = target - rb.position;
                way.y = 0f;
                float seconds;
                if (BotIdentity.IsFakeClientId(player.OwnerClientId))
                {
                    if (!IsEligibleBotFielder(player)) continue;
                    seconds = Mathf.Max(0f, way.magnitude - BaseRunnerTracker.BASE_RADIUS) / FIELD_SPEED;
                }
                else
                {
                    float left = Mathf.Max(0f, way.magnitude - HUMAN_COVER_DIST), coming = Vector3.Dot(rb.linearVelocity, way.normalized);
                    seconds = left <= 0f ? 0f : coming > ON_THE_WAY ? left / coming : NOBODY;
                }
                best = Mathf.Min(best, seconds);
            }
            return best;
        }

        private static ulong SelectCoverFielder(Vector3 target, ulong primaryFielderId)
        {
            ulong bestId = ulong.MaxValue;
            float bestDistSq = float.MaxValue;

            foreach (var player in PuckPlayers.All)
            {
                if (!IsEligibleBotFielder(player)) continue;
                if (player.OwnerClientId == primaryFielderId) continue;

                Vector3 delta = player.PlayerBody.transform.position - target;
                delta.y = 0f;
                float distSq = delta.sqrMagnitude;
                if (distSq >= bestDistSq) continue;

                bestDistSq = distSq;
                bestId = player.OwnerClientId;
            }

            return bestId;
        }

        private static void ClearCoverFielder()
        {
            if (activeCoverFielderId != ulong.MaxValue)
            {
                ClearRunnerInput(activeCoverFielderId, stop: false);
                fielderBotsWithInput.Remove(activeCoverFielderId);
            }

            activeCoverFielderId = ulong.MaxValue;
            nextCoverSelectTime = 0f;
        }

        // Where the ball is needed: the most advanced base where it can beat a runner, otherwise the one
        // where it comes least late.
        private static BotDefensivePlay PlanDefensivePlay(Vector3 ballPos)
        {
            BotDefensivePlay best = default;
            bool anyoneOff = false;
            Player thrower = NearestFielder(ballPos, null, out _);

            foreach (ulong id in BaseRunnerTracker.GetLiveRunners())
            {
                if (!TryGetSkater(id, out Player runner) || !BaseRunnerTracker.TryGetRunnerLastBase(id, out int last)) continue;

                int baseIdx;
                bool force = true;
                string reason;
                if (BaseRunnerTracker.TryGetForcedBase(id, out int forcedTo))
                {
                    baseIdx = forcedTo;
                    reason = "force";
                }
                else if (BaseRunnerTracker.MustTagUp(id))
                {
                    baseIdx = last;
                    reason = "double off";
                }
                else
                {
                    if (BaseRunnerTracker.IsOnOwnBase(id)) continue;
                    anyoneOff = true;
                    int next = (last + 1) % 4;
                    Vector3 towardsNext = (GetBasePos(next) - GetBasePos(last)).normalized;
                    float speed = Vector3.Dot(runner.PlayerBody.Rigidbody.linearVelocity, towardsNext);
                    bool ahead = Mathf.Abs(speed) > 1f ? speed > 0f : BaseRunnerTracker.GetProgress(id) % 1f > 0.5f;
                    baseIdx = ahead ? next : last;
                    force = false;
                    reason = "tag";
                }

                Vector3 target = GetBasePos(baseIdx);
                float throwSeconds = FlatDistance(ballPos, target) / FIELD_THROW_SPEED;
                float coverSeconds = CoverSeconds(target, thrower);
                float ready = 0.5f + (force ? throwSeconds : Mathf.Max(throwSeconds, coverSeconds));
                float spare = EstimateRun(runner, target) - ready;

                float importance = baseIdx switch { 0 => 30f, 3 => 20f, 2 => 10f, _ => 0f };
                float score = spare > 0.1f ? 100f + importance : spare * 10f;
                if (best.HasTarget && score <= best.Score) continue;

                best = new BotDefensivePlay
                {
                    HasTarget = true,
                    Target = target,
                    BaseIndex = baseIdx,
                    RunnerId = id,
                    Reason = $"{reason} {BaseRunnerTracker.GetBaseName(baseIdx)}",
                    Score = score,
                    IsForce = force,
                    ThrowSeconds = throwSeconds,
                    CoverSeconds = coverSeconds,
                    Speed = FIELD_THROW_SPEED
                };
            }

            // Until the ball is down the batter isn't a runner yet, but he is on his way to 1B.
            if (!best.HasTarget && FoulDetector.BallInPlay)
                best = new BotDefensivePlay { HasTarget = true, Target = Pos1B, BaseIndex = 1, RunnerId = ulong.MaxValue, Reason = "batter", IsForce = true, Speed = FIELD_THROW_SPEED };

            // Runners off their base but nobody to get out, or nobody there to do it: the ball back on the mound
            // ends the play. If the pitcher has left it, whoever is closest to it gets the ball.
            if ((!best.HasTarget || (!best.IsForce && best.Score < -15f)) && anyoneOff)
            {
                Vector3 target = BallManager.MoundPosition;
                float cover = CoverSeconds(target, thrower);
                bool covered = cover <= FlatDistance(ballPos, target) / RELAY_SPEED;
                if (!covered)
                {
                    Player relay = NearestFielder(target, thrower, out float off);
                    if (relay == null || off > FlatDistance(ballPos, target) - RELAY_GAIN) return default;
                    target = new Vector3(relay.PlayerBody.transform.position.x, target.y, relay.PlayerBody.transform.position.z);
                }
                best = new BotDefensivePlay
                {
                    HasTarget = true,
                    Target = target,
                    BaseIndex = covered ? MOUND : RELAY,
                    RunnerId = ulong.MaxValue,
                    Reason = "nobody to get out",
                    ThrowSeconds = FlatDistance(ballPos, target) / RELAY_SPEED,
                    CoverSeconds = covered ? cover : 0f,
                    Speed = RELAY_SPEED
                };
            }

            return best;
        }

        private static bool IsEligibleBotFielder(Player player)
        {
            if (player?.PlayerBody == null || player.PlayerInput == null) return false;
            if (!BotIdentity.IsFakeClientId(player.OwnerClientId)) return false;
            if (player.Team != InningManager.FieldingTeam) return false;
            if (BatterManager.CurrentBatterClientId == player.OwnerClientId) return false;
            if (PitchRecorder.IsPlaying && player.OwnerClientId == PitchRecorder.PlaybackPitcherClientId) return false;
            if (PitchRecorder.IsRecording && player.OwnerClientId == PitchRecorder.RecordingPitcherClientId) return false;
            if (PositionManager.GetPositionForPlayer(player) == BaseballPosition.Catcher) return false;

            ulong pitcherId = GetFieldingTeamPitcher() ?? ulong.MaxValue;
            if (player.OwnerClientId == pitcherId && IsPitcherHitProtected())
                return false;

            Rigidbody rb = player.PlayerBody.Rigidbody;
            return rb != null && !rb.isKinematic;
        }

        private static void StartBotFielding(Player fielder, Puck ball)
        {
            if (fielder?.Stick?.Rigidbody == null || ball == null) return;

            Stick stick = fielder.Stick;
            Vector3 ballPoint = ball.transform.position;
            Vector3 pushDir = new Vector3(
                ballPoint.x - fielder.PlayerBody.transform.position.x,
                0f,
                ballPoint.z - fielder.PlayerBody.transform.position.z);
            if (pushDir.sqrMagnitude < 0.001f)
                pushDir = new Vector3(fielder.PlayerBody.transform.forward.x, 0f, fielder.PlayerBody.transform.forward.z);
            if (pushDir.sqrMagnitude < 0.001f)
                pushDir = Vector3.forward;
            pushDir.Normalize();

            activeBotFielding = new BotFieldingState
            {
                Fielder = fielder,
                Stick = stick,
                Ball = ball,
                StartBlade = ballPoint - pushDir * BOT_FIELDING_BACKUP_DIST,
                BallPoint = ballPoint,
                FinishBlade = ballPoint + pushDir * BOT_FIELDING_FOLLOW_THROUGH_DIST,
                Elapsed = 0f,
                RegisteredTouch = false,
                ThrowApplied = false,
                PlannedPlay = default
            };

            ClearRunnerInput(fielder, stop: true);
            stick.Rigidbody.isKinematic = true;
            stick.Rigidbody.constraints = RigidbodyConstraints.None;
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {fielder.Username} fielding puck");
        }

        // A bot has the ball and will throw it in a moment.
        public static bool HasBall => activeBotFielding != null && activeBotFielding.RegisteredTouch;

        // Somebody else has the ball now.
        public static void StopFielding()
        {
            if (activeBotFielding == null) return;
            ClearActiveBotFielding(resetStick: true);
            nextFielderSelectTime = 0f;
        }

        private static void UpdateBotFielding(float dt)
        {
            BotFieldingState state = activeBotFielding;
            if (state == null) return;

            if (!IsEligibleBotFielder(state.Fielder)
                || state.Stick?.Rigidbody == null
                || state.Ball == null)
            {
                ClearActiveBotFielding(resetStick: true);
                return;
            }

            ClearRunnerInput(state.Fielder, stop: true);

            state.Elapsed += dt;
            float t = Mathf.Clamp01(state.Elapsed / BOT_FIELDING_DURATION);
            Vector3 currentBallPoint = state.Ball.transform.position;
            Vector3 pushDir = new Vector3(
                currentBallPoint.x - state.Fielder.PlayerBody.transform.position.x,
                0f,
                currentBallPoint.z - state.Fielder.PlayerBody.transform.position.z);
            if (pushDir.sqrMagnitude < 0.001f)
                pushDir = state.FinishBlade - state.StartBlade;
            pushDir.y = 0f;
            if (pushDir.sqrMagnitude < 0.001f)
                pushDir = Vector3.forward;
            pushDir.Normalize();

            Vector3 startBlade = currentBallPoint - pushDir * BOT_FIELDING_BACKUP_DIST;
            Vector3 finishBlade = currentBallPoint + pushDir * BOT_FIELDING_FOLLOW_THROUGH_DIST;
            Vector3 targetBlade = t < 0.45f
                ? Vector3.Lerp(startBlade, currentBallPoint, t / 0.45f)
                : Vector3.Lerp(currentBallPoint, finishBlade, (t - 0.45f) / 0.55f);

            // Once he has the ball he holds on to it until he throws.
            if (state.RegisteredTouch)
                state.Ball.Rigidbody.linearVelocity = Vector3.zero;
            else
                DriveStickBladeKinematic(
                    state.Stick,
                    targetBlade,
                    Quaternion.LookRotation(pushDir, Vector3.up),
                    BOT_FIELDING_STICK_SPEED * dt);

            if (!state.RegisteredTouch
                && Vector3.Distance(state.Stick.BladeHandlePosition, state.Ball.transform.position) <= BOT_FIELDING_CONTACT_RADIUS)
            {
                state.RegisteredTouch = true;
                if (BallAirCatchWatcher.TryBotCatch(state.Stick, state.Ball))
                {
                    ClearActiveBotFielding(resetStick: true);
                    ClearCoverFielder();
                    nextFielderSelectTime = 0f;
                    return;
                }

                state.PlannedPlay = PlanDefensivePlay(state.Ball.transform.position);
                BallManager.RegisterStickControl(state.Stick, "bot-field");
                state.Ball.Rigidbody.linearVelocity = Vector3.zero;
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {state.Fielder.Username} fielded puck");
            }

            if (state.Elapsed >= BOT_FIELDING_DURATION)
            {
                if (state.RegisteredTouch && !state.ThrowApplied)
                {
                    ExecuteBotFielderThrow(state);
                    state.ThrowApplied = true;
                }

                ClearActiveBotFielding(resetStick: true);
                nextFielderSelectTime = 0f;
            }
        }

        private static void ExecuteBotFielderThrow(BotFieldingState state)
        {
            if (state?.Ball?.Rigidbody == null || state.Stick == null) return;
            if (!state.PlannedPlay.HasTarget || !IsWorthThrowing(state.PlannedPlay)) return;

            float speed = ThrowBall(state.Ball, state.Stick, state.PlannedPlay.Target, state.PlannedPlay.Speed);
            if (speed <= 0f) return;

            int baseIdx = state.PlannedPlay.BaseIndex;
            string targetName = baseIdx >= 0 ? BaseRunnerTracker.GetBaseName(baseIdx) : baseIdx == MOUND ? "the mound" : "a teammate";
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {state.Fielder.Username} throws to {targetName} ({state.PlannedPlay.Reason}) speed={speed:F1}");
        }

        // Throws so that the ball comes down at the target. Returns the speed, or 0 if it is already there.
        public static float ThrowBall(Puck ball, Stick stick, Vector3 target, float speed = FIELD_THROW_SPEED)
        {
            PitchingServer.LetGo();
            Rigidbody rb = ball.Rigidbody;
            Vector3 aimPoint = target + Vector3.up * BOT_FIELDER_THROW_AIM_HEIGHT;
            if ((aimPoint - ball.transform.position).sqrMagnitude < 0.01f) return 0f;

            // Release it on the side it is going to, or it would hit the thrower.
            Vector3 body = stick.Player.PlayerBody.transform.position;
            Vector3 side = target - body;
            side.y = 0f;
            Vector3 release = body + side.normalized * BOT_FIELDER_RELEASE_DIST;
            release.y = Mathf.Max(body.y, 0f) + 0.7f;
            Vector3 delta = aimPoint - release;

            float seconds = delta.magnitude / speed;
            Vector3 velocity = BallManager.VelocityTo(delta, seconds, rb.linearDamping);

            BallAirCatchWatcher.PassThrower(ball, stick);
            rb.isKinematic = false;
            rb.constraints = RigidbodyConstraints.None;
            ball.transform.position = release;
            rb.position = release;
            rb.linearVelocity = velocity;
            rb.angularVelocity = Vector3.Cross(Vector3.up, delta).normalized * BOT_FIELDER_THROW_SPIN;
            BallManager.RegisterStickControl(stick, "bot-throw", thrown: true);
            throwArrives = Time.time + seconds + 0.15f;
            return velocity.magnitude;
        }

        public static ulong? GetFieldingTeamPitcher()
        {
            foreach (var player in PuckPlayers.All)
            {
                if (player == null) continue;
                if (player.Team != InningManager.FieldingTeam) continue;
                if (PositionManager.GetPositionForPlayer(player) == BaseballPosition.Pitcher)
                    return player.OwnerClientId;
            }
            return null;
        }

        private static void CheckBotBatterSwing()
        {
            if (swingFired) return;
            if (activeBotSwing != null) return;
            if (!StrikeZone.IsPitchActive) return;
            if (!BatterManager.CurrentBatterClientId.HasValue) return;

            ulong batterId = BatterManager.CurrentBatterClientId.Value;
            if (!BotIdentity.IsFakeClientId(batterId)) return;

            var ball = BallManager.CurrentBall;
            if (ball == null) return;

            if (!TryPredictBotSwingContact(ball, out Vector3 contactPoint, out float timeToContact)) return;

            // ── Pitch recognition ───────────────────────────────────────────
            // Where it seems to go: 0 is the middle of the zone, 1 its edge
            Vector2 at = StrikeZoneShape.Fractions(contactPoint);
            float pitchDist = Mathf.Max(Mathf.Abs(at.x), Mathf.Abs(at.y));

            // Too far outside — take the pitch
            if (pitchDist > BOT_SWING_ZONE_LIMIT)
            {
                swingFired = true;
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot takes ball outside zone (pitchDist={pitchDist:F2})");
                return;
            }

            // Borderline — only chase sometimes
            if (pitchDist > BOT_SWING_ZONE_EDGE)
            {
                float chaseChance = Mathf.Lerp(BOT_SWING_CHASE_EDGE, 0f,
                    (pitchDist - BOT_SWING_ZONE_EDGE) / (BOT_SWING_ZONE_LIMIT - BOT_SWING_ZONE_EDGE));
                if (UnityEngine.Random.value > chaseChance)
                {
                    swingFired = true;
                    Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot lays off borderline pitch (pitchDist={pitchDist:F2})");
                    return;
                }
            }

            // Decide whether this swing will make contact
            float missChance = Mathf.Lerp(BOT_BASE_MISS_RATE, BOT_BASE_MISS_RATE + BOT_EDGE_MISS_EXTRA,
                Mathf.Clamp01(at.magnitude / BOT_SWING_ZONE_LIMIT)) * HardToHit();
            bool willMiss = UnityEngine.Random.value < missChance;

            swingFired = true;

            Player batter = PuckPlayers.ByClientId(batterId);
            if (batter?.Stick?.Rigidbody == null)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BotAIManager: bot batter has no stick to swing");
                return;
            }

            StartBotSwing(batter, ball, contactPoint, timeToContact, willMiss);
        }

        // A fast pitch, one that breaks and another speed than the pitch before all make bots miss more often.
        private static float HardToHit()
        {
            float fast = Mathf.InverseLerp(16f, 33f, pitchSpeed);
            float change = pitchSpeedBefore > 0f ? Mathf.Abs(pitchSpeed - pitchSpeedBefore) / 10f : 0f;
            return Mathf.Lerp(0.75f, 1.45f, fast) * (1f + 0.5f * change) * (0.8f + 0.45f * PitchingServer.BreakSize) / BOT_AVERAGE_PITCH;
        }

        private static void HoldBotBatterReadyPose()
        {
            if (!BatterManager.CurrentBatterClientId.HasValue) return;
            ulong batterId = BatterManager.CurrentBatterClientId.Value;
            if (!BotIdentity.IsFakeClientId(batterId)) return;
            if (GameStateManager.CurrentState != BaseballState.PrePitch && !StrikeZone.IsPitchActive) return;

            Player batter = GetPlayerByClientId(batterId);
            Stick stick = batter?.Stick;
            if (stick?.Rigidbody == null) return;

            SetPlayerLocked(batter, true, keepStickFree: true);
            ReleaseStickPhysics(stick);
            ApplyBotBatterStickInput(batter, Batting.Ready(batter.Handedness));
        }

        private static Player GetPlayerByClientId(ulong clientId)
        {
            return PuckPlayers.ByClientId(clientId);
        }

        private static void ClearActiveBotSwing(bool resetStick)
        {
            Rigidbody rb = resetStick ? activeBotSwing?.Batter?.Stick?.Rigidbody : null;
            if (rb != null)
            {
                rb.isKinematic = false;
                rb.constraints = RigidbodyConstraints.None;
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            activeBotSwing = null;
        }

        private static void ClearActiveBotFielding(bool resetStick)
        {
            if (resetStick && activeBotFielding?.Stick?.Rigidbody != null)
            {
                Rigidbody rb = activeBotFielding.Stick.Rigidbody;
                rb.isKinematic = false;
                rb.constraints = RigidbodyConstraints.None;
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }

            activeBotFielding = null;
        }

        private static void StartBotSwing(Player batter, Puck ball, Vector3 contactPoint, float timeToContact, bool willMiss)
        {
            activeBotSwing = new BotSwingState
            {
                Batter = batter,
                Ball = ball,
                Down = DownTo(contactPoint.y),
                Elapsed = BOT_SWING_LEAD - timeToContact,
                WillMiss = willMiss,
            };
            // Too early or too late
            if (willMiss) activeBotSwing.Elapsed += UnityEngine.Random.Range(0.06f, 0.1f) * (UnityEngine.Random.value < 0.5f ? 1f : -1f);

            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {batter.Username} starts swing at {contactPoint} ttc={timeToContact:F2} willMiss={willMiss}");
            // A swinging strike if the ball gets past him, wherever it was
            StrikeZone.RecordSwing(batter.Username.ToString(), BOT_SWING_SPEED);
        }

        private static void UpdateBotSwing(float dt)
        {
            BotSwingState swing = activeBotSwing;
            if (swing == null) return;

            Stick stick = swing.Batter != null ? swing.Batter.Stick : null;
            if (stick?.Rigidbody == null)
            {
                ClearActiveBotSwing(resetStick: false);
                return;
            }

            swing.Elapsed += dt;
            ReleaseStickPhysics(stick);
            float hand = swing.Batter.Handedness == PlayerHandedness.Left ? -1f : 1f;
            Vector2 ready = Batting.Ready(swing.Batter.Handedness);
            ApplyBotBatterStickInput(swing.Batter, Vector2.Lerp(ready, new Vector2(swing.Down, BOT_SWING_FINISH * hand), swing.Elapsed / BOT_SWING_FLICK));

            if (StrikeZone.IsPitchActive && !swing.RegisteredHit && !swing.WillMiss && swing.Ball != null
                && StrikeZoneShape.ToLocal(swing.Ball.transform.position).z <= -BOT_SWING_BEHIND)
            {
                swing.RegisteredHit = true;
                ApplyBotHit(swing);
            }
            if (swing.Elapsed >= BOT_SWING_SECONDS) ClearActiveBotSwing(resetStick: true);
        }

        // Degrees to aim down for a bat that is this high at the plate. The aim is where the stick's end
        // goes, and that stays above the ground.
        private static float DownTo(float height)
        {
            const float HANDS = 1.5f, STICK = 2.5f, OUT = 1.5f; // metres: up, long, and from the hands to the ball
            float down = Mathf.Asin(Mathf.Clamp((HANDS - height) / OUT, -0.5f, 0.85f));
            if (Mathf.Sin(down) * STICK > HANDS) down = Mathf.Acos(HANDS / STICK / Mathf.Tan(down));
            return down * Mathf.Rad2Deg;
        }

        private static void ReleaseStickPhysics(Stick stick)
        {
            if (stick?.Rigidbody == null) return;
            stick.Rigidbody.isKinematic = false;
            stick.Rigidbody.constraints = RigidbodyConstraints.None;
            stick.Server_Unfreeze();
        }

        private static Vector2 ClampStickAngle(PlayerInput input, Vector2 angle)
        {
            return new Vector2(
                Mathf.Clamp(angle.x, input.MinimumStickRaycastOriginAngle.x, input.MaximumStickRaycastOriginAngle.x),
                Mathf.Clamp(angle.y, input.MinimumStickRaycastOriginAngle.y, input.MaximumStickRaycastOriginAngle.y));
        }

        private static void ApplyBotBatterStickInput(Player batter, Vector2 angle)
        {
            var input = batter?.PlayerInput;
            if (input == null) return;

            input.StickRaycastOriginAngleInput.ServerValue = ClampStickAngle(input, angle);
            input.BladeAngleInput.ServerValue = 0;
            input.LookInput.ServerValue = false;
            input.TrackInput.ServerValue = false;
            input.ExtendLeftInput.ServerValue = false;
            input.ExtendRightInput.ServerValue = false;
        }

        private static void DriveStickBladeKinematic(Stick stick, Vector3 targetBlade, Quaternion targetRotation, float maxStep)
        {
            if (stick?.Rigidbody == null) return;

            Rigidbody rb = stick.Rigidbody;
            Vector3 delta = targetBlade - stick.BladeHandlePosition;
            if (maxStep > 0f && delta.magnitude > maxStep)
                delta = delta.normalized * maxStep;

            rb.isKinematic = true;
            rb.constraints = RigidbodyConstraints.None;
            rb.MovePosition(rb.position + delta);
            rb.MoveRotation(targetRotation);
        }

        // Somewhere into the field, on the ground or in the air
        private static void ApplyBotHit(BotSwingState swing)
        {
            float spray = UnityEngine.Random.Range(-BOT_HIT_ANGLE_VARIANCE, BOT_HIT_ANGLE_VARIANCE);
            float loft = UnityEngine.Random.Range(BOT_HIT_LOFT_MIN, BOT_HIT_LOFT_MAX);
            float speed = BOT_HIT_SPEED * UnityEngine.Random.Range(BOT_HIT_SPEED_MIN_MULT, BOT_HIT_SPEED_MAX_MULT);
            Vector3 way = (Quaternion.AngleAxis(spray, Vector3.up) * CenterFieldDir + Vector3.up * loft).normalized;

            Rigidbody rb = swing.Ball.Rigidbody;
            rb.isKinematic = false;
            rb.constraints = RigidbodyConstraints.None;
            rb.linearVelocity = way * speed;
            rb.angularVelocity = Vector3.Cross(Vector3.up, way).normalized * 30f;
            StrikeZone.OnHitWithExitVelocity(swing.Batter.Username.ToString(), speed, rb.linearVelocity);
        }

        private static bool TryPredictBotSwingContact(Puck ball, out Vector3 contactPoint, out float timeToContact)
        {
            contactPoint = Vector3.zero;
            timeToContact = 0f;
            if (ball?.Rigidbody == null) return false;

            Vector3 pos = ball.transform.position;
            Vector3 velocity = ball.Rigidbody.linearVelocity;
            float speed = -(Quaternion.Inverse(StrikeZoneShape.Rotation) * velocity).z;
            if (speed < 3f) return false;

            float distance = StrikeZoneShape.ToLocal(pos).z;
            timeToContact = (distance + BOT_SWING_BEHIND) / speed;
            if (timeToContact < 0f || timeToContact > BOT_SWING_DECIDE) return false;

            // Where it comes past the middle of the zone. Bots know how a ball falls, but don't see it break.
            float left = Mathf.Max(0f, distance / speed);
            contactPoint = pos + velocity * left + Physics.gravity * (0.5f * left * left);
            return true;
        }

        private static void ClearRunnerInput(ulong clientId, bool stop)
        {
            Player player = GetPlayerByClientId(clientId);
            if (player != null)
                ClearRunnerInput(player, stop);
        }

        private static void ClearRunnerInput(Player player, bool stop)
        {
            var input = player?.PlayerInput;
            if (input == null) return;

            input.MoveInput.ServerValue = Vector2.zero;
            input.SprintInput.ServerValue = false;
            input.StopInput.ServerValue = stop;
            input.SlideInput.ServerValue = false;
            input.LateralLeftInput.ServerValue = false;
            input.LateralRightInput.ServerValue = false;
            input.TrackInput.ServerValue = false;
            input.LookInput.ServerValue = false;
        }
    }
}

#endif

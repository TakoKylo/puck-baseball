#if !CLIENT_BUILD
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Minimal "stupid" AI for bot players.
    //
    // Batter AI:  when the current batter is a bot and a pitch is active, drives the
    //             bot stick through a timed swing path so contact comes from physics.
    //
    // Runner AI:  after a fair hit or walk, feeds fake-client movement inputs
    //             through PlayerBody/Movement so sprint, stamina, turning,
    //             drag, skate traction, and base touching stay on the normal path.
    public class BotAIManager : MonoBehaviour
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
        private const float ARRIVE_DIST     = 1.0f; // must get close enough for 3D base-touch detection
        private const float BOT_RUN_TURN_DEADZONE_DEG = 7f;
        private const float BOT_RUN_FORWARD_MAX_ANGLE_DEG = 110f;
        private const float BOT_RUN_SPRINT_MAX_ANGLE_DEG = 65f;
        private const float BOT_RUN_SPRINT_MIN_DIST = 8f;
        private const float BOT_RUN_BRAKE_DIST = 2.6f;
        private const float BOT_RUN_STOP_HOLD_SECONDS = 0.45f;
        private const float BOT_RUN_HOLD_REACQUIRE_DIST = 1.45f;
        private const float BOT_RUN_SPRINT_MIN_STAMINA = 0.28f;
        private const float BOT_RUN_NO_PASS_PROGRESS_GAP = 0.24f;
        private const float BOT_SWING_DURATION = 0.38f;
        private const float BOT_SWING_CONTACT_FRACTION = 0.58f;
        private const float BOT_SWING_MIN_TIME_TO_CONTACT = -0.04f;
        private const float BOT_SWING_ANGULAR_SPEED = 36f;
        private const float BOT_SWING_CONTACT_RADIUS = 2.6f;
        private const float BOT_HIT_SPEED = 42f;
        private const float BOT_HIT_LOFT = 0.22f;
        private const float BOT_SWING_READY_X = 37.5f;
        private const float BOT_SWING_READY_Y = 90f;
        private const float BOT_SWING_CONTACT_X = 28f;
        private const float BOT_SWING_CONTACT_Y = 4f;
        private const float BOT_SWING_FINISH_X = 40f;
        private const float BOT_SWING_FINISH_Y = -90f;
        private const float AUTO_PITCH_DELAY = 3f;
        private const float HUMAN_PITCHER_FALLBACK_DELAY = 15f; // pitch-clock auto-pitch deadline for human pitchers
        private static float lastPitchClockBroadcast = -1f;
        private const float PITCH_CLOCK_BROADCAST_INTERVAL = 0.25f;
        private const float LOCK_TICK       = 0.1f; // how often to refresh player lock states
        // Bot batter realism
        private const float BOT_SWING_ZONE_LIMIT  = 1.5f;  // normalized zone-radius beyond which bot always takes the pitch
        private const float BOT_SWING_CHASE_EDGE  = 0.60f; // chase probability at zone edge (pitchDist=1.0)
        private const float BOT_BASE_MISS_RATE    = 0.20f; // miss chance for dead-center pitch
        private const float BOT_EDGE_MISS_EXTRA   = 0.35f; // added miss chance at zone limit
        private const float BOT_HIT_ANGLE_VARIANCE = 38f;  // ±deg horizontal spray
        private const float BOT_HIT_LOFT_MIN      = -0.08f; // grounder loft
        private const float BOT_HIT_LOFT_MAX      =  0.42f; // fly-ball loft
        private const float BOT_HIT_SPEED_MIN_MULT = 0.70f;
        private const float BOT_HIT_SPEED_MAX_MULT = 1.15f;
        private const float PITCHER_HIT_PROTECT_SECONDS = 1.0f;
        private const float BOT_FIELDER_RESELECT_SECONDS = 0.35f;
        private const float BOT_FIELDER_BALL_LEAD_SECONDS = 0.35f;
        private const float BOT_FIELDER_MAX_LEAD_DIST = 8f;
        private const float BOT_FIELDER_ARRIVE_DIST = 2.3f;
        private const float BOT_FIELDING_DURATION = 0.32f;
        private const float BOT_FIELDING_CONTACT_RADIUS = 1.45f;
        private const float BOT_FIELDING_STICK_SPEED = 28f;
        private const float BOT_FIELDING_BACKUP_DIST = 1.0f;
        private const float BOT_FIELDING_FOLLOW_THROUGH_DIST = 1.7f;
        private const float BOT_FIELDER_GROUND_LEAD_SECONDS = 0.55f;
        private const float BOT_FIELDER_FLY_MAX_PREDICT_SECONDS = 3.2f;
        private const float BOT_FIELDER_THROW_AIM_HEIGHT = 0.45f;
        private const float BOT_FIELDER_THROW_MIN_SPEED = 24f;
        private const float BOT_FIELDER_THROW_MAX_SPEED = 38f;
        private const float BOT_FIELDER_THROW_SPIN = 22f;
        private const float BOT_FIELDER_COVER_RESELECT_SECONDS = 0.75f;
        private const float BOT_FIELDER_COVER_ARRIVE_DIST = 1.8f;
        private const float BOT_FIELDER_DEEP_BALL_DIST = 38f;
        private const float BOT_FIELDER_AIRBORNE_Y = 0.85f;
        private static readonly Vector3 BotSwingContactPlane = new Vector3(-0.474f, 1.2f, 0.540f);
        private static readonly Vector3 BotDefaultContactPoint = new Vector3(-0.474f, 1.15f, 0.540f);
        private static readonly Vector3 PitchToPlateDir =
            new Vector3(PosHome.x - (-13.576f), 0f, PosHome.z - 13.581f).normalized;

        // ── State ────────────────────────────────────────────────────────────
        private static bool  swingFired     = false;
        private static float prePitchTimer  = 0f;
        private static float pitcherHitProtectUntil = -1f;
        private static ulong activeBotFielderId = ulong.MaxValue;
        private static ulong activeCoverFielderId = ulong.MaxValue;
        private static float nextFielderSelectTime = 0f;
        private static float nextCoverSelectTime = 0f;
        private        float lockTimer      = 0f;
        private static BotSwingState activeBotSwing = null;
        private static BotFieldingState activeBotFielding = null;

        // bot clientId → base position they're running toward
        private static readonly Dictionary<ulong, Vector3> runningBots
            = new Dictionary<ulong, Vector3>();
        private static readonly Dictionary<ulong, int> runningBotBaseTargets
            = new Dictionary<ulong, int>();
        private static readonly Dictionary<ulong, Vector3> holdingRunnerTargets
            = new Dictionary<ulong, Vector3>();
        private static readonly Dictionary<ulong, int> holdingRunnerBaseTargets
            = new Dictionary<ulong, int>();
        private static readonly Dictionary<ulong, float> stoppingBots
            = new Dictionary<ulong, float>();
        private static readonly HashSet<ulong> fielderBotsWithInput
            = new HashSet<ulong>();

        private sealed class BotSwingState
        {
            public Player Batter;
            public Stick Stick;
            public Puck Ball;
            public Vector3 ContactPoint;
            public Vector2 StartAngle;
            public Vector2 ContactAngle;
            public Vector2 FinishAngle;
            public Vector3 LastBladePosition;
            public Vector3 PeakBladeVelocity;
            public float Elapsed;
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
            public bool IsForce;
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

            EventManager.AddEventListener(
                "Event_Everyone_OnGameStateChanged", OnPhaseChanged);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnGameStateChanged", OnPhaseChanged);
            }
            catch { }

            ClearAllRunnerMovement();
            ClearAllFielderMovement();
            swingFired = false;
            ClearActiveBotSwing(resetStick: true);

            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager shutdown");
        }

        private static void OnPhaseChanged(Dictionary<string, object> msg)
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
        public static void OnPitchFired()
        {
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

        // Called by AtBatManager after runner force state changes.
        public static void OnBotBatterFairHit(ulong batterId)
        {
            QueueForcedBotRunners("fair hit");
        }

        public static void QueueForcedBotRunners(string reason)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            int queued = 0;
            foreach (var kvp in BaseRunnerTracker.GetForcedRunners())
            {
                ulong runnerId = kvp.Key;
                if (!BotIdentity.IsFakeClientId(runnerId)) continue;

                QueueBotRunnerToBase(runnerId, kvp.Value);
                holdingRunnerTargets.Remove(runnerId);
                holdingRunnerBaseTargets.Remove(runnerId);
                stoppingBots.Remove(runnerId);
                ClearRunnerInput(runnerId, stop: false);
                queued++;
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot {runnerId} advancing to base {kvp.Value} ({reason})");
            }

            if (queued > 0)
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {queued} bot runner(s) moving ({runningBots.Count} active)");
        }

        private static void QueueBotRunnerToBase(ulong runnerId, int targetBase)
        {
            targetBase = NormalizeBaseIndex(targetBase);
            runningBotBaseTargets[runnerId] = targetBase;
            runningBots[runnerId] = GetBasePos(targetBase);
        }

        public static void StopRunnerMovement(ulong runnerId, bool brake = true)
        {
            runningBots.Remove(runnerId);
            runningBotBaseTargets.Remove(runnerId);
            holdingRunnerTargets.Remove(runnerId);
            holdingRunnerBaseTargets.Remove(runnerId);
            if (brake)
                stoppingBots[runnerId] = Time.time + BOT_RUN_STOP_HOLD_SECONDS;
            else
            {
                stoppingBots.Remove(runnerId);
                ClearRunnerInput(runnerId, stop: false);
            }
        }

        public static void ClearAllRunnerMovement()
        {
            var ids = new HashSet<ulong>(runningBots.Keys);
            foreach (ulong id in holdingRunnerTargets.Keys)
                ids.Add(id);
            foreach (ulong id in stoppingBots.Keys)
                ids.Add(id);

            foreach (ulong id in ids)
                ClearRunnerInput(id, stop: false);

            runningBots.Clear();
            runningBotBaseTargets.Clear();
            holdingRunnerTargets.Clear();
            holdingRunnerBaseTargets.Clear();
            stoppingBots.Clear();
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
                HoldBotBatterReadyPose(Time.fixedDeltaTime);
            UpdateBotSwing(Time.fixedDeltaTime);
            UpdateBotFielders();
            UpdateBotRunners();
        }

        // ── Centralized lock system ───────────────────────────────────────────
        private static bool IsMatchActive()
        {
            var gm = NetworkBehaviourSingleton<GameManager>.Instance;
            return gm != null && gm.GameState.Value.Phase != GamePhase.Warmup;
        }
        // Rules:
        //   Runners        → always unlocked (need to run bases)
        //   Bench (batting team, not runner, not batter) → always locked
        //   Current batter → locked between pitches, unlocked when pitch is live
        //   Fielders       → locked unless ball is in play (InPlay state or foul arc)
        private static void UpdatePlayerLocks()
        {
            if (!IsMatchActive()) return; // don't freeze anyone during warmup/position select

            var pm = PlayerManager.Instance;
            if (pm == null) return;

            // Ball is "active" once the pitch is live (Pitching), during a foul
            // arc, or during InPlay. Including IsPitchActive lets human fielders
            // start reacting the moment the pitch is thrown instead of waiting for
            // contact — players in the multiplayer test reported being locked in
            // place during the pitch itself.
            bool ballActive = StrikeZone.IsPitchActive
                           || FoulDetector.BallInPlay
                           || GameStateManager.CurrentState == BaseballState.InPlay;

            ulong batterId = BatterManager.CurrentBatterClientId ?? ulong.MaxValue;
            ulong pitcherId = GetFieldingTeamPitcher() ?? ulong.MaxValue;

            foreach (var player in pm.GetPlayers())
            {
                if (player?.PlayerBody == null) continue;

                bool isRunner  = BaseRunnerTracker.IsLiveRunner(player.OwnerClientId);
                bool isBatter  = player.OwnerClientId == batterId;
                bool isBotBatter = isBatter && BotIdentity.IsFakeClientId(player.OwnerClientId);
                bool isFielder = player.Team == InningManager.FieldingTeam;
                bool isHumanPitcher = player.OwnerClientId == pitcherId
                                   && !BotIdentity.IsFakeClientId(player.OwnerClientId);
                bool isProtectedPitcher = player.OwnerClientId == pitcherId
                                       && BotIdentity.IsFakeClientId(player.OwnerClientId)
                                       && IsPitcherHitProtected();
                bool isBench   = player.Team == InningManager.BattingTeam
                               && !isBatter && !isRunner;

                bool shouldLock;
                if (isRunner)
                {
                    // Wii Baseball has no stealing — runners are frozen between
                    // pitches. Exception: forced runners (the walked batter and
                    // any cascaded forced runners) need freedom during PrePitch
                    // to walk to their forced base.
                    bool isForcedRunner = BaseRunnerTracker.TryGetForcedBase(player.OwnerClientId, out _);
                    shouldLock = !ballActive && !isForcedRunner;
                }
                else if (isBench)    shouldLock = true;                         // always frozen
                else if (isBotBatter) shouldLock = true;                         // body locked, stick controlled by AI
                else if (isBatter)   shouldLock = false;                         // human batter always free
                else if (isProtectedPitcher) shouldLock = true;                  // absorb immediate batted-ball impulse
                else if (isFielder)  shouldLock = !ballActive
                                               && !isHumanPitcher
                                               && !(PitchRecorder.IsRecording && player.OwnerClientId == PitchRecorder.RecordingPitcherClientId)
                                               && !(PitchRecorder.IsPlaying   && player.OwnerClientId == PitchRecorder.PlaybackPitcherClientId);
                else                 shouldLock = true;

                bool keepStickFree = isBatter
                                  || (isFielder && !BotIdentity.IsFakeClientId(player.OwnerClientId));

                // PlaySequence drives body+stick as kinematic via MovePosition/MoveRotation.
                // SetPlayerLocked unconditionally clears isKinematic before freeze/unfreeze,
                // which causes the pitcher to drop under physics every 0.1s, breaking playback.
                if (PitchRecorder.IsPlaying && player.OwnerClientId == PitchRecorder.PlaybackPitcherClientId)
                    continue;

                SetPlayerLocked(player, shouldLock, keepStickFree);
                // Runners standing on base should only be position-locked, not rotation-locked.
                // Override the FreezeAll constraint from Server_Freeze to FreezePosition only.
                if (isRunner && shouldLock && player.PlayerBody?.Rigidbody != null)
                    player.PlayerBody.Rigidbody.constraints = RigidbodyConstraints.FreezePosition;
                if (isProtectedPitcher)
                    ZeroPlayerMotion(player);
            }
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
            if (GameStateManager.CurrentState != BaseballState.PrePitch)
            {
                prePitchTimer = 0f;
                BroadcastPitchClock(0, visible: false);
                return;
            }

            ulong? pitcherId = GetFieldingTeamPitcher();
            if (!pitcherId.HasValue)
            {
                BroadcastPitchClock(0, visible: false);
                return;
            }

            bool isBotPitcher = BotIdentity.IsFakeClientId(pitcherId.Value);

            // Bot pitcher uses a short auto-pitch delay. Human pitcher always runs the
            // pitch clock — auto-pitches at HUMAN_PITCHER_FALLBACK_DELAY so the game
            // can't stall on an idle player, and broadcasts the countdown to clients
            // so the human sees how long they have left.
            float delay = isBotPitcher ? AUTO_PITCH_DELAY : HUMAN_PITCHER_FALLBACK_DELAY;
            prePitchTimer += Time.deltaTime;

            if (!isBotPitcher)
            {
                int remaining = Mathf.Clamp(Mathf.CeilToInt(delay - prePitchTimer), 0, 255);
                BroadcastPitchClock((byte)remaining, visible: true);
            }
            else
            {
                BroadcastPitchClock(0, visible: false);
            }

            if (prePitchTimer >= delay)
            {
                prePitchTimer = 0f;
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: auto-pitching (botPitcher={isBotPitcher})");
                BroadcastPitchClock(0, visible: false);
                if (!PitchRecorder.Server_PlayRecordedPitch(pitcherId.Value))
                    BallManager.Server_Pitch();
            }
        }

        // Pushes the current pitch-clock state to every client. Throttled to
        // PITCH_CLOCK_BROADCAST_INTERVAL so it doesn't flood the named-message
        // channel; the special "hide" broadcast always goes out so clients
        // clear the UI promptly when the pitch fires or state leaves PrePitch.
        private static void BroadcastPitchClock(byte remainingSeconds, bool visible)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            var messaging = NetworkManager.Singleton.CustomMessagingManager;
            if (messaging == null) return;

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

            var pm = PlayerManager.Instance;
            if (pm == null) return;

            Vector3 target = PredictFielderBallTarget(ball);
            BotDefensivePlay projectedPlay = PlanDefensivePlay(ball.transform.position);
            if (Time.time >= nextFielderSelectTime || !IsEligibleBotFielder(pm.GetPlayerByClientId(activeBotFielderId)))
            {
                ulong previous = activeBotFielderId;
                activeBotFielderId = SelectBestBotFielder(pm, ball, target, activeCoverFielderId);
                if (activeBotFielderId == ulong.MaxValue && activeCoverFielderId != ulong.MaxValue)
                    activeBotFielderId = SelectBestBotFielder(pm, ball, target, ulong.MaxValue);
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

            UpdateBaseCover(pm, projectedPlay, activeBotFielderId);

            Player fielder = pm.GetPlayerByClientId(activeBotFielderId);
            if (!IsEligibleBotFielder(fielder))
            {
                ClearAllFielderMovement();
                return;
            }

            target.y = fielder.PlayerBody.transform.position.y;
            float dist = Vector3.Distance(fielder.PlayerBody.transform.position, target);
            fielderBotsWithInput.Add(fielder.OwnerClientId);

            if (dist <= BOT_FIELDER_ARRIVE_DIST)
            {
                ClearRunnerInput(fielder, stop: true);
                StartBotFielding(fielder, ball);
                return;
            }

            ApplyRunnerInput(fielder, target, dist);
        }

        private static Vector3 PredictFielderBallTarget(Puck ball)
        {
            Vector3 pos = ball.transform.position;
            Rigidbody rb = ball.Rigidbody;
            if (rb == null) return pos;

            Vector3 velocity = rb.linearVelocity;
            Vector3 horizontalVelocity = new Vector3(velocity.x, 0f, velocity.z);
            bool airborne = pos.y > BOT_FIELDER_AIRBORNE_Y || velocity.y > 1.5f;

            if (airborne && TryPredictLandingTime(pos, velocity, out float landingTime))
            {
                landingTime = Mathf.Min(landingTime, BOT_FIELDER_FLY_MAX_PREDICT_SECONDS);
                Vector3 landing = pos + horizontalVelocity * landingTime;
                landing.y = 0.15f;
                return landing;
            }

            Vector3 lead = horizontalVelocity * BOT_FIELDER_GROUND_LEAD_SECONDS;
            if (lead.magnitude > BOT_FIELDER_MAX_LEAD_DIST)
                lead = lead.normalized * BOT_FIELDER_MAX_LEAD_DIST;
            return pos + lead;
        }

        private static bool TryPredictLandingTime(Vector3 pos, Vector3 velocity, out float time)
        {
            time = 0f;
            float groundY = 0.25f;
            float a = 0.5f * Physics.gravity.y;
            float b = velocity.y;
            float c = pos.y - groundY;

            float discriminant = b * b - 4f * a * c;
            if (Mathf.Abs(a) < 0.001f || discriminant < 0f)
                return false;

            float sqrt = Mathf.Sqrt(discriminant);
            float t1 = (-b + sqrt) / (2f * a);
            float t2 = (-b - sqrt) / (2f * a);
            float candidate = float.MaxValue;
            if (t1 > 0.05f) candidate = Mathf.Min(candidate, t1);
            if (t2 > 0.05f) candidate = Mathf.Min(candidate, t2);
            if (candidate == float.MaxValue) return false;

            time = candidate;
            return true;
        }

        private static ulong SelectBestBotFielder(PlayerManager pm, Puck ball, Vector3 target, ulong excludedId)
        {
            ulong bestId = ulong.MaxValue;
            float bestScore = float.MaxValue;
            bool ballLooksDeep = IsDeepBall(target);
            bool ballLooksAirborne = ball != null
                && (ball.transform.position.y > BOT_FIELDER_AIRBORNE_Y
                    || (ball.Rigidbody != null && ball.Rigidbody.linearVelocity.y > 1.5f));

            foreach (var player in pm.GetPlayers())
            {
                if (!IsEligibleBotFielder(player)) continue;
                if (player.OwnerClientId == excludedId) continue;

                Vector3 delta = player.PlayerBody.transform.position - target;
                delta.y = 0f;
                float dist = delta.magnitude;
                float score = dist;

                BaseballPosition pos = PositionManager.GetPositionForPlayer(player);
                bool outfielder = IsOutfieldPosition(pos);
                bool infielder = IsInfieldPosition(pos);
                if ((ballLooksDeep || ballLooksAirborne) && outfielder) score -= 8f;
                if (!ballLooksDeep && !ballLooksAirborne && infielder) score -= 5f;
                if (ballLooksDeep && infielder) score += 10f;
                if (!ballLooksDeep && outfielder) score += 6f;

                if (player.OwnerClientId == GetFieldingTeamPitcher().GetValueOrDefault(ulong.MaxValue))
                    score += 2f;

                if (score >= bestScore) continue;

                bestScore = score;
                bestId = player.OwnerClientId;
            }

            return bestId;
        }

        private static bool IsDeepBall(Vector3 target)
        {
            Vector3 delta = target - PosHome;
            delta.y = 0f;
            return delta.magnitude >= BOT_FIELDER_DEEP_BALL_DIST;
        }

        private static bool IsOutfieldPosition(BaseballPosition pos)
        {
            return pos == BaseballPosition.LeftField
                || pos == BaseballPosition.CenterField
                || pos == BaseballPosition.RightField;
        }

        private static bool IsInfieldPosition(BaseballPosition pos)
        {
            return pos == BaseballPosition.Pitcher
                || pos == BaseballPosition.FirstBase
                || pos == BaseballPosition.SecondBase
                || pos == BaseballPosition.Shortstop
                || pos == BaseballPosition.ThirdBase;
        }

        private static void UpdateBaseCover(PlayerManager pm, BotDefensivePlay play, ulong primaryFielderId)
        {
            if (!play.HasTarget || !play.IsForce)
            {
                ClearCoverFielder();
                return;
            }

            if (activeCoverFielderId == primaryFielderId)
                ClearCoverFielder();

            Player cover = pm.GetPlayerByClientId(activeCoverFielderId);
            if (Time.time >= nextCoverSelectTime || !IsEligibleBotFielder(cover))
            {
                ulong previous = activeCoverFielderId;
                activeCoverFielderId = SelectCoverFielder(pm, play.Target, primaryFielderId);
                nextCoverSelectTime = Time.time + BOT_FIELDER_COVER_RESELECT_SECONDS;

                if (previous != activeCoverFielderId && previous != ulong.MaxValue)
                {
                    ClearRunnerInput(previous, stop: false);
                    fielderBotsWithInput.Remove(previous);
                }
            }

            if (activeCoverFielderId == ulong.MaxValue)
                return;

            cover = pm.GetPlayerByClientId(activeCoverFielderId);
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
                ApplyRunnerInput(cover, target, dist);
        }

        private static ulong SelectCoverFielder(PlayerManager pm, Vector3 target, ulong primaryFielderId)
        {
            ulong bestId = ulong.MaxValue;
            float bestDistSq = float.MaxValue;

            foreach (var player in pm.GetPlayers())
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

        private static BotDefensivePlay PlanDefensivePlay(Vector3 ballPos)
        {
            BotDefensivePlay best = default;
            var pm = PlayerManager.Instance;
            if (pm == null) return best;

            foreach (var kvp in BaseRunnerTracker.GetForcedRunners())
            {
                ulong runnerId = kvp.Key;
                int targetBase = kvp.Value;
                Player runner = pm.GetPlayerByClientId(runnerId);
                if (runner?.PlayerBody == null) continue;

                Vector3 target = BaseRunnerTracker.GetBasePosition(targetBase);
                Vector3 runnerPos = runner.PlayerBody.transform.position;
                float runnerDist = Vector3.Distance(runnerPos, target);
                float throwDist = Vector3.Distance(ballPos, target);
                float basePriority = targetBase switch
                {
                    0 => 120f,
                    3 => 105f,
                    2 => 95f,
                    1 => 85f,
                    _ => 70f
                };
                float score = basePriority + Mathf.Clamp(24f - runnerDist, 0f, 24f) - throwDist * 0.12f;

                if (best.HasTarget && score <= best.Score) continue;
                best = new BotDefensivePlay
                {
                    HasTarget = true,
                    Target = target,
                    BaseIndex = targetBase,
                    RunnerId = runnerId,
                    Reason = $"force {BaseRunnerTracker.GetBaseName(targetBase)}",
                    Score = score,
                    IsForce = true
                };
            }

            if (best.HasTarget)
                return best;

            foreach (ulong runnerId in BaseRunnerTracker.GetLiveRunners())
            {
                if (BaseRunnerTracker.TryGetForcedBase(runnerId, out _)) continue;
                if (!BaseRunnerTracker.TryGetRunnerLastBase(runnerId, out int lastBase)) continue;

                Player runner = pm.GetPlayerByClientId(runnerId);
                if (runner?.PlayerBody == null) continue;

                Vector3 runnerPos = runner.PlayerBody.transform.position;
                Vector3 safeBase = BaseRunnerTracker.GetBasePosition(lastBase);
                float distFromSafeBase = Vector3.Distance(runnerPos, safeBase);
                if (distFromSafeBase <= BOT_FIELDER_COVER_ARRIVE_DIST) continue;

                Vector3 target = runnerPos;
                if (runner.PlayerBody.Rigidbody != null)
                    target += runner.PlayerBody.Rigidbody.linearVelocity * 0.35f;
                target.y = 0.45f;

                float throwDist = Vector3.Distance(ballPos, target);
                float score = 55f + Mathf.Clamp(distFromSafeBase * 5f, 0f, 35f) - throwDist * 0.15f;
                if (best.HasTarget && score <= best.Score) continue;

                best = new BotDefensivePlay
                {
                    HasTarget = true,
                    Target = target,
                    BaseIndex = -1,
                    RunnerId = runnerId,
                    Reason = $"tag {runner.Username.Value}",
                    Score = score,
                    IsForce = false
                };
            }

            return best;
        }

        private static bool IsEligibleBotFielder(Player player)
        {
            if (player?.PlayerBody == null || player.PlayerInput == null) return false;
            if (!BotIdentity.IsFakeClientId(player.OwnerClientId)) return false;
            if (player.Team != InningManager.FieldingTeam) return false;
            if (BaseRunnerTracker.IsLiveRunner(player.OwnerClientId)) return false;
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
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {fielder.Username.Value} fielding puck");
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

            Quaternion rotation = Quaternion.LookRotation(pushDir, Vector3.up);

            DriveStickBladeKinematic(
                state.Stick,
                targetBlade,
                rotation,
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
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {state.Fielder.Username.Value} fielded puck");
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
            if (!state.PlannedPlay.HasTarget) return;

            Rigidbody rb = state.Ball.Rigidbody;
            Vector3 start = state.Ball.transform.position;
            Vector3 target = state.PlannedPlay.Target;
            Vector3 aimPoint = target + Vector3.up * BOT_FIELDER_THROW_AIM_HEIGHT;
            Vector3 delta = aimPoint - start;
            if (delta.sqrMagnitude < 0.01f) return;

            float distance = delta.magnitude;
            float speed = Mathf.Clamp(
                BOT_FIELDER_THROW_MIN_SPEED + distance * 0.45f,
                BOT_FIELDER_THROW_MIN_SPEED,
                BOT_FIELDER_THROW_MAX_SPEED);
            Vector3 dir = delta.normalized;

            rb.isKinematic = false;
            rb.constraints = RigidbodyConstraints.None;
            rb.linearVelocity = dir * speed;
            rb.angularVelocity = Vector3.Cross(Vector3.up, dir).normalized * BOT_FIELDER_THROW_SPIN;
            BallManager.RegisterStickControl(state.Stick, "bot-throw");

            string targetName = state.PlannedPlay.BaseIndex >= 0
                ? BaseRunnerTracker.GetBaseName(state.PlannedPlay.BaseIndex)
                : "runner";
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {state.Fielder.Username.Value} throws to {targetName} ({state.PlannedPlay.Reason}) speed={speed:F1}");
        }

        public static ulong? GetFieldingTeamPitcher()
        {
            var pm = PlayerManager.Instance;
            if (pm == null) return null;
            foreach (var player in pm.GetPlayers())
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
            float pitchDist = EvaluatePitchDistance(contactPoint);

            // Too far outside — take the pitch
            if (pitchDist > BOT_SWING_ZONE_LIMIT)
            {
                swingFired = true;
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot takes ball outside zone (pitchDist={pitchDist:F2})");
                return;
            }

            // Borderline — only chase sometimes
            if (pitchDist > 1.0f)
            {
                float chaseChance = Mathf.Lerp(BOT_SWING_CHASE_EDGE, 0f,
                    (pitchDist - 1.0f) / (BOT_SWING_ZONE_LIMIT - 1.0f));
                if (UnityEngine.Random.value > chaseChance)
                {
                    swingFired = true;
                    Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot lays off borderline pitch (pitchDist={pitchDist:F2})");
                    return;
                }
            }

            // Decide whether this swing will make contact
            float missChance = Mathf.Lerp(BOT_BASE_MISS_RATE, BOT_BASE_MISS_RATE + BOT_EDGE_MISS_EXTRA,
                Mathf.Clamp01(pitchDist / BOT_SWING_ZONE_LIMIT));
            bool willMiss = UnityEngine.Random.value < missChance;

            swingFired = true;

            var pm = PlayerManager.Instance;
            Player batter = pm?.GetPlayerByClientId(batterId);
            if (batter?.Stick?.Rigidbody == null)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BotAIManager: bot batter has no stick to swing");
                return;
            }

            StartBotSwing(batter, ball, contactPoint, timeToContact, willMiss);
        }

        // Returns normalized distance from the strike zone center (0=dead center, 1=zone edge, >1=outside)
        private static float EvaluatePitchDistance(Vector3 predictedPos)
        {
            const float zoneCenterX = -0.474f;
            const float zoneCenterY = 1.518f;
            const float zoneHalfX  = 0.825f;
            const float zoneHalfY  = 1.49f;
            float nx = Mathf.Abs(predictedPos.x - zoneCenterX) / zoneHalfX;
            float ny = Mathf.Abs(predictedPos.y - zoneCenterY) / zoneHalfY;
            return Mathf.Sqrt(nx * nx + ny * ny);
        }

        private static void HoldBotBatterReadyPose(float dt)
        {
            if (!BatterManager.CurrentBatterClientId.HasValue) return;
            ulong batterId = BatterManager.CurrentBatterClientId.Value;
            if (!BotIdentity.IsFakeClientId(batterId)) return;
            if (GameStateManager.CurrentState != BaseballState.PrePitch && !StrikeZone.IsPitchActive) return;

            Player batter = GetPlayerByClientId(batterId);
            Stick stick = batter?.Stick;
            if (stick?.Rigidbody == null) return;

            Vector3 contactPoint = BotDefaultContactPoint;
            var ball = BallManager.CurrentBall;
            if (StrikeZone.IsPitchActive
                && TryPredictBotSwingContact(ball, out Vector3 predictedContact, out _, requireSwingWindow: false))
            {
                contactPoint = predictedContact;
            }

            SetPlayerLocked(batter, true, keepStickFree: true);
            ReleaseStickPhysics(stick);
            ApplyBotBatterStickInput(batter, BuildBotSwingAngle(batter, 0f));
        }

        private static Player GetPlayerByClientId(ulong clientId)
        {
            return PlayerManager.Instance?.GetPlayerByClientId(clientId);
        }

        private static void ClearActiveBotSwing(bool resetStick)
        {
            if (resetStick && activeBotSwing?.Stick?.Rigidbody != null)
            {
                Rigidbody rb = activeBotSwing.Stick.Rigidbody;
                rb.isKinematic = false;
                rb.constraints = RigidbodyConstraints.None;
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            if (resetStick && activeBotSwing?.Batter != null)
                ClearBotBatterStickInput(activeBotSwing.Batter);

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

        private static void StartBotSwing(Player batter, Puck ball, Vector3 contactPoint, float timeToContact, bool willMiss = false)
        {
            Stick stick = batter.Stick;
            Vector2 startAngle = BuildBotSwingAngle(batter, 0f);
            Vector2 contactAngle = BuildBotSwingAngle(batter, BOT_SWING_CONTACT_FRACTION);
            Vector2 finishAngle = BuildBotSwingAngle(batter, 1f);

            activeBotSwing = new BotSwingState
            {
                Batter = batter,
                Stick = stick,
                Ball = ball,
                ContactPoint = contactPoint,
                StartAngle = startAngle,
                ContactAngle = contactAngle,
                FinishAngle = finishAngle,
                LastBladePosition = stick.BladeHandlePosition,
                PeakBladeVelocity = Vector3.zero,
                Elapsed = 0f,
                RegisteredHit = false,
                WillMiss = willMiss,
            };

            SetPlayerLocked(batter, true, keepStickFree: true);
            if (batter.PlayerBody?.Rigidbody != null)
            {
                batter.PlayerBody.Rigidbody.linearVelocity = Vector3.zero;
                batter.PlayerBody.Rigidbody.angularVelocity = Vector3.zero;
            }
            ReleaseStickPhysics(stick);
            ApplyBotBatterStickInput(batter, startAngle);
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {batter.Username.Value} starts swing at {contactPoint} ttc={timeToContact:F2} willMiss={willMiss}");
        }

        private static void UpdateBotSwing(float dt)
        {
            BotSwingState swing = activeBotSwing;
            if (swing == null) return;

            if (swing.Stick == null || swing.Stick.Rigidbody == null || swing.Batter == null)
            {
                ClearActiveBotSwing(resetStick: false);
                return;
            }

            if (!StrikeZone.IsPitchActive && !swing.RegisteredHit)
            {
                ClearActiveBotSwing(resetStick: true);
                return;
            }

            swing.Elapsed += dt;
            float t = Mathf.Clamp01(swing.Elapsed / BOT_SWING_DURATION);

            Rigidbody rb = swing.Stick.Rigidbody;
            ReleaseStickPhysics(swing.Stick);
            ApplyBotBatterStickInput(swing.Batter, BotSwingInputPath(swing, t));
            TrackBotSwingBladeVelocity(swing, dt);

            if (!swing.RegisteredHit && ShouldBotSwingHit(swing))
            {
                swing.RegisteredHit = true;
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {swing.Batter.Username.Value} physical swing contact");
                ApplyBotHit(swing);
            }

            if (swing.Elapsed >= BOT_SWING_DURATION)
            {
                rb.isKinematic = false;
                rb.constraints = RigidbodyConstraints.None;
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
                if (!swing.RegisteredHit && StrikeZone.IsPitchActive)
                    StrikeZone.OnSwingAndMiss(swing.Batter.Username.Value.ToString());
                ClearActiveBotSwing(resetStick: false);
            }
        }

        private static void ReleaseStickPhysics(Stick stick)
        {
            if (stick?.Rigidbody == null) return;
            stick.Rigidbody.isKinematic = false;
            stick.Rigidbody.constraints = RigidbodyConstraints.None;
            stick.Server_Unfreeze();
        }

        private static Vector2 BuildBotSwingAngle(Player batter, float t)
        {
            float hand = batter?.Handedness.Value == PlayerHandedness.Left ? -1f : 1f;
            Vector2 ready = new Vector2(BOT_SWING_READY_X, BOT_SWING_READY_Y * hand);
            Vector2 contact = new Vector2(BOT_SWING_CONTACT_X, BOT_SWING_CONTACT_Y * hand);
            Vector2 finish = new Vector2(BOT_SWING_FINISH_X, BOT_SWING_FINISH_Y * hand);

            Vector2 angle;
            if (t <= BOT_SWING_CONTACT_FRACTION)
            {
                float u = Smooth01(Mathf.Clamp01(t / BOT_SWING_CONTACT_FRACTION));
                angle = Vector2.Lerp(ready, contact, u);
            }
            else
            {
                float u = Smooth01(Mathf.Clamp01((t - BOT_SWING_CONTACT_FRACTION) / (1f - BOT_SWING_CONTACT_FRACTION)));
                angle = Vector2.Lerp(contact, finish, u);
            }

            if (batter?.PlayerInput != null)
                angle = ClampStickAngle(batter.PlayerInput, angle);
            return angle;
        }

        private static Vector2 BotSwingInputPath(BotSwingState swing, float t)
        {
            if (swing == null) return Vector2.zero;

            if (t <= BOT_SWING_CONTACT_FRACTION)
            {
                float u = Smooth01(Mathf.Clamp01(t / BOT_SWING_CONTACT_FRACTION));
                return Vector2.Lerp(swing.StartAngle, swing.ContactAngle, u);
            }

            float followThroughT = Smooth01(Mathf.Clamp01((t - BOT_SWING_CONTACT_FRACTION) / (1f - BOT_SWING_CONTACT_FRACTION)));
            return Vector2.Lerp(swing.ContactAngle, swing.FinishAngle, followThroughT);
        }

        private static float Smooth01(float t)
        {
            return t * t * (3f - 2f * t);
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

        private static void ClearBotBatterStickInput(Player batter)
        {
            var input = batter?.PlayerInput;
            if (input == null) return;

            input.BladeAngleInput.ServerValue = 0;
            input.LookInput.ServerValue = false;
            input.TrackInput.ServerValue = false;
            input.ExtendLeftInput.ServerValue = false;
            input.ExtendRightInput.ServerValue = false;
        }

        private static void TrackBotSwingBladeVelocity(BotSwingState swing, float dt)
        {
            if (swing?.Stick == null || dt <= 0f) return;

            Vector3 blade = swing.Stick.BladeHandlePosition;
            Vector3 velocity = (blade - swing.LastBladePosition) / dt;
            if (velocity.sqrMagnitude > swing.PeakBladeVelocity.sqrMagnitude)
                swing.PeakBladeVelocity = velocity;
            swing.LastBladePosition = blade;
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

        private static bool ShouldBotSwingHit(BotSwingState swing)
        {
            if (swing?.Ball == null) return false;
            if (swing.WillMiss) return false;

            float bladeDist = Vector3.Distance(swing.Stick.BladeHandlePosition, swing.Ball.transform.position);
            if (bladeDist <= BOT_SWING_CONTACT_RADIUS) return true;

            bool atContactPoint = swing.Elapsed >= BOT_SWING_DURATION * BOT_SWING_CONTACT_FRACTION;
            if (!atContactPoint) return false;

            float contactDist = Vector3.Distance(swing.ContactPoint, swing.Ball.transform.position);
            return contactDist <= BOT_SWING_CONTACT_RADIUS * 1.35f;
        }

        private static void ApplyBotHit(BotSwingState swing)
        {
            if (swing?.Ball?.Rigidbody == null) return;

            Vector3 swingVelocity = swing.PeakBladeVelocity;
            Vector3 horizontal = new Vector3(swingVelocity.x, 0f, swingVelocity.z);
            Vector3 swingDir = horizontal.sqrMagnitude > 0.01f ? horizontal.normalized : CenterFieldDir;
            if (Vector3.Dot(swingDir, CenterFieldDir) < 0.1f)
                swingDir = CenterFieldDir;

            // Random horizontal spray (pull/push)
            float spray = UnityEngine.Random.Range(-BOT_HIT_ANGLE_VARIANCE, BOT_HIT_ANGLE_VARIANCE);
            swingDir = Quaternion.AngleAxis(spray, Vector3.up) * swingDir;

            // Random loft: negative = grounder, positive = fly ball
            float loft = UnityEngine.Random.Range(BOT_HIT_LOFT_MIN, BOT_HIT_LOFT_MAX);
            Vector3 hitDir = (swingDir + Vector3.up * loft).normalized;

            // Random exit speed
            float speedMult = UnityEngine.Random.Range(BOT_HIT_SPEED_MIN_MULT, BOT_HIT_SPEED_MAX_MULT);
            float baseSpeed = Mathf.Max(swingVelocity.magnitude * 0.85f, BOT_HIT_SPEED * BOT_HIT_SPEED_MIN_MULT);
            float exitSpeed = Mathf.Min(baseSpeed, BOT_HIT_SPEED) * speedMult;

            Rigidbody ballRb = swing.Ball.Rigidbody;
            ballRb.isKinematic = false;
            ballRb.constraints = RigidbodyConstraints.None;
            ballRb.linearVelocity = hitDir * exitSpeed;
            ballRb.angularVelocity = Vector3.Cross(Vector3.up, hitDir).normalized * BOT_SWING_ANGULAR_SPEED;

            StrikeZone.OnHitWithExitVelocity(
                swing.Batter.Username.Value.ToString(),
                exitSpeed,
                ballRb.linearVelocity);
        }

        private static bool TryPredictBotSwingContact(Puck ball, out Vector3 contactPoint, out float timeToContact, bool requireSwingWindow = true)
        {
            contactPoint = Vector3.zero;
            timeToContact = 0f;
            if (ball?.Rigidbody == null) return false;

            Vector3 pos = ball.transform.position;
            Vector3 velocity = ball.Rigidbody != null ? ball.Rigidbody.linearVelocity : Vector3.zero;
            float plateSpeed = Vector3.Dot(velocity, PitchToPlateDir);
            if (plateSpeed < 3f) return false;

            float distanceToContactPlane = Vector3.Dot(BotSwingContactPlane - pos, PitchToPlateDir);
            timeToContact = distanceToContactPlane / plateSpeed;
            float maxTimeToContact = requireSwingWindow
                ? BOT_SWING_DURATION * BOT_SWING_CONTACT_FRACTION
                : 1.25f;
            if (timeToContact < BOT_SWING_MIN_TIME_TO_CONTACT || timeToContact > maxTimeToContact)
                return false;

            Vector3 predicted = pos + velocity * Mathf.Max(0f, timeToContact);
            predicted.y = Mathf.Clamp(predicted.y, 0.55f, 2.4f);
            contactPoint = predicted;
            return true;
        }

        private static void UpdateBotRunners()
        {
            UpdateHeldBotRunners();
            UpdateStoppingBotRunners();
            if (runningBots.Count == 0) return;

            var pm = PlayerManager.Instance;
            if (pm == null) return;

            var toRemove = new List<ulong>();

            foreach (var kvp in new List<KeyValuePair<ulong, Vector3>>(runningBots))
            {
                ulong id    = kvp.Key;
                int targetBase = runningBotBaseTargets.TryGetValue(id, out int storedTargetBase)
                    ? NormalizeBaseIndex(storedTargetBase)
                    : FindNearestBaseIndex(kvp.Value);

                var player = pm.GetPlayerByClientId(id);
                if (player?.PlayerBody == null || player.PlayerInput == null)
                {
                    toRemove.Add(id);
                    runningBotBaseTargets.Remove(id);
                    continue;
                }

                if (!BaseRunnerTracker.IsLiveRunner(id))
                {
                    ClearRunnerInput(player, stop: true);
                    stoppingBots[id] = Time.time + BOT_RUN_STOP_HOLD_SECONDS;
                    toRemove.Add(id);
                    runningBotBaseTargets.Remove(id);
                    continue;
                }

                if (!BaseRunnerTracker.TryGetRunnerLastBase(id, out int currentBase))
                {
                    ClearRunnerInput(player, stop: true);
                    toRemove.Add(id);
                    runningBotBaseTargets.Remove(id);
                    continue;
                }

                Vector3 pos  = player.PlayerBody.transform.position;
                if (currentBase == targetBase)
                {
                    Vector3 holdBase = BaseRunnerTracker.GetBasePosition(targetBase);
                    ClearRunnerInput(player, stop: true);
                    holdingRunnerTargets[id] = holdBase;
                    holdingRunnerBaseTargets[id] = targetBase;
                    toRemove.Add(id);
                    runningBotBaseTargets.Remove(id);
                    continue;
                }

                int waypointBase = GetNextBaseToward(currentBase, targetBase);
                Vector3 target = BaseRunnerTracker.GetBasePosition(waypointBase);
                runningBots[id] = target;
                float dist = Vector3.Distance(pos, target); // 3D distance to match BaseRunnerTracker

                if (ShouldYieldToRunnerAhead(id, currentBase, targetBase, pm, out _))
                {
                    ClearRunnerInput(player, stop: true);
                    continue;
                }

                if (dist <= ARRIVE_DIST)
                {
                    ClearRunnerInput(player, stop: true);
                    holdingRunnerTargets[id] = target;
                    holdingRunnerBaseTargets[id] = waypointBase;
                    toRemove.Add(id);
                    runningBotBaseTargets.Remove(id);
                    Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot {id} arrived at runner target");
                    continue;
                }

                ApplyRunnerInput(player, target, dist);
            }

            foreach (ulong id in toRemove)
                runningBots.Remove(id);
        }

        private static void UpdateHeldBotRunners()
        {
            if (holdingRunnerTargets.Count == 0) return;

            var pm = PlayerManager.Instance;
            if (pm == null) return;

            var toRemove = new List<ulong>();
            foreach (var kvp in holdingRunnerTargets)
            {
                ulong id = kvp.Key;
                Vector3 target = kvp.Value;

                Player player = pm.GetPlayerByClientId(id);
                if (player?.PlayerBody == null || player.PlayerInput == null || !BaseRunnerTracker.IsLiveRunner(id))
                {
                    ClearRunnerInput(player, stop: false);
                    toRemove.Add(id);
                    holdingRunnerBaseTargets.Remove(id);
                    continue;
                }

                float dist = Vector3.Distance(player.PlayerBody.transform.position, target);
                if (dist > BOT_RUN_HOLD_REACQUIRE_DIST)
                {
                    runningBots[id] = target;
                    runningBotBaseTargets[id] = holdingRunnerBaseTargets.TryGetValue(id, out int baseTarget)
                        ? baseTarget
                        : FindNearestBaseIndex(target);
                    ClearRunnerInput(player, stop: false);
                    toRemove.Add(id);
                    holdingRunnerBaseTargets.Remove(id);
                    Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot {id} drifted off base, reacquiring target");
                    continue;
                }

                ClearRunnerInput(player, stop: true);
            }

            foreach (ulong id in toRemove)
                holdingRunnerTargets.Remove(id);
        }

        private static void UpdateStoppingBotRunners()
        {
            if (stoppingBots.Count == 0) return;

            var toRemove = new List<ulong>();
            foreach (var kvp in stoppingBots)
            {
                if (Time.time >= kvp.Value)
                {
                    ClearRunnerInput(kvp.Key, stop: false);
                    toRemove.Add(kvp.Key);
                }
                else
                {
                    ClearRunnerInput(kvp.Key, stop: true);
                }
            }

            foreach (ulong id in toRemove)
                stoppingBots.Remove(id);
        }

        private static int NormalizeBaseIndex(int baseIdx)
        {
            baseIdx %= 4;
            return baseIdx < 0 ? baseIdx + 4 : baseIdx;
        }

        private static int FindNearestBaseIndex(Vector3 pos)
        {
            int best = 1;
            float bestDistSq = float.MaxValue;
            for (int i = 0; i <= 3; i++)
            {
                Vector3 delta = pos - BaseRunnerTracker.GetBasePosition(i);
                float distSq = delta.sqrMagnitude;
                if (distSq >= bestDistSq) continue;

                bestDistSq = distSq;
                best = i;
            }

            return best;
        }

        private static int GetNextBaseToward(int currentBase, int targetBase)
        {
            currentBase = NormalizeBaseIndex(currentBase);
            targetBase = NormalizeBaseIndex(targetBase);
            if (currentBase == targetBase) return currentBase;
            return (currentBase + 1) % 4;
        }

        private static bool ShouldYieldToRunnerAhead(
            ulong runnerId,
            int currentBase,
            int targetBase,
            PlayerManager pm,
            out ulong blockerId)
        {
            blockerId = ulong.MaxValue;
            if (!TryGetRunnerProgress(runnerId, pm, out float myProgress)) return false;

            float targetProgress = NormalizeTargetProgress(currentBase, targetBase);
            foreach (ulong otherId in BaseRunnerTracker.GetLiveRunners())
            {
                if (otherId == runnerId) continue;
                if (!TryGetRunnerProgress(otherId, pm, out float otherProgress)) continue;
                if (otherProgress <= myProgress) continue;
                if (otherProgress > targetProgress + 0.05f) continue;

                if (otherProgress - myProgress <= BOT_RUN_NO_PASS_PROGRESS_GAP)
                {
                    blockerId = otherId;
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetRunnerProgress(ulong runnerId, PlayerManager pm, out float progress)
        {
            progress = 0f;
            if (!BaseRunnerTracker.TryGetRunnerLastBase(runnerId, out int baseIdx)) return false;

            Player player = pm.GetPlayerByClientId(runnerId);
            if (player?.PlayerBody == null) return false;

            baseIdx = NormalizeBaseIndex(baseIdx);
            int nextBase = (baseIdx + 1) % 4;
            Vector3 start = BaseRunnerTracker.GetBasePosition(baseIdx);
            Vector3 end = BaseRunnerTracker.GetBasePosition(nextBase);
            Vector3 segment = end - start;
            Vector3 pos = player.PlayerBody.transform.position - start;
            segment.y = 0f;
            pos.y = 0f;

            float t = segment.sqrMagnitude > 0.001f
                ? Mathf.Clamp01(Vector3.Dot(pos, segment) / segment.sqrMagnitude)
                : 0f;
            progress = baseIdx + t;
            return true;
        }

        private static float NormalizeTargetProgress(int currentBase, int targetBase)
        {
            currentBase = NormalizeBaseIndex(currentBase);
            targetBase = NormalizeBaseIndex(targetBase);
            if (targetBase == currentBase) return currentBase;
            if (targetBase > currentBase) return targetBase;
            return targetBase + 4f;
        }

        private static void ApplyRunnerInput(Player player, Vector3 target, float dist)
        {
            var input = player.PlayerInput;
            var body = player.PlayerBody;
            if (input == null || body?.Rigidbody == null) return;
            if (body.Rigidbody.isKinematic) return;

            body.Server_Unfreeze();
            player.Stick?.Server_Unfreeze();

            Vector3 toTarget = new Vector3(target.x - body.transform.position.x, 0f, target.z - body.transform.position.z);
            if (toTarget.sqrMagnitude < 0.001f)
            {
                ClearRunnerInput(player, stop: true);
                return;
            }

            Vector3 desiredDir = toTarget.normalized;
            Vector3 forward = new Vector3(body.transform.forward.x, 0f, body.transform.forward.z);
            if (forward.sqrMagnitude < 0.001f)
                forward = desiredDir;
            else
                forward.Normalize();

            float signedAngle = Vector3.SignedAngle(forward, desiredDir, Vector3.up);
            float absAngle = Mathf.Abs(signedAngle);
            float turnInput = absAngle > BOT_RUN_TURN_DEADZONE_DEG ? Mathf.Sign(signedAngle) : 0f;
            bool moveForward = absAngle < BOT_RUN_FORWARD_MAX_ANGLE_DEG;
            bool sprint = moveForward
                       && dist > BOT_RUN_SPRINT_MIN_DIST
                       && absAngle < BOT_RUN_SPRINT_MAX_ANGLE_DEG
                       && body.Stamina.Value > BOT_RUN_SPRINT_MIN_STAMINA;
            bool brake = dist < BOT_RUN_BRAKE_DIST || absAngle > BOT_RUN_FORWARD_MAX_ANGLE_DEG;

            input.MoveInput.ServerValue = new Vector2(turnInput, moveForward ? 1f : 0f);
            input.SprintInput.ServerValue = sprint;
            input.StopInput.ServerValue = brake;
            input.SlideInput.ServerValue = false;
            input.LateralLeftInput.ServerValue = false;
            input.LateralRightInput.ServerValue = false;
            input.TrackInput.ServerValue = false;
            input.LookInput.ServerValue = false;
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

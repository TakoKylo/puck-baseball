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
    //             through PlayerBodyV2/Movement so sprint, stamina, turning,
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
        private const float BOT_SWING_DURATION = 0.24f;
        private const float BOT_SWING_CONTACT_FRACTION = 0.58f;
        private const float BOT_SWING_MIN_TIME_TO_CONTACT = -0.04f;
        private const float BOT_SWING_MAX_BLADE_SPEED = 72f;
        private const float BOT_SWING_ANGULAR_SPEED = 36f;
        private const float BOT_SWING_CONTACT_RADIUS = 2.6f;
        private const float BOT_SWING_START_BACKSTOP = 3.2f;
        private const float BOT_SWING_FOLLOW_THROUGH = 6.5f;
        private const float BOT_SWING_SIDE_LOAD = 0.75f;
        private const float BOT_READY_MAX_STEP = 0.75f;
        private const float BOT_HIT_SPEED = 42f;
        private const float BOT_HIT_LOFT = 0.22f;
        private const float AUTO_PITCH_DELAY = 3f;
        private const float LOCK_TICK       = 0.1f; // how often to refresh player lock states
        private static readonly Vector3 BotSwingContactPlane = new Vector3(-0.474f, 1.2f, 0.540f);
        private static readonly Vector3 BotDefaultContactPoint = new Vector3(-0.474f, 1.15f, 0.540f);
        private static readonly Vector3 PitchToPlateDir =
            new Vector3(PosHome.x - (-13.576f), 0f, PosHome.z - 13.581f).normalized;

        // ── State ────────────────────────────────────────────────────────────
        private static bool  swingFired     = false;
        private static float prePitchTimer  = 0f;
        private        float lockTimer      = 0f;
        private static BotSwingState activeBotSwing = null;

        // bot clientId → base position they're running toward
        private static readonly Dictionary<ulong, Vector3> runningBots
            = new Dictionary<ulong, Vector3>();
        private static readonly Dictionary<ulong, Vector3> holdingRunnerTargets
            = new Dictionary<ulong, Vector3>();
        private static readonly Dictionary<ulong, float> stoppingBots
            = new Dictionary<ulong, float>();

        private sealed class BotSwingState
        {
            public Player Batter;
            public Stick Stick;
            public Puck Ball;
            public Vector3 ContactPoint;
            public Vector3 StartBlade;
            public Vector3 FinishBlade;
            public float Elapsed;
            public bool RegisteredHit;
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

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnGamePhaseChanged", OnPhaseChanged);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnGamePhaseChanged", OnPhaseChanged);
            }
            catch { }

            ClearAllRunnerMovement();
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
            var phase = (GamePhase)msg["newGamePhase"];
            if (phase == GamePhase.FaceOff || phase == GamePhase.Warmup)
            {
                ClearAllRunnerMovement();
                swingFired    = false;
                prePitchTimer = 0f;
                ClearActiveBotSwing(resetStick: true);
            }
        }

        // ── Public API ───────────────────────────────────────────────────────

        // Called by StrikeZone.OnPitchFired so each new pitch resets both swing and pitch timer.
        public static void OnPitchFired()
        {
            swingFired    = false;
            prePitchTimer = 0f;
            ClearActiveBotSwing(resetStick: true);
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
                if (!DebugCommandHandler.IsFakeClientId(runnerId)) continue;

                runningBots[runnerId] = GetBasePos(kvp.Value);
                holdingRunnerTargets.Remove(runnerId);
                stoppingBots.Remove(runnerId);
                ClearRunnerInput(runnerId, stop: false);
                queued++;
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot {runnerId} advancing to base {kvp.Value} ({reason})");
            }

            if (queued > 0)
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {queued} bot runner(s) moving ({runningBots.Count} active)");
        }

        public static void StopRunnerMovement(ulong runnerId, bool brake = true)
        {
            runningBots.Remove(runnerId);
            holdingRunnerTargets.Remove(runnerId);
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
            holdingRunnerTargets.Clear();
            stoppingBots.Clear();
        }

        // ── Per-frame ─────────────────────────────────────────────────────────

        private void Update()
        {
            if (!NetworkManager.Singleton.IsServer) return;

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
            if (!NetworkManager.Singleton.IsServer) return;
            if (activeBotSwing == null)
                HoldBotBatterReadyPose(Time.fixedDeltaTime);
            UpdateBotSwing(Time.fixedDeltaTime);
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

            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            // Ball is "active" during a foul arc OR during InPlay state
            bool ballActive = FoulDetector.BallInPlay
                           || GameStateManager.CurrentState == BaseballState.InPlay;

            ulong batterId = BatterManager.CurrentBatterClientId ?? ulong.MaxValue;
            ulong pitcherId = GetFieldingTeamPitcher() ?? ulong.MaxValue;

            foreach (var player in pm.GetPlayers())
            {
                if (player?.PlayerBody == null) continue;

                bool isRunner  = BaseRunnerTracker.IsLiveRunner(player.OwnerClientId);
                bool isBatter  = player.OwnerClientId == batterId;
                bool isBotBatter = isBatter && DebugCommandHandler.IsFakeClientId(player.OwnerClientId);
                bool isFielder = player.Team.Value == InningManager.FieldingTeam;
                bool isHumanPitcher = player.OwnerClientId == pitcherId
                                   && !DebugCommandHandler.IsFakeClientId(player.OwnerClientId);
                bool isBench   = player.Team.Value == InningManager.BattingTeam
                               && !isBatter && !isRunner;

                bool shouldLock;
                if (isRunner)        shouldLock = false;                        // always free
                else if (isBench)    shouldLock = true;                         // always frozen
                else if (isBotBatter) shouldLock = true;                         // body locked, stick controlled by AI
                else if (isBatter)   shouldLock = !StrikeZone.IsPitchActive && !FoulDetector.BallInPlay; // free during pitch or foul arc
                else if (isFielder)  shouldLock = !ballActive
                                               && !isHumanPitcher
                                               && !(PitchRecorder.IsRecording && player.OwnerClientId == PitchRecorder.RecordingPitcherClientId)
                                               && !(PitchRecorder.IsPlaying   && player.OwnerClientId == PitchRecorder.PlaybackPitcherClientId);
                else                 shouldLock = true;

                SetPlayerLocked(player, shouldLock, keepStickFree: isBatter);
            }
        }

        private static void SetPlayerLocked(Player player, bool locked, bool keepStickFree)
        {
            if (player?.PlayerBody == null) return;

            var body = player.PlayerBody;
            Stick stick = player.Stick;
            bool targetStickLocked = locked && !keepStickFree;
            bool hasStick = stick?.Rigidbody != null;
            bool bodyLocked = body.Rigidbody.constraints == RigidbodyConstraints.FreezeAll;
            bool stickLocked = !hasStick || stick.Rigidbody.constraints == RigidbodyConstraints.FreezeAll;
            bool bodyKinematic = body.Rigidbody.isKinematic;
            bool stickKinematic = hasStick && stick.Rigidbody.isKinematic;

            if (!bodyKinematic && !stickKinematic && bodyLocked == locked && stickLocked == targetStickLocked)
                return;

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

        private static void CheckAutoPitch()
        {
            if (GameStateManager.CurrentState != BaseballState.PrePitch)
            {
                prePitchTimer = 0f;
                return;
            }

            // Only auto-pitch when the fielding team's pitcher is a bot
            ulong? pitcherId = GetFieldingTeamPitcher();
            if (!pitcherId.HasValue || !DebugCommandHandler.IsFakeClientId(pitcherId.Value)) return;

            prePitchTimer += Time.deltaTime;
            if (prePitchTimer >= AUTO_PITCH_DELAY)
            {
                prePitchTimer = 0f;
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: pitcher bot auto-pitching");
                if (!PitchRecorder.Server_PlayRecordedPitch(pitcherId.Value))
                    BallManager.Server_Pitch();
            }
        }

        public static ulong? GetFieldingTeamPitcher()
        {
            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return null;
            foreach (var player in pm.GetPlayers())
            {
                if (player == null) continue;
                if (player.Team.Value != InningManager.FieldingTeam) continue;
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
            if (!DebugCommandHandler.IsFakeClientId(batterId)) return;

            var ball = BallManager.CurrentBall;
            if (ball == null) return;

            if (!TryPredictBotSwingContact(ball, out Vector3 contactPoint, out float timeToContact)) return;

            swingFired = true;

            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            Player batter = pm?.GetPlayerByClientId(batterId);
            if (batter?.Stick?.Rigidbody == null)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BotAIManager: bot batter has no stick to swing");
                return;
            }

            StartBotSwing(batter, ball, contactPoint, timeToContact);
        }

        private static void HoldBotBatterReadyPose(float dt)
        {
            if (!BatterManager.CurrentBatterClientId.HasValue) return;
            ulong batterId = BatterManager.CurrentBatterClientId.Value;
            if (!DebugCommandHandler.IsFakeClientId(batterId)) return;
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
            DriveStickBladeKinematic(stick, BuildLoadedBladePoint(contactPoint), BotSwingRotation(), BOT_READY_MAX_STEP);
        }

        private static Player GetPlayerByClientId(ulong clientId)
        {
            return NetworkBehaviourSingleton<PlayerManager>.Instance?.GetPlayerByClientId(clientId);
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

            activeBotSwing = null;
        }

        private static void StartBotSwing(Player batter, Puck ball, Vector3 contactPoint, float timeToContact)
        {
            Stick stick = batter.Stick;

            activeBotSwing = new BotSwingState
            {
                Batter = batter,
                Stick = stick,
                Ball = ball,
                ContactPoint = contactPoint,
                StartBlade = BuildLoadedBladePoint(contactPoint),
                FinishBlade = BuildFollowThroughPoint(contactPoint),
                Elapsed = 0f,
                RegisteredHit = false
            };

            SetPlayerLocked(batter, true, keepStickFree: true);
            if (batter.PlayerBody?.Rigidbody != null)
            {
                batter.PlayerBody.Rigidbody.linearVelocity = Vector3.zero;
                batter.PlayerBody.Rigidbody.angularVelocity = Vector3.zero;
            }
            DriveStickBladeKinematic(stick, activeBotSwing.StartBlade, BotSwingRotation(), maxStep: 0f);
            stick.Rigidbody.isKinematic = true;
            stick.Rigidbody.constraints = RigidbodyConstraints.None;
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {batter.Username.Value} starts physical swing at {contactPoint} ttc={timeToContact:F2}");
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
            Vector3 targetBlade = SwingPath(swing, t);

            Rigidbody rb = swing.Stick.Rigidbody;
            rb.isKinematic = true;
            rb.constraints = RigidbodyConstraints.None;
            DriveStickBladeKinematic(swing.Stick, targetBlade, BotSwingRotation(), BOT_SWING_MAX_BLADE_SPEED * dt);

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

        private static Vector3 BuildLoadedBladePoint(Vector3 contactPoint)
        {
            Vector3 sideDir = Vector3.Cross(Vector3.up, CenterFieldDir).normalized;
            return contactPoint
                 + PitchToPlateDir * BOT_SWING_START_BACKSTOP
                 + sideDir * BOT_SWING_SIDE_LOAD
                 + Vector3.up * 0.25f;
        }

        private static Vector3 BuildFollowThroughPoint(Vector3 contactPoint)
        {
            Vector3 sideDir = Vector3.Cross(Vector3.up, CenterFieldDir).normalized;
            return contactPoint
                 + CenterFieldDir * BOT_SWING_FOLLOW_THROUGH
                 - sideDir * (BOT_SWING_SIDE_LOAD * 0.35f)
                 + Vector3.up * 0.15f;
        }

        private static Quaternion BotSwingRotation()
        {
            return Quaternion.LookRotation(CenterFieldDir, Vector3.up);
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

            Vector3 swingDir = (swing.FinishBlade - swing.StartBlade).normalized;
            Vector3 hitDir = (swingDir + Vector3.up * BOT_HIT_LOFT).normalized;

            Rigidbody ballRb = swing.Ball.Rigidbody;
            ballRb.isKinematic = false;
            ballRb.constraints = RigidbodyConstraints.None;
            ballRb.linearVelocity = hitDir * BOT_HIT_SPEED;
            ballRb.angularVelocity = Vector3.Cross(Vector3.up, hitDir).normalized * BOT_SWING_ANGULAR_SPEED;

            StrikeZone.OnHitWithExitVelocity(
                swing.Batter.Username.Value.ToString(),
                BOT_HIT_SPEED,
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

        private static Vector3 SwingPath(BotSwingState swing, float t)
        {
            if (t <= BOT_SWING_CONTACT_FRACTION)
            {
                float u = Mathf.Clamp01(t / BOT_SWING_CONTACT_FRACTION);
                return Vector3.Lerp(swing.StartBlade, swing.ContactPoint, u * u);
            }

            float followThroughT = Mathf.Clamp01((t - BOT_SWING_CONTACT_FRACTION) / (1f - BOT_SWING_CONTACT_FRACTION));
            return Vector3.Lerp(swing.ContactPoint, swing.FinishBlade, followThroughT);
        }

        private static void UpdateBotRunners()
        {
            UpdateHeldBotRunners();
            UpdateStoppingBotRunners();
            if (runningBots.Count == 0) return;

            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            var toRemove = new List<ulong>();

            foreach (var kvp in runningBots)
            {
                ulong id    = kvp.Key;
                Vector3 target = kvp.Value;

                var player = pm.GetPlayerByClientId(id);
                if (player?.PlayerBody == null || player.PlayerInput == null)
                {
                    toRemove.Add(id);
                    continue;
                }

                if (!BaseRunnerTracker.IsLiveRunner(id))
                {
                    ClearRunnerInput(player, stop: true);
                    stoppingBots[id] = Time.time + BOT_RUN_STOP_HOLD_SECONDS;
                    toRemove.Add(id);
                    continue;
                }

                Vector3 pos  = player.PlayerBody.transform.position;
                float   dist = Vector3.Distance(pos, target); // 3D distance to match BaseRunnerTracker

                if (dist <= ARRIVE_DIST)
                {
                    ClearRunnerInput(player, stop: true);
                    holdingRunnerTargets[id] = target;
                    toRemove.Add(id);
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

            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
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
                    continue;
                }

                float dist = Vector3.Distance(player.PlayerBody.transform.position, target);
                if (dist > BOT_RUN_HOLD_REACQUIRE_DIST)
                {
                    runningBots[id] = target;
                    ClearRunnerInput(player, stop: false);
                    toRemove.Add(id);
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
                       && body.Stamina > BOT_RUN_SPRINT_MIN_STAMINA;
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

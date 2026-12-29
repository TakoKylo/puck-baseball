#if !CLIENT_BUILD
using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Manages the single baseball (puck) on the field.
    // Spawns it at the pitcher's mound on game start and respawns it when it goes out of play.
    public class BallManager : MonoBehaviour
    {
        private static BallManager instance;

        private static Puck currentBall = null;
        private static Puck passedBall = null; // a pitch nobody hit, on its way to the catcher
        private static bool initialized = false;

        // Pitcher position from SpawnPointManager
        private static readonly Vector3 PitcherSpawn = new Vector3(-13.576f, 0.500f, 13.581f);

        // Ball is "out of play" when it travels beyond this distance from home plate
        private const float OUT_OF_PLAY_DIST = 200f; // only fires if ball leaves the stadium entirely
        private static readonly Vector3 HomePlate = new Vector3(-0.257f, 0f, 0.253f);

        private float checkTimer = 0f;
        private const float CHECK_INTERVAL = 1f;
        private const float MANUAL_PITCH_MIN_SPEED = 7f;
        private const float MANUAL_PITCH_DIRECTION_DOT = 0.45f;
        private const float MANUAL_PITCH_MAX_MOUND_DIST = 7f;
        private const float MOUND_RADIUS = 5f;
        private const float SETTLE_SPEED = 2f;       // slower than this on the mound, the ball comes to rest
        private const float SETTLE_DAMPING = 6f;     // per second
        private const float PITCHER_REACH = 2.7f;    // from the pitcher to as far as the stick gets
        private const float MOUND_SPOT = 0.3f;       // this close to where it spawns, the ball counts as put back
        private const float FAILED_PITCH_SPEED = 3f; // out of reach and slower than this
        private const float FAILED_PITCH_SECONDS = 2f;
        public static Vector3 MoundPosition => PitcherSpawn;
        private static readonly Vector3 PitchToPlateDir =
            new Vector3(HomePlate.x - PitcherSpawn.x, 0f, HomePlate.z - PitcherSpawn.z).normalized;
        // Where a pitch starts when nobody has the ball in hand
        public static Vector3 PitchStart => PitcherSpawn + PitchToPlateDir * 2f + Vector3.up * 0.7f;

        // Slight delay between respawns to let the current ball settle
        private static Coroutine respawnCoroutine = null;

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballBallManager");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BallManager>();

            ModeEvents.Subscribe<LevelSpawned>(OnLevelStarted);
            ModeEvents.Subscribe<GameStateChanged>(OnGamePhaseChanged);

            // Expose Server_RespawnBall through Shared/ServerHooks so
            // InningManager (Shared) can request a respawn at the start of a
            // new inning without referencing this server-only class directly.
            ServerHooks.RespawnBall = () => Server_RespawnBall();

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] BallManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                ModeEvents.Unsubscribe<LevelSpawned>(OnLevelStarted);
                ModeEvents.Unsubscribe<GameStateChanged>(OnGamePhaseChanged);
            }
            catch { }

            currentBall = null;
            passedBall = null;
            respawnCoroutine = null;
            ServerHooks.RespawnBall = () => { };

            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] BallManager shutdown");
        }

        // ── Events ───────────────────────────────────────────────────────────

        private static void OnLevelStarted(LevelSpawned _)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            Debug.Log($"[{Plugin.MOD_NAME}] BallManager: level started, scheduling ball spawn");
            instance?.StartCoroutine(SpawnAfterDelay(2f));
        }

        private static void OnGamePhaseChanged(GameStateChanged message)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            if (!PuckApiCompat.TryGetGamePhaseChange(message, out _, out var newPhase)) return;
            if (newPhase == GamePhase.FaceOff)
            {
                Server_RespawnBall();
            }
            else if (newPhase == GamePhase.Warmup)
            {
                StrikeZone.Reset();
                FoulDetector.ClearBallInPlay();
                GameStateManager.TransitionTo(BaseballState.PrePitch);
                DespawnBall();
                instance?.StartCoroutine(SpawnAfterDelay(2f));
            }
        }

        // ── Update: out-of-play monitor ──────────────────────────────────────

        private void Update()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            if (!IsWarmupPhase())
            {
                FoulDetector.Tick(Time.deltaTime);
                ZoneDetector.Tick(Time.deltaTime);
                UpdateLastIntentionalStickPlay();
                if (PitchingServer.BallInHand)
                {
                    failedPitchTimer = 0f;
                }
                else
                {
                    CheckManualPitchFired();
                    CheckPickoffThrow();
                    CheckFailedPitch();
                    SettleOnMound();
                }
            }

            checkTimer += Time.deltaTime;
            if (checkTimer < CHECK_INTERVAL) return;
            checkTimer = 0f;

            CheckBallInPlay();
        }

        private void FixedUpdate()
        {
            if (NetworkManager.Singleton?.IsServer == true) StrikeZone.Tick(Time.fixedDeltaTime);
        }

        public static bool IsWarmupPhase()
        {
            var gm = Managers.Game;
            return gm != null && gm.Phase == GamePhase.Warmup;
        }

        private static void UpdateLastIntentionalStickPlay()
        {
            if (currentBall == null) return;
            Vector3 ballPos = currentBall.transform.position;

            foreach (var stick in SwingDetector.ActiveSticks)
            {
                if (stick == null || stick.Player == null) continue;
                if (Vector3.Distance(stick.BladeHandlePosition, ballPos) <= LAST_TOUCH_RADIUS)
                    TryRegisterStickPlay(stick, "near-puck");
            }
        }

        private static void CheckManualPitchFired()
        {
            if (!IsBallLive || currentBall.Rigidbody == null) return;
            if (StrikeZone.IsPitchActive) return;
            if (GameStateManager.CurrentState != BaseballState.PrePitch) return;

            Vector3 position = currentBall.transform.position;
            Vector3 moundDelta = new Vector3(position.x - PitcherSpawn.x, 0f, position.z - PitcherSpawn.z);
            if (moundDelta.magnitude > MANUAL_PITCH_MAX_MOUND_DIST) return;

            Vector3 velocity = currentBall.Rigidbody.linearVelocity;
            float speed = velocity.magnitude;
            if (speed < MANUAL_PITCH_MIN_SPEED) return;

            Vector3 horizontal = new Vector3(velocity.x, 0f, velocity.z);
            if (horizontal.sqrMagnitude < 0.01f) return;
            if (Vector3.Dot(horizontal.normalized, PitchToPlateDir) < MANUAL_PITCH_DIRECTION_DOT) return;

            Debug.Log($"[{Plugin.MOD_NAME}] BallManager: manual pitch detected speed={speed:F1}");
            StrikeZone.OnPitchFired(speed);
        }

        // The pitcher threw to a base, or lost the ball: everyone may play it, and runners are at risk.
        private static void CheckPickoffThrow()
        {
            if (!IsBallLive || StrikeZone.IsPitchActive || PitchRecorder.IsPlaying) return;
            if (GameStateManager.CurrentState != BaseballState.PrePitch || !BaseRunnerTracker.HasRunners) return;
            if (DistanceFromMound() <= MOUND_RADIUS) return;

            if (PuckLastTouchedByTeam != InningManager.FieldingTeam && !BaseRunnerTracker.IsFielderNear(currentBall.transform.position))
            {
                Debug.Log($"[{Plugin.MOD_NAME}] BallManager: nobody threw the ball at {currentBall.transform.position}, back to the mound");
                Server_ResetBallToMound();
                return;
            }

            Server_GiveToFieldingTeam();
            BaseRunnerTracker.BeginPlay("ball left the mound", steal: true);
        }

        // A throw that was too weak to be a pitch ends up out of the pitcher's reach, so it goes back.
        // With runners on base, a ball that left the mound is a pickoff throw instead.
        private static float failedPitchTimer;

        private static void CheckFailedPitch()
        {
            bool failed = currentBall?.Rigidbody != null
                && GameStateManager.CurrentState == BaseballState.PrePitch
                && !StrikeZone.IsPitchActive && !PitchRecorder.IsPlaying
                && (DistanceFromMound() > MOUND_RADIUS ? !BaseRunnerTracker.HasRunners : IsOutOfPitchersReach())
                && currentBall.Rigidbody.linearVelocity.magnitude < FAILED_PITCH_SPEED;
            failedPitchTimer = failed ? failedPitchTimer + Time.deltaTime : 0f;
            if (failedPitchTimer < FAILED_PITCH_SECONDS) return;

            failedPitchTimer = 0f;
            Debug.Log($"[{Plugin.MOD_NAME}] BallManager: too weak for a pitch, ball back to the mound");
            Server_ResetBallToMound();
        }

        // Measured from the pitcher, who stands beside the ball and may walk after it.
        private static bool IsOutOfPitchersReach()
        {
            if (DistanceFromMound() <= MOUND_SPOT) return false;
            ulong? id = BotAIManager.GetFieldingTeamPitcher();
            PlayerBody body = id.HasValue ? PuckPlayers.ByClientId(id.Value)?.PlayerBody : null;
            if (body == null) return true;
            Vector3 way = currentBall.transform.position - body.transform.position;
            return new Vector2(way.x, way.z).magnitude > PITCHER_REACH;
        }

        // The ground has no friction, so the pitcher's stick only has to brush against the ball to make
        // it slide out of reach.
        private static void SettleOnMound()
        {
            if (GameStateManager.CurrentState != BaseballState.PrePitch || StrikeZone.IsPitchActive || !IsBallOnMound()) return;
            Rigidbody rb = currentBall.Rigidbody;
            if (rb.isKinematic || rb.linearVelocity.magnitude > SETTLE_SPEED) return;
            Vector3 velocity = rb.linearVelocity * Mathf.Exp(-SETTLE_DAMPING * Time.deltaTime);
            rb.linearVelocity = new Vector3(velocity.x, rb.linearVelocity.y, velocity.z);
        }

        private static float DistanceFromMound()
        {
            Vector3 position = currentBall.transform.position;
            return new Vector2(position.x - PitcherSpawn.x, position.z - PitcherSpawn.z).magnitude;
        }

        public static bool IsBallOnMound() =>
            currentBall?.Rigidbody != null
            && DistanceFromMound() <= MOUND_RADIUS
            && (currentBall.Rigidbody.isKinematic || currentBall.Rigidbody.linearVelocity.magnitude < 3f);

        // The pitcher can throw, and runners can advance and be put out. Not while the teams change sides,
        // not between plays, and not after a foul.
        public static bool IsBallLive =>
            currentBall != null
            && !FoulDetector.FoulDead
            && GameStateManager.CurrentState != BaseballState.PlayDead
            && Managers.Game?.Phase == GamePhase.Play;

        private void CheckBallInPlay()
        {
            if (currentBall == null)
            {
                if (respawnCoroutine == null) Server_RespawnBall();
                return;
            }

            Vector3 pos = currentBall.transform.position;

            // Ball fell through the floor — always recover
            if (pos.y < -5f)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] BallManager: ball underground, respawning");
                Server_RespawnBall();
                return;
            }

            // During InPlay the ball can be anywhere on the field.
            // BaseRunnerTracker's runners-settled logic ends the play naturally.
            if (GameStateManager.CurrentState == BaseballState.InPlay) return;

            // Outside InPlay: only respawn truly lost balls (left the stadium).
            float dist = Vector3.Distance(pos, HomePlate);
            if (dist > OUT_OF_PLAY_DIST)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] BallManager: ball lost (dist={dist:F1}), respawning");
                Server_RespawnBall();
            }

            // Also despawn any extra pucks (vanilla pucks that slipped through)
            try
            {
                foreach (var p in PuckPucks.All)
                {
                    if (p == currentBall) continue;
                    Debug.Log($"[{Plugin.MOD_NAME}] BallManager: despawning extra puck {p.NetworkObjectId}");
                    PuckPucks.Server_Despawn(p);
                }
            }
            catch { }
        }

        // ── Ball spawning ────────────────────────────────────────────────────

        // Force/tag outs only become eligible after the fielding team actively plays the puck.
        public static ulong PuckLastTouchedByClientId { get; private set; } = ulong.MaxValue;
        public static PlayerTeam PuckLastTouchedByTeam { get; private set; } = PlayerTeam.None;
        private const float LAST_TOUCH_RADIUS = 1.75f;
        private const float INTENTIONAL_STICK_ANGULAR_SPEED = 5.5f;
        private const float INTENTIONAL_BLADE_TARGET_SPEED = 6f;
        private const float INTENTIONAL_STICK_ONLY_SPEED = 4f;

        // The debug menu's pitch
        public static float PitchSpeed  = 25f;
        public static float PitchAimY   = 3.5f;

        public static void RegisterBatterHit()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            ulong batterId = BatterManager.CurrentBatterClientId ?? ulong.MaxValue;
            Player player = null;
            try
            {
                player = batterId != ulong.MaxValue
                    ? PuckPlayers.ByClientId(batterId)
                    : null;
            }
            catch { }

            PlayerTeam team = player?.Team ?? InningManager.BattingTeam;
            string playerName = player?.Username ?? "batter";
            SetPuckLastPlayedBy(batterId, team, playerName, "batter-hit", forceLog: true);
        }

        public static bool TryRegisterStickPlay(Stick stick, string reason = "stick")
        {
            if (NetworkManager.Singleton?.IsServer != true) return false;
            if (stick?.Player == null || stick.Rigidbody == null) return false;
            // The batting team may not play the ball. The batter's hit is registered on its own.
            if (stick.Player.Team != InningManager.FieldingTeam) return false;
            if (!IsIntentionalStickPlay(stick)) return false;

            SetPuckLastPlayedBy(
                stick.Player.OwnerClientId,
                stick.Player.Team,
                stick.Player.Username,
                reason);
            return true;
        }

        public static void RegisterStickControl(Stick stick, string reason = "stick-control")
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (stick?.Player == null) return;

            SetPuckLastPlayedBy(
                stick.Player.OwnerClientId,
                stick.Player.Team,
                stick.Player.Username,
                reason,
                forceLog: true);
        }

        // A ball that wasn't hit belongs to the defence, whoever touched it last.
        public static void Server_GiveToFieldingTeam()
        {
            PuckLastTouchedByClientId = ulong.MaxValue;
            PuckLastTouchedByTeam = InningManager.FieldingTeam;
        }

        private static bool IsIntentionalStickPlay(Stick stick)
        {
            float angularSpeed = stick.Rigidbody.angularVelocity.magnitude;
            if (angularSpeed >= INTENTIONAL_STICK_ANGULAR_SPEED)
                return true;

            float targetSpeed = stick.StickPositioner != null
                ? stick.StickPositioner.BladeTargetVelocity.magnitude
                : 0f;
            if (targetSpeed >= INTENTIONAL_BLADE_TARGET_SPEED)
                return true;

            float bladePointSpeed = stick.Rigidbody.GetPointVelocity(stick.BladeHandlePosition).magnitude;
            float bodyPointSpeed = stick.PlayerBody?.Rigidbody != null
                ? stick.PlayerBody.Rigidbody.GetPointVelocity(stick.BladeHandlePosition).magnitude
                : 0f;
            return Mathf.Max(0f, bladePointSpeed - bodyPointSpeed) >= INTENTIONAL_STICK_ONLY_SPEED;
        }

        private static void SetPuckLastPlayedBy(ulong clientId, PlayerTeam team, string playerName, string reason, bool forceLog = false)
        {
            if (team == PlayerTeam.None) return;

            bool changed = PuckLastTouchedByClientId != clientId || PuckLastTouchedByTeam != team;
            PuckLastTouchedByClientId = clientId;
            PuckLastTouchedByTeam = team;

            if (reason == "near-puck") return;
            if (!forceLog && !changed) return;
            Debug.Log($"[{Plugin.MOD_NAME}] BallManager: puck last played by {playerName} ({team}) via {reason}");
        }

        // The speed and direction to start with to be that far away after this time. The same formula
        // as the game's PuckTrajectory, solved for the velocity.
        public static Vector3 VelocityTo(Vector3 way, float seconds, float damping)
        {
            if (damping < 0.001f) return way / seconds - Physics.gravity * (0.5f * seconds);
            Vector3 falling = Physics.gravity / damping;
            return falling + (way - falling * seconds) * damping / (1f - Mathf.Exp(-damping * seconds));
        }

        public static void Server_Pitch()
        {
            Vector3 direction = (new Vector3(HomePlate.x, PitchAimY, HomePlate.z) - PitcherSpawn).normalized;
            Server_Pitch(PitcherSpawn + direction * 2f, direction * PitchSpeed);
        }

        private static void Server_Pitch(Vector3 ballStart, Vector3 velocity)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (instance == null) return;
            if (IsWarmupPhase())
            {
                Debug.Log($"[{Plugin.MOD_NAME}] BallManager: ignoring pitch request during warmup");
                return;
            }

            if (respawnCoroutine != null)
                instance.StopCoroutine(respawnCoroutine);

            respawnCoroutine = instance.StartCoroutine(PitchCoroutine(ballStart, velocity));
        }

        private static IEnumerator PitchCoroutine(Vector3 ballStart, Vector3 velocity)
        {
            PitchingServer.LetGo();
            if (currentBall != null && !StrikeZone.IsPitchActive)
            {
                // Ball is already sitting at the mound — launch it directly.
                // No despawn/respawn needed, eliminates the double-spawn visual.
                BallAirCatchWatcher.Attach(currentBall);
                currentBall.Rigidbody.isKinematic = false;
                currentBall.Rigidbody.constraints = RigidbodyConstraints.None;
                currentBall.Rigidbody.position = ballStart;
                currentBall.Rigidbody.linearVelocity = velocity;
                Debug.Log($"[{Plugin.MOD_NAME}] BallManager: pitched speed={velocity.magnitude:F1}");
                StrikeZone.OnPitchFired();
                respawnCoroutine = null;
                yield break;
            }

            // No ball exists yet — despawn any stale reference and spawn fresh.
            DespawnBall();
            yield return new WaitForSeconds(0.2f);

            try
            {
                currentBall = PuckPucks.Server_Spawn(ballStart, Quaternion.identity);

                if (currentBall != null)
                {
                    currentBall.Rigidbody.linearVelocity = velocity;
                    BallAudioCollisionWatcher.Attach(currentBall);
                    BallAirCatchWatcher.Attach(currentBall);
                    Debug.Log($"[{Plugin.MOD_NAME}] BallManager: pitched (new) speed={velocity.magnitude:F1}");
                    StrikeZone.OnPitchFired();
                }
            }
            finally
            {
                respawnCoroutine = null;
            }
        }

        public static void Server_RespawnBall(bool afterPlay = true)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (instance == null) return;

            FoulDetector.ClearBallInPlay();
            PuckLastTouchedByClientId = ulong.MaxValue;
            PuckLastTouchedByTeam = PlayerTeam.None;
            BotAIManager.ClearAllFielderMovement();
            SpawnPointManager.ReturnFielders(afterPlay);
            if (!afterPlay && currentBall != null)
            {
                passedBall = currentBall;
                passedBall.Rigidbody.excludeLayers = 0;
                currentBall = null;
            }

            if (respawnCoroutine != null)
                instance.StopCoroutine(respawnCoroutine);

            respawnCoroutine = instance.StartCoroutine(RespawnCoroutine());
        }

        private static IEnumerator RespawnCoroutine()
        {
            DespawnBall();
            yield return new WaitForSeconds(0.5f);
            SpawnBall();
            respawnCoroutine = null;
            // Ensure state returns to PrePitch after any ball respawn
            if (GameStateManager.CurrentState != BaseballState.PrePitch)
                GameStateManager.TransitionTo(BaseballState.PrePitch);
        }

        private static IEnumerator SpawnAfterDelay(float delay)
        {
            yield return new WaitForSeconds(delay);
            if (currentBall == null)
                SpawnBall();
        }

        private static void SpawnBall()
        {
            try
            {
                if (passedBall != null) PuckPucks.Server_Despawn(passedBall);
                passedBall = null;
                BaseRunnerTracker.ReturnWanderers();
                BallAirCatchWatcher.ClearBattedBall();
                PuckLastTouchedByClientId = ulong.MaxValue;
                PuckLastTouchedByTeam = PlayerTeam.None;

                currentBall = PuckPucks.Server_Spawn(PitcherSpawn, Quaternion.identity);

                if (currentBall != null)
                {
                    currentBall.Rigidbody.linearVelocity = Vector3.zero;
                    BallBody.Attach(currentBall);
                    BallAudioCollisionWatcher.Attach(currentBall);
                    BallAirCatchWatcher.Attach(currentBall);
                    Debug.Log($"[{Plugin.MOD_NAME}] BallManager: baseball spawned at pitcher ({PitcherSpawn})");
                }
                else
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] BallManager: the game did not spawn a puck");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] BallManager: spawn error: {ex.Message}");
            }
        }

        private static void DespawnBall()
        {
            if (currentBall == null) return;
            PitchingServer.LetGo();

            try
            {
                PuckPucks.Server_Despawn(currentBall);
            }
            catch { }

            currentBall = null;
        }

        public static void Server_ResetBallToMound()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            PitchingServer.LetGo();
            BallAirCatchWatcher.ClearBattedBall();
            PuckLastTouchedByClientId = ulong.MaxValue;
            PuckLastTouchedByTeam = PlayerTeam.None;

            if (currentBall != null)
            {
                currentBall.Rigidbody.isKinematic = false;
                currentBall.Rigidbody.constraints = RigidbodyConstraints.None;
                currentBall.Rigidbody.position = PitcherSpawn;
                currentBall.Rigidbody.linearVelocity = Vector3.zero;
                currentBall.Rigidbody.angularVelocity = Vector3.zero;
                BallAudioCollisionWatcher.Attach(currentBall);
                BallAirCatchWatcher.Attach(currentBall);
            }
            else
            {
                SpawnBall();
            }
        }

        // ── Accessors ────────────────────────────────────────────────────────

        public static Puck CurrentBall => currentBall;

        public static Vector3 GetBallPosition()
        {
            return currentBall != null ? currentBall.transform.position : Vector3.zero;
        }
    }
}

#endif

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
        private static readonly Vector3 PitchToPlateDir =
            new Vector3(HomePlate.x - PitcherSpawn.x, 0f, HomePlate.z - PitcherSpawn.z).normalized;

        // Slight delay between respawns to let the current ball settle
        private static Coroutine respawnCoroutine = null;

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballBallManager");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BallManager>();

            EventManager.AddEventListener(
                "Event_Everyone_OnLevelSpawned", OnLevelStarted);
            EventManager.AddEventListener(
                "Event_Everyone_OnGameStateChanged", OnGamePhaseChanged);

            // Expose Server_RespawnBall through Shared/ServerHooks so
            // InningManager (Shared) can request a respawn at the start of a
            // new inning without referencing this server-only class directly.
            ServerHooks.RespawnBall = Server_RespawnBall;

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] BallManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnLevelSpawned", OnLevelStarted);
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnGameStateChanged", OnGamePhaseChanged);
            }
            catch { }

            currentBall = null;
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

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            Debug.Log($"[{Plugin.MOD_NAME}] BallManager: level started, scheduling ball spawn");
            instance?.StartCoroutine(SpawnAfterDelay(2f));
        }

        private static void OnGamePhaseChanged(Dictionary<string, object> message)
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
                StrikeZone.Tick(Time.deltaTime);
                FoulDetector.Tick(Time.deltaTime);
                ZoneDetector.Tick(Time.deltaTime);
                UpdateLastIntentionalStickPlay();
                CheckManualPitchFired();
            }

            checkTimer += Time.deltaTime;
            if (checkTimer < CHECK_INTERVAL) return;
            checkTimer = 0f;

            CheckBallInPlay();
        }

        public static bool IsWarmupPhase()
        {
            var gm = NetworkBehaviourSingleton<GameManager>.Instance;
            return gm != null && gm.GameState.Value.Phase == GamePhase.Warmup;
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
            if (currentBall?.Rigidbody == null) return;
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

        private void CheckBallInPlay()
        {
            if (currentBall == null)
            {
                Server_RespawnBall();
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
                var pm = PuckManager.Instance;
                if (pm == null) return;
                var pucks = pm.GetPucks(false);
                if (pucks == null) return;
                foreach (var p in pucks.ToArray())
                {
                    if (p == null) continue;
                    if (p == currentBall) continue;
                    Debug.Log($"[{Plugin.MOD_NAME}] BallManager: despawning extra puck {p.NetworkObjectId}");
                    pm.Server_DespawnPuck(p);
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
                    ? PlayerManager.Instance?.GetPlayerByClientId(batterId)
                    : null;
            }
            catch { }

            PlayerTeam team = player?.Team ?? InningManager.BattingTeam;
            string playerName = player?.Username.Value.ToString() ?? "batter";
            SetPuckLastPlayedBy(batterId, team, playerName, "batter-hit", forceLog: true);
        }

        public static bool TryRegisterStickPlay(Stick stick, string reason = "stick")
        {
            if (NetworkManager.Singleton?.IsServer != true) return false;
            if (stick?.Player == null || stick.Rigidbody == null) return false;
            if (!IsIntentionalStickPlay(stick)) return false;

            SetPuckLastPlayedBy(
                stick.Player.OwnerClientId,
                stick.Player.Team,
                stick.Player.Username.Value.ToString(),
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
                stick.Player.Username.Value.ToString(),
                reason,
                forceLog: true);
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

        public static void Server_Pitch()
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

            respawnCoroutine = instance.StartCoroutine(PitchCoroutine());
        }

        private static IEnumerator PitchCoroutine()
        {
            var aimTarget = new Vector3(HomePlate.x, PitchAimY, HomePlate.z);
            Vector3 direction = (aimTarget - PitcherSpawn).normalized;
            Vector3 ballStart = PitcherSpawn + direction * 2f;

            if (currentBall != null && !StrikeZone.IsPitchActive)
            {
                // Ball is already sitting at the mound — launch it directly.
                // No despawn/respawn needed, eliminates the double-spawn visual.
                BallAirCatchWatcher.Attach(currentBall);
                currentBall.Rigidbody.isKinematic = false;
                currentBall.Rigidbody.constraints = RigidbodyConstraints.None;
                currentBall.Rigidbody.position = ballStart;
                currentBall.Rigidbody.linearVelocity = direction * PitchSpeed;
                Debug.Log($"[{Plugin.MOD_NAME}] BallManager: pitched speed={PitchSpeed} aimY={PitchAimY}");
                StrikeZone.OnPitchFired();
                respawnCoroutine = null;
                yield break;
            }

            // No ball exists yet — despawn any stale reference and spawn fresh.
            DespawnBall();
            yield return new WaitForSeconds(0.2f);

            try
            {
                var pm = PuckManager.Instance;
                if (pm == null) yield break;

                currentBall = pm.Server_SpawnPuck(ballStart, Quaternion.identity, false);

                if (currentBall != null)
                {
                    currentBall.Rigidbody.linearVelocity = direction * PitchSpeed;
                    BallAudioCollisionWatcher.Attach(currentBall);
                    BallAirCatchWatcher.Attach(currentBall);
                    Debug.Log($"[{Plugin.MOD_NAME}] BallManager: pitched (new) speed={PitchSpeed} aimY={PitchAimY}");
                    StrikeZone.OnPitchFired();
                }
            }
            finally
            {
                respawnCoroutine = null;
            }
        }

        public static void Server_RespawnBall()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (instance == null) return;

            FoulDetector.ClearBallInPlay();
            PuckLastTouchedByClientId = ulong.MaxValue;
            PuckLastTouchedByTeam = PlayerTeam.None;
            BotAIManager.ClearAllFielderMovement();
            SpawnPointManager.TeleportFieldingTeamToSpawns();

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
                BallAirCatchWatcher.ClearBattedBall();
                PuckLastTouchedByClientId = ulong.MaxValue;
                PuckLastTouchedByTeam = PlayerTeam.None;

                var pm = PuckManager.Instance;
                if (pm == null)
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] BallManager: PuckManager not found");
                    return;
                }

                currentBall = pm.Server_SpawnPuck(PitcherSpawn, Quaternion.identity, false);

                if (currentBall != null)
                {
                    currentBall.Rigidbody.linearVelocity = Vector3.zero;
                    BallAudioCollisionWatcher.Attach(currentBall);
                    BallAirCatchWatcher.Attach(currentBall);
                    Debug.Log($"[{Plugin.MOD_NAME}] BallManager: baseball spawned at pitcher ({PitcherSpawn})");
                }
                else
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] BallManager: Server_SpawnPuck returned null");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] BallManager: spawn error: {ex.Message}");
            }
        }

        private static void DespawnBall()
        {
            if (currentBall == null) return;

            try
            {
                var pm = PuckManager.Instance;
                pm?.Server_DespawnPuck(currentBall);
            }
            catch { }

            currentBall = null;
        }

        public static void Server_ResetBallToMound()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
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

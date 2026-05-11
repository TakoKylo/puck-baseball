using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Minimal "stupid" AI for bot players.
    //
    // Batter AI:  when the current batter is a bot and a pitch is active, swings when
    //             the ball enters the hit window.  Applies a random fair-territory impulse
    //             to the ball and registers the hit via StrikeZone.
    //
    // Runner AI:  after a fair hit by a bot batter, moves that bot toward 1B so
    //             BaseRunnerTracker can detect the base touch normally.
    public class BotAIManager : MonoBehaviour
    {
        // ── Field geometry ───────────────────────────────────────────────────
        private static readonly Vector3 BatterBoxCenter = SpawnPointManager.BatterSpawn;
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
        private const float SWING_DIST      = 8f;
        private const float RUN_SPEED       = 7f;
        private const float ARRIVE_DIST     = 1.0f; // must get close enough for 3D base-touch detection
        private const float HIT_SPEED_MIN   = 15f;
        private const float HIT_SPEED_MAX   = 25f;
        private const float HIT_Y_MIN       = 0.15f;
        private const float HIT_Y_MAX       = 0.35f;
        private const float HIT_ANGLE_RANGE = 45f;
        private const float AUTO_PITCH_DELAY = 3f;
        private const float LOCK_TICK       = 0.1f; // how often to refresh player lock states

        // ── State ────────────────────────────────────────────────────────────
        private static bool  swingFired     = false;
        private static float prePitchTimer  = 0f;
        private        float lockTimer      = 0f;

        // bot clientId → base position they're running toward
        private static readonly Dictionary<ulong, Vector3> runningBots
            = new Dictionary<ulong, Vector3>();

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

            runningBots.Clear();
            swingFired = false;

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
                runningBots.Clear();
                swingFired    = false;
                prePitchTimer = 0f;
            }
        }

        // ── Public API ───────────────────────────────────────────────────────

        // Called by StrikeZone.OnPitchFired so each new pitch resets both swing and pitch timer.
        public static void OnPitchFired()
        {
            swingFired    = false;
            prePitchTimer = 0f;
        }

        // Called by AtBatManager.OnFairHit when the batter is a bot.
        public static void OnBotBatterFairHit(ulong batterId)
        {
            // New batter runs to 1B
            runningBots[batterId] = Pos1B;

            // Route any existing bot runners to their forced target bases
            foreach (var kvp in BaseRunnerTracker.GetForcedRunners())
            {
                ulong runnerId = kvp.Key;
                if (runnerId == batterId) continue;
                if (!DebugCommandHandler.IsFakeClientId(runnerId)) continue;
                runningBots[runnerId] = GetBasePos(kvp.Value);
                Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot {runnerId} advancing to base {kvp.Value}");
            }

            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot {batterId} running to 1B ({runningBots.Count} bots moving)");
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

            foreach (var player in pm.GetPlayers())
            {
                if (player?.PlayerBody == null) continue;

                bool isRunner  = BaseRunnerTracker.IsLiveRunner(player.OwnerClientId);
                bool isBatter  = player.OwnerClientId == batterId;
                bool isFielder = player.Team.Value == InningManager.FieldingTeam;
                bool isBench   = player.Team.Value == InningManager.BattingTeam
                               && !isBatter && !isRunner;

                bool shouldLock;
                if (isRunner)        shouldLock = false;                        // always free
                else if (isBench)    shouldLock = true;                         // always frozen
                else if (isBatter)   shouldLock = !StrikeZone.IsPitchActive && !FoulDetector.BallInPlay; // free during pitch or foul arc
                else if (isFielder)  shouldLock = !ballActive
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
            if (!StrikeZone.IsPitchActive) return;
            if (!BatterManager.CurrentBatterClientId.HasValue) return;

            ulong batterId = BatterManager.CurrentBatterClientId.Value;
            if (!DebugCommandHandler.IsFakeClientId(batterId)) return;

            var ball = BallManager.CurrentBall;
            if (ball == null) return;

            if (Vector3.Distance(ball.transform.position, BatterBoxCenter) > SWING_DIST) return;

            swingFired = true;

            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            string name = pm?.GetPlayerByClientId(batterId)?.Username.Value.ToString() ?? "Bot";

            // Redirect the ball into fair territory before registering the hit
            ApplyBotHitImpulse(ball);

            float swingVel = Random.Range(9f, 16f);
            Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: {name} swings (vel={swingVel:F1})");
            StrikeZone.OnHit(name, swingVel);
        }

        private static void ApplyBotHitImpulse(Puck ball)
        {
            if (ball.Rigidbody == null) return;

            // Random direction within fair territory, spread ±45° around center field
            float yAngle = Random.Range(-HIT_ANGLE_RANGE, HIT_ANGLE_RANGE);
            Vector3 dir = Quaternion.Euler(0f, yAngle, 0f) * CenterFieldDir;
            dir.y = Random.Range(HIT_Y_MIN, HIT_Y_MAX);
            dir = dir.normalized;

            ball.Rigidbody.isKinematic = false;
            ball.Rigidbody.linearVelocity = dir * Random.Range(HIT_SPEED_MIN, HIT_SPEED_MAX);
        }

        private static void UpdateBotRunners()
        {
            if (runningBots.Count == 0) return;

            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            var toRemove = new List<ulong>();

            foreach (var kvp in runningBots)
            {
                ulong id    = kvp.Key;
                Vector3 target = kvp.Value;

                var player = pm.GetPlayerByClientId(id);
                if (player?.PlayerBody == null) { toRemove.Add(id); continue; }

                Vector3 pos  = player.PlayerBody.transform.position;
                float   dist = Vector3.Distance(pos, target); // 3D distance to match BaseRunnerTracker

                if (dist <= ARRIVE_DIST)
                {
                    if (!player.PlayerBody.Rigidbody.isKinematic)
                        player.PlayerBody.Rigidbody.linearVelocity = Vector3.zero;
                    toRemove.Add(id);
                    Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot {id} arrived at 1B");
                    continue;
                }

                Vector3 runDir = new Vector3(target.x - pos.x, 0f, target.z - pos.z).normalized;
                if (!player.PlayerBody.Rigidbody.isKinematic)
                    player.PlayerBody.Rigidbody.linearVelocity = runDir * RUN_SPEED;
            }

            foreach (ulong id in toRemove)
                runningBots.Remove(id);
        }
    }
}

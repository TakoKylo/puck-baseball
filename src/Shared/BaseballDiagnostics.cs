using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    public sealed class BaseballDiagnostics : MonoBehaviour
    {
        private const float MONITOR_INTERVAL = 2f;
        private const float FAILURE_LOG_COOLDOWN = 8f;
        private const string REQUEST_FILE_NAME = "request.txt";
        private const string RESPONSE_FILE_NAME = "response.json";
        private const string HEARTBEAT_FILE_NAME = "heartbeat.txt";

        private static BaseballDiagnostics instance;
        private static bool initialized;
        private static float nextMonitorTime;
        private static float nextHeartbeatTime;
        private static float nextFileErrorLogTime;
        private static readonly string DiagnosticsDir =
            Path.Combine(Application.persistentDataPath, "puck_baseball_diagnostics");
        private static readonly Dictionary<string, float> lastFailureLogTimes = new Dictionary<string, float>();

        public readonly struct DiagnosticResult
        {
            public readonly bool Success;
            public readonly string Message;

            public DiagnosticResult(bool success, string message)
            {
                Success = success;
                Message = message;
            }
        }

        private sealed class DiagnosticContext
        {
            private readonly string name;
            private readonly List<string> failures = new List<string>();
            private readonly List<string> notes = new List<string>();

            public DiagnosticContext(string name)
            {
                this.name = name;
            }

            public void Require(bool condition, string message)
            {
                if (!condition)
                    failures.Add(message);
            }

            public void Note(string message)
            {
                notes.Add(message);
            }

            public DiagnosticResult ToResult()
            {
                if (failures.Count == 0)
                {
                    string message = notes.Count > 0
                        ? $"{name}: PASS ({string.Join("; ", notes)})"
                        : $"{name}: PASS";
                    return new DiagnosticResult(true, message);
                }

                return new DiagnosticResult(false, $"{name}: FAIL - {string.Join("; ", failures)}");
            }
        }

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballDiagnostics");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BaseballDiagnostics>();
            initialized = true;
            EnsureDiagnosticsDirectory();
            Debug.Log($"[{Plugin.MOD_NAME}] BaseballDiagnostics initialized at {DiagnosticsDir}");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            lastFailureLogTimes.Clear();
            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] BaseballDiagnostics shutdown");
        }

        private void Update()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (Time.time < nextMonitorTime) return;
            nextMonitorTime = Time.time + MONITOR_INTERVAL;

            WriteHeartbeat();
            CheckDiagnosticRequestFile();

            RunMonitorCheck("warmup_state", CheckWarmupState());
            RunMonitorCheck("catcher_roles", CheckCatcherRoles());
            RunMonitorCheck("bot_cleanup", CheckBotCleanup());
            RunMonitorCheck("bot_batter_swing", CheckBotBatterSwing());
        }

        public static DiagnosticResult Run(string scenario)
        {
            string normalized = string.IsNullOrWhiteSpace(scenario)
                ? "all"
                : scenario.Trim().ToLowerInvariant();

            DiagnosticResult result = normalized switch
            {
                "all" => RunAll(),
                "warmup" or "warmup_state" => CheckWarmupState(),
                "catcher" or "catcher_roles" => CheckCatcherRoles(),
                "bots" or "bot_cleanup" => CheckBotCleanup(),
                "bot_batter" or "bot_batter_swing" => CheckBotBatterSwing(),
                "ball" or "ball_state" => CheckBallState(),
                _ => new DiagnosticResult(false, $"unknown diagnostic scenario '{scenario}'")
            };

            LogCommandResult(result);
            return result;
        }

        private static DiagnosticResult RunAll()
        {
            var results = new[]
            {
                CheckWarmupState(),
                CheckCatcherRoles(),
                CheckBotCleanup(),
                CheckBotBatterSwing(),
                CheckBallState()
            };

            var failures = results.Where(r => !r.Success).Select(r => r.Message).ToArray();
            if (failures.Length > 0)
                return new DiagnosticResult(false, $"all: FAIL - {string.Join(" | ", failures)}");

            return new DiagnosticResult(true, $"all: PASS ({results.Length} scenarios)");
        }

        private static DiagnosticResult CheckWarmupState()
        {
            var ctx = new DiagnosticContext("warmup_state");
            GamePhase phase = GetPhase();
            if (phase != GamePhase.Warmup)
            {
                ctx.Note($"skipped phase={phase}");
                return ctx.ToResult();
            }

            ctx.Require(!StrikeZone.IsPitchActive, "StrikeZone pitch window active during warmup");
            ctx.Require(!FoulDetector.BallInPlay, "FoulDetector ball-in-play during warmup");
            ctx.Require(GameStateManager.CurrentState == BaseballState.PrePitch,
                $"baseball state is {GameStateManager.CurrentState}, expected PrePitch");
            ctx.Require(CountFakePlayers() == 0, $"fake players present during warmup ({CountFakePlayers()})");
            return ctx.ToResult();
        }

        private static DiagnosticResult CheckCatcherRoles()
        {
            var ctx = new DiagnosticContext("catcher_roles");
            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null)
            {
                ctx.Require(false, "PlayerManager missing");
                return ctx.ToResult();
            }

            int catchers = 0;
            GamePhase phase = GetPhase();
            foreach (var player in pm.GetPlayers())
            {
                if (player == null) continue;
                if (player.Team.Value != PlayerTeam.Blue && player.Team.Value != PlayerTeam.Red) continue;
                if (PositionManager.GetPositionForPlayer(player) != BaseballPosition.Catcher) continue;

                catchers++;
                PlayerRole expected = PositionManager.GetRoleForPosition(BaseballPosition.Catcher, player.Team.Value);
                ctx.Require(player.Role.Value == expected,
                    $"{player.Username.Value} catcher role={player.Role.Value}, expected {expected} (phase={phase}, team={player.Team.Value}, fielding={InningManager.FieldingTeam})");
            }

            ctx.Note($"catchers={catchers}");
            return ctx.ToResult();
        }

        private static DiagnosticResult CheckBotCleanup()
        {
            var ctx = new DiagnosticContext("bot_cleanup");
            GamePhase phase = GetPhase();
            int realPlayers = CountRealPlayers();
            int fakePlayers = CountFakePlayers();

            if (phase == GamePhase.Warmup)
                ctx.Require(fakePlayers == 0, $"fake players present during warmup ({fakePlayers})");
            if (realPlayers == 0)
                ctx.Require(fakePlayers == 0, $"fake players present with zero real players ({fakePlayers})");

            ctx.Note($"phase={phase}, real={realPlayers}, fake={fakePlayers}");
            return ctx.ToResult();
        }

        private static DiagnosticResult CheckBotBatterSwing()
        {
            var ctx = new DiagnosticContext("bot_batter_swing");
            ulong batterId = BatterManager.CurrentBatterClientId ?? ulong.MaxValue;
            if (batterId == ulong.MaxValue || !DebugCommandHandler.IsFakeClientId(batterId))
            {
                ctx.Note("skipped no active bot batter");
                return ctx.ToResult();
            }

            Player batter = NetworkBehaviourSingleton<PlayerManager>.Instance?.GetPlayerByClientId(batterId);
            if (batter == null)
            {
                ctx.Require(false, $"bot batter {batterId} not found");
                return ctx.ToResult();
            }

            if (StrikeZone.IsPitchActive)
            {
                Rigidbody stickRb = batter.Stick?.Rigidbody;
                ctx.Require(stickRb != null, "bot batter has no stick rigidbody");
                if (stickRb != null)
                    ctx.Require(!stickRb.isKinematic, "bot batter stick is kinematic during pitch");
            }

            ctx.Require(batter.PlayerBody?.Rigidbody != null, "bot batter has no body rigidbody");
            ctx.Note($"batter={batter.Username.Value}, pitchActive={StrikeZone.IsPitchActive}");
            return ctx.ToResult();
        }

        private static DiagnosticResult CheckBallState()
        {
            var ctx = new DiagnosticContext("ball_state");
            Puck ball = BallManager.CurrentBall;
            GamePhase phase = GetPhase();

            if (phase != GamePhase.Warmup)
                ctx.Require(ball != null, "current ball missing outside warmup");
            if (ball?.Rigidbody != null)
            {
                Vector3 pos = ball.transform.position;
                ctx.Require(pos.y > -5f, $"ball below recovery floor y={pos.y:F2}");
                if (GameStateManager.CurrentState == BaseballState.PrePitch && !StrikeZone.IsPitchActive)
                    ctx.Require(ball.Rigidbody.linearVelocity.magnitude < 4f,
                        $"pre-pitch ball moving too fast ({ball.Rigidbody.linearVelocity.magnitude:F1})");
            }

            ctx.Note($"phase={phase}, baseball={GameStateManager.CurrentState}, ball={(ball == null ? "null" : "ok")}");
            return ctx.ToResult();
        }

        private static void RunMonitorCheck(string key, DiagnosticResult result)
        {
            if (result.Success) return;

            float now = Time.time;
            if (lastFailureLogTimes.TryGetValue(key, out float last) && now - last < FAILURE_LOG_COOLDOWN)
                return;

            lastFailureLogTimes[key] = now;
            Debug.LogError($"[{Plugin.MOD_NAME}] [diag] {result.Message}");
        }

        private static void LogCommandResult(DiagnosticResult result)
        {
            if (result.Success)
                Debug.Log($"[{Plugin.MOD_NAME}] [diag] {result.Message}");
            else
                Debug.LogError($"[{Plugin.MOD_NAME}] [diag] {result.Message}");
        }

        private static void CheckDiagnosticRequestFile()
        {
            try
            {
                EnsureDiagnosticsDirectory();
                string requestPath = Path.Combine(DiagnosticsDir, REQUEST_FILE_NAME);
                if (!File.Exists(requestPath)) return;

                string scenario = File.ReadAllText(requestPath).Trim();
                if (string.IsNullOrWhiteSpace(scenario))
                    scenario = "all";

                var result = Run(scenario);
                WriteResponse(scenario, result);
                File.Delete(requestPath);
            }
            catch (Exception ex)
            {
                LogFileError($"diagnostic request failed: {ex.Message}");
            }
        }

        private static void WriteResponse(string scenario, DiagnosticResult result)
        {
            string responsePath = Path.Combine(DiagnosticsDir, RESPONSE_FILE_NAME);
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.Append("  \"scenario\": \"").Append(EscapeJson(scenario)).AppendLine("\",");
            sb.Append("  \"success\": ").Append(result.Success ? "true" : "false").AppendLine(",");
            sb.Append("  \"message\": \"").Append(EscapeJson(result.Message)).AppendLine("\"");
            sb.AppendLine("}");
            File.WriteAllText(responsePath, sb.ToString());
        }

        private static void WriteHeartbeat()
        {
            if (Time.time < nextHeartbeatTime) return;
            nextHeartbeatTime = Time.time + MONITOR_INTERVAL;

            try
            {
                EnsureDiagnosticsDirectory();
                File.WriteAllText(Path.Combine(DiagnosticsDir, HEARTBEAT_FILE_NAME),
                    DateTime.UtcNow.ToString("O"));
            }
            catch (Exception ex)
            {
                LogFileError($"diagnostic heartbeat failed: {ex.Message}");
            }
        }

        private static void EnsureDiagnosticsDirectory()
        {
            if (!Directory.Exists(DiagnosticsDir))
                Directory.CreateDirectory(DiagnosticsDir);
        }

        private static void LogFileError(string message)
        {
            if (Time.time < nextFileErrorLogTime) return;
            nextFileErrorLogTime = Time.time + FAILURE_LOG_COOLDOWN;
            Debug.LogWarning($"[{Plugin.MOD_NAME}] [diag] {message}");
        }

        private static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n");
        }

        private static GamePhase GetPhase()
        {
            var gm = NetworkBehaviourSingleton<GameManager>.Instance;
            return gm != null ? gm.GameState.Value.Phase : GamePhase.None;
        }

        private static int CountRealPlayers()
        {
            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return 0;
            return pm.GetPlayers().Count(p => p != null
                                           && !DebugCommandHandler.IsFakeClientId(p.OwnerClientId)
                                           && (p.Team.Value == PlayerTeam.Blue || p.Team.Value == PlayerTeam.Red));
        }

        private static int CountFakePlayers()
        {
            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return 0;
            return pm.GetPlayers().Count(p => p != null && DebugCommandHandler.IsFakeClientId(p.OwnerClientId));
        }
    }
}

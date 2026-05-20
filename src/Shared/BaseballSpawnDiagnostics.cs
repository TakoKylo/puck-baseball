using System.Collections.Generic;
using System.Linq;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    public static class BaseballSpawnDiagnostics
    {
        private static float verboseUntil = -1f;
        private static string verboseReason = "";

        public static bool Verbose => Time.realtimeSinceStartup <= verboseUntil;

        public static void EnableVerbose(float seconds, string reason)
        {
            verboseUntil = Time.realtimeSinceStartup + Mathf.Max(0f, seconds);
            verboseReason = reason ?? "";
            Debug.Log($"[{Plugin.MOD_NAME}] [spawn-diag] verbose enabled for {seconds:F1}s reason='{verboseReason}'");
        }

        public static void Log(string message)
        {
            if (!Verbose) return;
            Debug.Log($"[{Plugin.MOD_NAME}] [spawn-diag] {message}");
        }

        public static void LogAllPlayers(string label)
        {
            try
            {
                var pm = PlayerManager.Instance;
                var players = pm != null ? pm.GetPlayers().Where(p => p != null).ToList() : new List<Player>();
                var bodies = Object.FindObjectsByType<PlayerBody>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                Debug.Log($"[{Plugin.MOD_NAME}] [spawn-diag] SNAPSHOT {label}: players={players.Count} bodies={bodies.Length} inning={InningManager.Inning} half={(InningManager.Half == 0 ? "TOP" : "BOT")} batting={InningManager.BattingTeam} fielding={InningManager.FieldingTeam} currentBatter={BatterManager.CurrentBatterClientId?.ToString() ?? "none"}");

                foreach (var player in players.OrderBy(p => p.Team).ThenBy(p => p.OwnerClientId))
                    LogPlayer(player, bodies);

                foreach (var group in bodies
                    .Where(b => b != null && b.NetworkObject != null)
                    .GroupBy(b => b.NetworkObject.OwnerClientId)
                    .Where(g => g.Count() > 1))
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] [spawn-diag] DUPLICATE owner={group.Key} bodyCount={group.Count()} positions={string.Join(" | ", group.Select(BodySummary))}");
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] [spawn-diag] snapshot failed: {ex.Message}");
            }
        }

        public static void LogPlayer(Player player)
        {
            if (!Verbose || player == null) return;
            LogPlayer(player, Object.FindObjectsByType<PlayerBody>(FindObjectsInactive.Include, FindObjectsSortMode.None));
        }

        private static void LogPlayer(Player player, PlayerBody[] bodies)
        {
            BaseballPosition baseballPos = PositionManager.GetPositionForPlayer(player);
            Vector3 spawn = SpawnPointManager.GetSpawnPositionForPlayer(player);
            bool battingSpawn = BatterManager.TryGetBattingSpawnForPlayer(player, out var battingTarget);
            int bodyCount = bodies.Count(b => b != null && b.NetworkObject != null && b.NetworkObject.OwnerClientId == player.OwnerClientId);
            string bodyPos = player.PlayerBody != null ? Vec(player.PlayerBody.transform.position) : "null";
            string stick = player.Stick != null ? "yes" : "no";
            string puckSlot = player.PlayerPosition != null ? $"{player.PlayerPosition.Name}/{player.PlayerPosition.Role}" : "null";
            string phase = player.Phase.ToString();

            Debug.Log($"[{Plugin.MOD_NAME}] [spawn-diag] player id={player.OwnerClientId} name={player.Username.Value} team={player.Team} role={player.Role} phase={phase} baseball={baseballPos} puckSlot={puckSlot} currentBody={bodyPos} stick={stick} bodyCount={bodyCount} spawn={Vec(spawn)} battingSpawn={battingSpawn}:{Vec(battingTarget)}");
        }

        private static string BodySummary(PlayerBody body)
        {
            if (body == null) return "null";
            string player = body.Player != null ? body.Player.Username.Value.ToString() : "no-player";
            return $"{player}@{Vec(body.transform.position)} spawned={(body.NetworkObject != null && body.NetworkObject.IsSpawned)}";
        }

        private static string Vec(Vector3 v)
        {
            return $"({v.x:F2},{v.y:F2},{v.z:F2})";
        }
    }
}

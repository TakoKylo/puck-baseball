using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    public static class SpawnPointManager
    {
        private static readonly Dictionary<BaseballPosition, Vector3> Spawns
            = new Dictionary<BaseballPosition, Vector3>
        {
            { BaseballPosition.Pitcher,     new Vector3(-13.576f,  1.289f,  13.581f) },
            { BaseballPosition.Catcher,     new Vector3(  1.007f,  0.895f,  -1.011f) },
            { BaseballPosition.FirstBase,   new Vector3( -5.967f,  0.850f,  29.337f) },
            { BaseballPosition.SecondBase,  new Vector3(-20.040f,  0.850f,  30.820f) },
            { BaseballPosition.Shortstop,   new Vector3(-29.610f,  0.850f,  17.750f) },
            { BaseballPosition.ThirdBase,   new Vector3(-29.110f,  0.850f,   4.290f) },
            { BaseballPosition.LeftField,   new Vector3(-60.883f,  0.962f,  10.250f) },
            // CenterField approximated — rename CenterFleldSpawn→CenterFieldSpawn in Unity,
            // re-run extractor, and update this value
            { BaseballPosition.CenterField, new Vector3(-35.000f,  0.962f,  40.000f) },
            { BaseballPosition.RightField,  new Vector3( -9.980f,  0.962f,  59.760f) },
        };

        private static readonly Vector3 HomePlate = new Vector3(-0.257f, 0f, 0.253f);

        private static bool initialized = false;

        public static void Initialize()
        {
            if (initialized) return;

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener("Event_OnLevelStarted", OnLevelStarted);
            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener("Event_OnLevelSpawned", OnLevelSpawned);
            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener("Event_OnGamePhaseChanged", OnGamePhaseChanged);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener("Event_OnLevelStarted", OnLevelStarted);
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener("Event_OnLevelSpawned", OnLevelSpawned);
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener("Event_OnGamePhaseChanged", OnGamePhaseChanged);
            }
            catch { }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager shutdown");
        }

        // ── Events ───────────────────────────────────────────────────────────

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: OnLevelStarted");
            MovePlayerPositions();
        }

        private static void OnLevelSpawned(Dictionary<string, object> _)
        {
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: OnLevelSpawned");
            MovePlayerPositions();
        }

        private static void OnGamePhaseChanged(Dictionary<string, object> message)
        {
            var newPhase = (GamePhase)message["newGamePhase"];
            var oldPhase = (GamePhase)message["oldGamePhase"];
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: phase {oldPhase} -> {newPhase}");

            if (newPhase == GamePhase.FaceOff || newPhase == GamePhase.Warmup)
            {
                PositionManager.ResetClaims();
                MovePlayerPositions();
                TeleportAllPlayersToSpawns();
            }
        }

        // ── Spawn logic ──────────────────────────────────────────────────────

        public static Vector3 GetSpawnPositionForPlayer(Player player)
        {
            var pos = PositionManager.GetPositionForPlayer(player);
            if (pos == BaseballPosition.None) return Vector3.zero;
            if (Spawns.TryGetValue(pos, out var v)) return v;
            return Vector3.zero;
        }

        private static Quaternion FaceHomePlate(Vector3 from)
        {
            Vector3 dir = HomePlate - from;
            dir.y = 0f;
            if (dir == Vector3.zero) return Quaternion.identity;
            return Quaternion.LookRotation(dir.normalized);
        }

        public static void TeleportAllPlayersToSpawns()
        {
            if (!NetworkManager.Singleton.IsServer) return;

            try
            {
                var playerManager = NetworkBehaviourSingleton<PlayerManager>.Instance;
                if (playerManager == null)
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] SpawnPointManager: PlayerManager not found");
                    return;
                }

                foreach (var player in playerManager.GetPlayers())
                {
                    if (player == null) continue;
                    if (player.Team.Value != PlayerTeam.Blue && player.Team.Value != PlayerTeam.Red) continue;

                    Vector3 spawnPos = GetSpawnPositionForPlayer(player);
                    if (spawnPos == Vector3.zero)
                    {
                        Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: no position for {player.Username.Value}, skipping");
                        continue;
                    }

                    Quaternion spawnRot = FaceHomePlate(spawnPos);

                    if (player.PlayerBody != null)
                    {
                        player.PlayerBody.Server_Teleport(spawnPos, spawnRot);
                        Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: teleported {player.Username.Value} to {spawnPos}");
                    }
                    else
                    {
                        player.Server_RespawnCharacter(spawnPos, spawnRot, player.Role.Value);
                        Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: respawned {player.Username.Value} at {spawnPos}");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] SpawnPointManager: error teleporting players: {ex}");
            }
        }

        /// <summary>
        /// Moves Puck's PlayerPosition GameObjects to our spawn locations so the game's
        /// own spawning system also lands in the right place.
        /// </summary>
        public static void MovePlayerPositions()
        {
            try
            {
                var pm = NetworkBehaviourSingleton<PlayerPositionManager>.Instance;
                if (pm == null)
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] SpawnPointManager: PlayerPositionManager not found");
                    return;
                }

                // Flatten all 9 baseball spawn positions in order
                var order = new[]
                {
                    BaseballPosition.Pitcher, BaseballPosition.Catcher,
                    BaseballPosition.FirstBase, BaseballPosition.SecondBase,
                    BaseballPosition.Shortstop, BaseballPosition.ThirdBase,
                    BaseballPosition.LeftField, BaseballPosition.CenterField,
                    BaseballPosition.RightField,
                };

                MoveSlots(pm.RedPositions,  order, "Red");
                MoveSlots(pm.BluePositions, order, "Blue");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] SpawnPointManager: error moving positions: {ex}");
            }
        }

        private static void MoveSlots(System.Collections.Generic.List<PlayerPosition> slots,
                                       BaseballPosition[] order, string teamLabel)
        {
            if (slots == null) return;
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: moving {slots.Count} {teamLabel} slots");
            for (int i = 0; i < slots.Count && i < order.Length; i++)
            {
                if (slots[i] == null) continue;
                var newPos = Spawns[order[i]];
                slots[i].transform.position = newPos;
                Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: moved {teamLabel}[{i}] ({slots[i].Name}) -> {order[i]} at {newPos}");
            }
        }
    }

    // ── Harmony patches ──────────────────────────────────────────────────────

    [HarmonyPatch]
    public static class SpawnPointPatches
    {
        [HarmonyPatch(typeof(Player), nameof(Player.Server_SpawnCharacter))]
        [HarmonyPrefix]
        public static void Server_SpawnCharacter_Prefix(Player __instance, ref Vector3 position, ref Quaternion rotation, PlayerRole role)
        {
            try
            {
                Vector3 custom = SpawnPointManager.GetSpawnPositionForPlayer(__instance);
                if (custom != Vector3.zero)
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] SpawnCharacter: overriding {__instance.Username.Value} {position} -> {custom}");
                    position = custom;
                    rotation = Quaternion.LookRotation((new Vector3(-0.257f, 0f, 0.253f) - custom).normalized);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] SpawnCharacter patch error: {ex.Message}");
            }
        }

        [HarmonyPatch(typeof(Player), nameof(Player.Server_RespawnCharacter))]
        [HarmonyPrefix]
        public static void Server_RespawnCharacter_Prefix(Player __instance, ref Vector3 position, ref Quaternion rotation, PlayerRole role)
        {
            try
            {
                Vector3 custom = SpawnPointManager.GetSpawnPositionForPlayer(__instance);
                if (custom != Vector3.zero)
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] RespawnCharacter: overriding {__instance.Username.Value} {position} -> {custom}");
                    position = custom;
                    rotation = Quaternion.LookRotation((new Vector3(-0.257f, 0f, 0.253f) - custom).normalized);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] RespawnCharacter patch error: {ex.Message}");
            }
        }

        [HarmonyPatch(typeof(Player), nameof(Player.Server_SpawnPlayerBody))]
        [HarmonyPrefix]
        public static void Server_SpawnPlayerBody_Prefix(Player __instance, ref Vector3 position, ref Quaternion rotation, PlayerRole role)
        {
            try
            {
                Vector3 custom = SpawnPointManager.GetSpawnPositionForPlayer(__instance);
                if (custom != Vector3.zero)
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] SpawnPlayerBody: overriding {__instance.Username.Value} {position} -> {custom}");
                    position = custom;
                    rotation = Quaternion.LookRotation((new Vector3(-0.257f, 0f, 0.253f) - custom).normalized);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] SpawnPlayerBody patch error: {ex.Message}");
            }
        }
    }
}

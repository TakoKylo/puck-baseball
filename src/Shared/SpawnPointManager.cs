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
            { BaseballPosition.Pitcher,     new Vector3(-13.020f,  0.650f,  15.610f) },
            { BaseballPosition.Catcher,     new Vector3(  2.800f,  0.000f,  -2.829f) },
            { BaseballPosition.FirstBase,   new Vector3( -5.967f,  0.000f,  29.337f) },
            { BaseballPosition.SecondBase,  new Vector3(-20.040f,  0.000f,  30.820f) },
            { BaseballPosition.Shortstop,   new Vector3(-29.610f,  0.000f,  17.750f) },
            { BaseballPosition.ThirdBase,   new Vector3(-29.110f,  0.000f,   4.290f) },
            { BaseballPosition.LeftField,   new Vector3(-60.883f,  0.000f,  10.250f) },
            { BaseballPosition.CenterField, new Vector3(-50.080f,  0.000f,  50.080f) },
            { BaseballPosition.RightField,  new Vector3( -9.980f,  0.000f,  59.760f) },
        };

        public static readonly Vector3 BatterSpawn   = new Vector3(-0.853f, 0.000f, -1.480f); // RH batter
        public static readonly Vector3 BatterSpawnLH = new Vector3( 1.323f, 0.000f,  0.687f); // LH batter
        public static readonly Vector3 PitcherSpawnLH = new Vector3(-15.703f, 0.000f, 12.773f); // LH pitcher

        private static readonly Vector3[] RedBenchPositions =
        {
            new Vector3( -8.025f, 0.0f, -22.811f),
            new Vector3( -9.870f, 0.0f, -22.615f),
            new Vector3(-11.806f, 0.0f, -22.446f),
            new Vector3(-13.756f, 0.0f, -22.330f),
            new Vector3(-15.681f, 0.0f, -22.142f),
            new Vector3(-17.807f, 0.0f, -21.980f),
            new Vector3(-19.508f, 0.0f, -21.861f),
            new Vector3(-21.533f, 0.0f, -21.674f),
            new Vector3(-23.450f, 0.0f, -21.490f), // slot 8 (RF)
        };

        private static readonly Vector3[] BlueBenchPositions =
        {
            new Vector3(21.671f, 0.0f, 21.457f),
            new Vector3(21.828f, 0.0f, 19.561f),
            new Vector3(22.003f, 0.0f, 17.690f),
            new Vector3(22.134f, 0.0f, 15.761f),
            new Vector3(22.248f, 0.0f, 13.813f),
            new Vector3(22.494f, 0.0f, 11.797f),
            new Vector3(22.593f, 0.0f,  9.916f),
            new Vector3(22.731f, 0.0f,  8.098f),
            new Vector3(22.870f, 0.0f,  6.280f), // slot 8 (RF)
        };

        public static Vector3 GetBenchPosition(PlayerTeam team, int index)
        {
            var arr = team == PlayerTeam.Red ? RedBenchPositions : BlueBenchPositions;
            if (index < 0 || index >= arr.Length) return Vector3.zero;
            return arr[index];
        }

        public static int GetBenchIndexForPosition(BaseballPosition pos)
        {
            int index = GetSlotIndex(pos);
            if (index < 0) return 0;
            return Mathf.Clamp(index, 0, 8);
        }

        private static readonly Vector3 HomePlate   = new Vector3(-0.257f, 0f,  0.253f);
        private static readonly Vector3 PitcherPos  = new Vector3(-13.576f, 0f, 13.581f);
        private static readonly Vector3 FieldViewTarget = new Vector3(-13.576f, 0f, 13.581f);
        private const float POST_TELEPORT_SETTLE_SECONDS = 0.15f;

        // Returns the correct facing rotation for a given spawn position.
        // Batters face the pitcher; everyone else faces home plate.
        public static Quaternion GetSpawnRotation(Vector3 spawnPos)
        {
            Vector3 spawnXZ = new Vector3(spawnPos.x, 0f, spawnPos.z);
            bool isBatterBox = Vector3.Distance(spawnXZ, new Vector3(BatterSpawn.x,   0f, BatterSpawn.z))   < 0.5f
                            || Vector3.Distance(spawnXZ, new Vector3(BatterSpawnLH.x, 0f, BatterSpawnLH.z)) < 0.5f;

            Vector3 target = isBatterBox
                ? PitcherPos
                : IsBenchPosition(spawnPos)
                    ? FieldViewTarget
                    : new Vector3(HomePlate.x, 0f, HomePlate.z);
            Vector3 dir = new Vector3(target.x - spawnPos.x, 0f, target.z - spawnPos.z);
            if (dir == Vector3.zero) return Quaternion.identity;
            return Quaternion.LookRotation(dir.normalized);
        }

        private static bool IsBenchPosition(Vector3 pos)
        {
            Vector3 posXZ = new Vector3(pos.x, 0f, pos.z);
            foreach (Vector3 bench in RedBenchPositions)
            {
                if (Vector3.Distance(posXZ, new Vector3(bench.x, 0f, bench.z)) < 0.5f)
                    return true;
            }
            foreach (Vector3 bench in BlueBenchPositions)
            {
                if (Vector3.Distance(posXZ, new Vector3(bench.x, 0f, bench.z)) < 0.5f)
                    return true;
            }
            return false;
        }

        private static bool initialized = false;
        private static SpawnPointDriver driver;

        private sealed class SpawnPointDriver : MonoBehaviour { }

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballSpawnPointManager");
            UnityEngine.Object.DontDestroyOnLoad(go);
            driver = go.AddComponent<SpawnPointDriver>();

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

            if (driver != null)
            {
                UnityEngine.Object.Destroy(driver.gameObject);
                driver = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager shutdown");
        }

        // ── Events ───────────────────────────────────────────────────────────

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: OnLevelStarted");
            ExpandPositionSlotsToNine();
            MovePlayerPositions();
        }

        // Fires after PlayerPositionManagerController calls SetBluePositions/SetRedPositions.
        // Runs on both client and server — expands the list from 6 to 9 by cloning the template.
        // Guard against recursion since we call Set*Positions ourselves.
        // Expands Blue and Red position slot lists from 6 to 9 by cloning the template slot.
        // Mutates the private backing list via Traverse — never calls SetBluePositions/SetRedPositions
        // so no events fire and Puck's EventDependencyTrigger is not disturbed.
        private static void ExpandPositionSlotsToNine()
        {
            // Dedicated server: no UI to show circles on, and any NetworkBehaviour creation
            // triggers ScenePlacedObjects hash conflicts that break NGO. Skip entirely.
            if (NetworkManager.Singleton?.IsServer == true && NetworkManager.Singleton.IsClient == false)
                return;

            var pm = NetworkBehaviourSingleton<PlayerPositionManager>.Instance;
            if (pm == null) return;

            ExpandTeamSlots(pm, PlayerTeam.Blue, "bluePositions");
            ExpandTeamSlots(pm, PlayerTeam.Red, "redPositions");
        }

        private static void ExpandTeamSlots(PlayerPositionManager pm, PlayerTeam team, string fieldName)
        {
            var slots = Traverse.Create(pm).Field(fieldName).GetValue<List<PlayerPosition>>();
            if (slots == null || slots.Count == 0 || slots.Count >= 9) return;

            int needed = 9 - slots.Count;

            for (int i = 0; i < needed; i++)
            {
                try
                {
                    // Client-only: plain GameObject with PlayerPosition but NO NetworkObject.
                    // NetworkObject registration (ScenePlacedObjects) requires unique hashes — new objects
                    // all hash to 0 and collide. Without NetworkObject, PlayerPosition is visual-only
                    // (circles show, clicking NYI).
                    var baseballPos = SlotIndexToPosition(slots.Count);
                    var go = new UnityEngine.GameObject($"Baseball_{team}_{slots.Count}");
                    var pp = go.AddComponent<PlayerPosition>();
                    pp.Name = PositionLabels[baseballPos];
                    pp.Team = team;
                    pp.Role = PlayerRole.Attacker;
                    go.transform.position = Spawns[baseballPos];
                    slots.Add(pp);
                    Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: expanded {team} to {slots.Count} slots");
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[{Plugin.MOD_NAME}] SpawnPointManager: slot expand error: {ex.Message}");
                    break;
                }
            }
        }

        private static readonly BaseballPosition[] SlotOrder = new[]
        {
            BaseballPosition.Pitcher, BaseballPosition.Catcher,
            BaseballPosition.FirstBase, BaseballPosition.SecondBase,
            BaseballPosition.Shortstop, BaseballPosition.ThirdBase,
            BaseballPosition.LeftField, BaseballPosition.CenterField,
            BaseballPosition.RightField,
        };

        public static int GetSlotIndex(BaseballPosition pos)
        {
            for (int i = 0; i < SlotOrder.Length; i++)
            {
                if (SlotOrder[i] == pos)
                    return i;
            }

            return -1;
        }

        private static BaseballPosition SlotIndexToPosition(int index)
        {
            return index < SlotOrder.Length ? SlotOrder[index] : BaseballPosition.Pitcher;
        }

        public static BaseballPosition LabelToPosition(string label)
        {
            foreach (var kv in PositionLabels)
                if (kv.Value == label) return kv.Key;
            return BaseballPosition.None;
        }

        public static string GetPositionLabel(BaseballPosition pos)
        {
            return PositionLabels.TryGetValue(pos, out var label) ? label : "N/A";
        }

        private static void OnLevelSpawned(Dictionary<string, object> _)
        {
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: OnLevelSpawned");
            MovePlayerPositions();
            RepositionSelectionCameras();
        }

        private static void OnGamePhaseChanged(Dictionary<string, object> message)
        {
            var newPhase = (GamePhase)message["newGamePhase"];
            var oldPhase = (GamePhase)message["oldGamePhase"];
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: phase {oldPhase} -> {newPhase}");

            if (newPhase == GamePhase.Warmup)
            {
                MovePlayerPositions();
                TeleportAllPlayersToSpawns();
            }
            else if (newPhase == GamePhase.FaceOff)
            {
                MovePlayerPositions();
                TeleportFieldingTeamToSpawns();
            }
        }

        // ── Spawn logic ──────────────────────────────────────────────────────

        public static Vector3 GetSpawnPositionForPlayer(Player player)
        {
            if (BatterManager.TryGetBattingSpawnForPlayer(player, out var battingSpawn))
                return battingSpawn;

            var pos = PositionManager.GetPositionForPlayer(player);
            if (pos == BaseballPosition.None) return Vector3.zero;
            if (Spawns.TryGetValue(pos, out var v)) return v;
            return Vector3.zero;
        }

        public static Vector3 GetSpawnPosition(BaseballPosition pos)
        {
            return Spawns.TryGetValue(pos, out var v) ? v : Vector3.zero;
        }

        private static Quaternion FaceHomePlate(Vector3 from)
        {
            Vector3 dir = HomePlate - from;
            dir.y = 0f;
            if (dir == Vector3.zero) return Quaternion.identity;
            return Quaternion.LookRotation(dir.normalized);
        }

        private static void PreparePlayerForTeleport(Player player)
        {
            if (player?.PlayerBody == null) return;

            var body = player.PlayerBody;
            if (body.Rigidbody != null)
            {
                body.Rigidbody.isKinematic = false;
                body.Rigidbody.constraints = RigidbodyConstraints.None;
                body.Rigidbody.linearVelocity = Vector3.zero;
                body.Rigidbody.angularVelocity = Vector3.zero;
            }
            body.Server_Unfreeze();

            Stick stick = player.Stick;
            if (stick?.Rigidbody != null)
            {
                stick.Rigidbody.isKinematic = false;
                stick.Rigidbody.constraints = RigidbodyConstraints.None;
                stick.Rigidbody.linearVelocity = Vector3.zero;
                stick.Rigidbody.angularVelocity = Vector3.zero;
                stick.Server_Unfreeze();
            }
        }

        private static void TeleportPlayerClean(Player player, Vector3 spawnPos, Quaternion spawnRot)
        {
            if (player?.PlayerBody == null) return;

            PreparePlayerForTeleport(player);
            player.PlayerBody.Server_Teleport(spawnPos, spawnRot);
            ResetPlayerPhysics(player);
            driver?.StartCoroutine(SettlePlayerAfterTeleport(player, spawnPos, spawnRot));
        }

        private static System.Collections.IEnumerator SettlePlayerAfterTeleport(Player player, Vector3 spawnPos, Quaternion spawnRot)
        {
            yield return new WaitForSeconds(POST_TELEPORT_SETTLE_SECONDS);

            if (player?.PlayerBody == null) yield break;
            player.PlayerBody.Server_Teleport(spawnPos, spawnRot);
            ResetPlayerPhysics(player);
        }

        private static void ResetPlayerPhysics(Player player)
        {
            var body = player?.PlayerBody;
            if (body?.Rigidbody != null)
            {
                body.Rigidbody.isKinematic = false;
                body.Rigidbody.constraints = RigidbodyConstraints.None;
                body.Rigidbody.linearVelocity = Vector3.zero;
                body.Rigidbody.angularVelocity = Vector3.zero;
            }

            var stick = player?.Stick;
            if (stick?.Rigidbody != null)
            {
                stick.Rigidbody.isKinematic = false;
                stick.Rigidbody.constraints = RigidbodyConstraints.None;
                stick.Rigidbody.linearVelocity = Vector3.zero;
                stick.Rigidbody.angularVelocity = Vector3.zero;
            }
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

                    PositionManager.ApplyCurrentRoleForHalf(player);

                    Vector3 spawnPos = GetSpawnPositionForPlayer(player);
                    if (spawnPos == Vector3.zero)
                    {
                        Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: no position for {player.Username.Value}, skipping");
                        continue;
                    }

                    Quaternion spawnRot = GetSpawnRotation(spawnPos);

                    if (player.PlayerBody != null)
                    {
                        TeleportPlayerClean(player, spawnPos, spawnRot);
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

        public static void TeleportFieldingTeamToSpawns()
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

                var fieldingTeam = InningManager.FieldingTeam;
                foreach (var player in playerManager.GetPlayers())
                {
                    if (player == null || player.Team.Value != fieldingTeam) continue;

                    PositionManager.ApplyCurrentRoleForHalf(player);

                    Vector3 spawnPos = GetSpawnPositionForPlayer(player);
                    if (spawnPos == Vector3.zero)
                    {
                        Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: no fielding position for {player.Username.Value}, skipping");
                        continue;
                    }

                    Quaternion spawnRot = GetSpawnRotation(spawnPos);

                    if (player.PlayerBody != null)
                    {
                        TeleportPlayerClean(player, spawnPos, spawnRot);
                        Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: teleported fielder {player.Username.Value} to {spawnPos}");
                    }
                    else
                    {
                        player.Server_RespawnCharacter(spawnPos, spawnRot, player.Role.Value);
                        Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: respawned fielder {player.Username.Value} at {spawnPos}");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] SpawnPointManager: error teleporting fielders: {ex}");
            }
        }

        /// <summary>
        /// Moves Puck's PlayerPosition GameObjects to our spawn locations so the game's
        /// own spawning system also lands in the right place.
        /// </summary>
        // Camera sits behind home plate (~10, 55, -25), looks at field center (~-28, 0, 28)
        private static readonly Vector3 SelectionCamPos = new Vector3(10f, 55f, -25f);
        private static readonly Vector3 SelectionCamLookAt = new Vector3(-28f, 0f, 28f);

        public static void RepositionSelectionCameras()
        {
            try
            {
                var lm = NetworkBehaviourSingleton<LevelManager>.Instance;
                if (lm == null) return;

                var blueCam  = Traverse.Create(lm).Field("bluePositionSelectionCamera").GetValue<BaseCamera>();
                var redCam   = Traverse.Create(lm).Field("redPositionSelectionCamera").GetValue<BaseCamera>();

                Quaternion rot = Quaternion.LookRotation((SelectionCamLookAt - SelectionCamPos).normalized);

                if (blueCam != null)
                {
                    blueCam.transform.position = SelectionCamPos;
                    blueCam.transform.rotation = rot;
                    Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: repositioned blue selection camera");
                }
                if (redCam != null)
                {
                    redCam.transform.position = SelectionCamPos;
                    redCam.transform.rotation = rot;
                    Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: repositioned red selection camera");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] SpawnPointManager: camera reposition error: {ex.Message}");
            }
        }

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

        private static readonly Dictionary<BaseballPosition, string> PositionLabels
            = new Dictionary<BaseballPosition, string>
        {
            { BaseballPosition.Pitcher,    "P"  },
            { BaseballPosition.Catcher,    "C"  },
            { BaseballPosition.FirstBase,  "1B" },
            { BaseballPosition.SecondBase, "2B" },
            { BaseballPosition.Shortstop,  "SS" },
            { BaseballPosition.ThirdBase,  "3B" },
            { BaseballPosition.LeftField,  "LF" },
            { BaseballPosition.CenterField,"CF" },
            { BaseballPosition.RightField, "RF" },
        };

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
                slots[i].Name = PositionLabels[order[i]];
                Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: moved {teamLabel}[{i}] -> {order[i]} ({slots[i].Name}) at {newPos}");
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
                    rotation = SpawnPointManager.GetSpawnRotation(custom);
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
                    rotation = SpawnPointManager.GetSpawnRotation(custom);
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
                    rotation = SpawnPointManager.GetSpawnRotation(custom);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] SpawnPlayerBody patch error: {ex.Message}");
            }
        }
    }
}

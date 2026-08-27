using System;
using System.Collections;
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

        public static Vector3 GetBatterSpawn(PlayerHandedness handedness)
            => handedness == PlayerHandedness.Left ? BatterSpawnLH : BatterSpawn;

        public static Vector3 GetBatterSpawnForPlayer(Player player)
            => GetBatterSpawn(player != null ? player.Handedness.Value : PlayerHandedness.Right);

        public static Vector3 GetPitcherSpawnForPlayer(Player player)
        {
            PlayerHandedness h = player != null ? player.Handedness.Value : PlayerHandedness.Right;
            return h == PlayerHandedness.Left ? PitcherSpawnLH : Spawns[BaseballPosition.Pitcher];
        }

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

        // Deterministic bench slot for a player without any baseball position.
        // Used so 7th+ players on a team don't all stack at Puck's default
        // spawn (which sits on the pitcher's mound after MoveSlots).
        public static Vector3 GetOverflowBenchSpawn(Player player)
        {
            if (player == null) return Vector3.zero;
            PlayerTeam team = player.Team;
            if (team != PlayerTeam.Red && team != PlayerTeam.Blue) return Vector3.zero;
            int slot = (int)(player.OwnerClientId % 9);
            return GetBenchPosition(team, slot);
        }

        private static readonly Vector3 HomePlate   = new Vector3(-0.257f, 0f,  0.253f);
        private static readonly Vector3 PitcherPos  = new Vector3(-13.576f, 0f, 13.581f);
        private static readonly Vector3 FieldViewTarget = new Vector3(-13.576f, 0f, 13.581f);
        private const float POST_TELEPORT_SETTLE_SECONDS = 0.15f;
        private const float TELEPORT_RETRY_SECONDS = 0.05f;
        private const int TELEPORT_RETRY_ATTEMPTS = 8;
        // Don't re-teleport players that are already within this distance of their spawn —
        // avoids visible "snap" spam when the retry loop sweeps players that already landed.
        private const float ALREADY_AT_SPAWN_TOLERANCE = 0.6f;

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
        private static Coroutine allPlayersTeleportRoutine;
        private static Coroutine fieldingTeleportRoutine;

        private sealed class SpawnPointDriver : MonoBehaviour { }

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballSpawnPointManager");
            UnityEngine.Object.DontDestroyOnLoad(go);
            driver = go.AddComponent<SpawnPointDriver>();

            EventManager.AddEventListener("Event_Everyone_OnLevelSpawned", OnLevelStarted);
            EventManager.AddEventListener("Event_Everyone_OnLevelSpawned", OnLevelSpawned);
            EventManager.AddEventListener("Event_Everyone_OnLevelDespawned", OnLevelDespawned);
            EventManager.AddEventListener("Event_Everyone_OnGameStateChanged", OnGamePhaseChanged);
            EventManager.AddEventListener("Event_OnBaseCameraEnabled", OnBaseCameraEnabled);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                EventManager.RemoveEventListener("Event_Everyone_OnLevelSpawned", OnLevelStarted);
                EventManager.RemoveEventListener("Event_Everyone_OnLevelSpawned", OnLevelSpawned);
                EventManager.RemoveEventListener("Event_Everyone_OnLevelDespawned", OnLevelDespawned);
                EventManager.RemoveEventListener("Event_Everyone_OnGameStateChanged", OnGamePhaseChanged);
                EventManager.RemoveEventListener("Event_OnBaseCameraEnabled", OnBaseCameraEnabled);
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
            // B323 removed PlayerPositionManager and its mutable team lists. Keep the
            // existing scene slots authoritative and let the baseball claim system
            // cover positions that do not have native Puck slots.
        }

        private static void ExpandTeamSlots(List<PlayerPosition> slots, PlayerTeam team)
        {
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
            CreateOutfieldPositions();
        }

        private static void OnLevelDespawned(Dictionary<string, object> _)
        {
            CleanupOutfieldPositions();
        }

        private static readonly List<GameObject> outfieldGos = new List<GameObject>();

        private static void CreateOutfieldPositions()
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsClient) return;

            CleanupOutfieldPositions();

            // Catcher is already represented by the scene's Goalie slot — adding it here
            // would render two Catcher circles per team on the position-select UI.
            var outfield = new[] { BaseballPosition.LeftField, BaseballPosition.CenterField, BaseballPosition.RightField };
            foreach (var team in new[] { PlayerTeam.Blue, PlayerTeam.Red })
            {
                foreach (var pos in outfield)
                {
                    var go = new GameObject($"Baseball_{team}_{pos}");
                    var pp = go.AddComponent<PlayerPosition>();
                    pp.Name = PositionLabels[pos];
                    pp.Team = team;
                    pp.Role = PlayerRole.Attacker;
                    go.transform.position = Spawns[pos];
                    outfieldGos.Add(go);
                }
            }
            Debug.Log($"[{Plugin.MOD_NAME}] CreateOutfieldPositions: created {outfieldGos.Count} fake outfield slots");
        }

        private static void CleanupOutfieldPositions()
        {
            foreach (var go in outfieldGos)
                if (go != null) UnityEngine.Object.Destroy(go);
            outfieldGos.Clear();
        }

        private static void AddOutfieldToUI(PlayerTeam team)
        {
            var uiType = AccessTools.TypeByName("UIPositionSelect");
            if (uiType == null)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] AddOutfieldToUI: UIPositionSelect type not found");
                return;
            }
            var uiObj = UnityEngine.Object.FindObjectOfType(uiType);
            if (uiObj == null)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] AddOutfieldToUI: UIPositionSelect instance not found");
                return;
            }
            var addPos = AccessTools.Method(uiType, "AddPosition");
            if (addPos == null)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] AddOutfieldToUI: AddPosition method not found");
                return;
            }
            foreach (var go in outfieldGos)
            {
                if (go == null) continue;
                var pp = go.GetComponent<PlayerPosition>();
                if (pp == null || pp.Team != team) continue;
                addPos.Invoke(uiObj, new object[] { pp });
                Debug.Log($"[{Plugin.MOD_NAME}] AddOutfieldToUI: added {pp.Name} for {team}");
            }
        }

        private static void OnGamePhaseChanged(Dictionary<string, object> message)
        {
            if (!PuckApiCompat.TryGetGamePhaseChange(message, out var oldPhase, out var newPhase)) return;
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: phase {oldPhase} -> {newPhase}");

            if (newPhase == GamePhase.Warmup)
            {
                MovePlayerPositions();
                TeleportAllPlayersToSpawns();
            }
            else if (newPhase == GamePhase.FaceOff)
            {
                MovePlayerPositions();
                PlayerCharacterCleanup.CleanupAllDuplicates();
                TeleportFieldingTeamToSpawns();
            }
        }

        // ── Spawn logic ──────────────────────────────────────────────────────

        public static Vector3 GetSpawnPositionForPlayer(Player player)
        {
            if (BatterManager.TryGetBattingSpawnForPlayer(player, out var battingSpawn))
            {
                BaseballSpawnDiagnostics.Log($"GetSpawnPositionForPlayer batting id={player?.OwnerClientId} name={player?.Username.Value} target={battingSpawn}");
                return battingSpawn;
            }

            var pos = PositionManager.GetPositionForPlayer(player);
            if (pos == BaseballPosition.None)
            {
                // Overflow player with no baseball position — park them on a
                // bench slot derived from clientId hash so multiple unclaimed
                // players don't stack at Puck's default spawn (the moved
                // pitcher PlayerPosition transform).
                Vector3 fallback = GetOverflowBenchSpawn(player);
                BaseballSpawnDiagnostics.Log($"GetSpawnPositionForPlayer overflow-bench id={player?.OwnerClientId} name={player?.Username.Value} target={fallback}");
                return fallback;
            }
            if (pos == BaseballPosition.Pitcher)
            {
                Vector3 pitcherSpawn = GetPitcherSpawnForPlayer(player);
                BaseballSpawnDiagnostics.Log($"GetSpawnPositionForPlayer pitcher id={player?.OwnerClientId} name={player?.Username.Value} hand={player?.Handedness.Value} target={pitcherSpawn}");
                return pitcherSpawn;
            }
            if (Spawns.TryGetValue(pos, out var v))
            {
                BaseballSpawnDiagnostics.Log($"GetSpawnPositionForPlayer field id={player?.OwnerClientId} name={player?.Username.Value} pos={pos} target={v}");
                return v;
            }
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
            BatterManager.ResetUprightPose(body);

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
            if (player.Stick == null) yield break;

            // Skip the settle teleport if the player is still sitting at their spawn —
            // re-teleporting an already-positioned player is the visible "snap" the user sees.
            if (Vector3.Distance(player.PlayerBody.transform.position, spawnPos) <= ALREADY_AT_SPAWN_TOLERANCE)
                yield break;

            try
            {
                player.PlayerBody.Server_Teleport(spawnPos, spawnRot);
                ResetPlayerPhysics(player);
            }
            catch (NullReferenceException ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] SpawnPointManager: skipped settle teleport for {player.Username.Value}: {ex.Message}");
            }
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
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (driver != null)
            {
                if (allPlayersTeleportRoutine != null)
                    driver.StopCoroutine(allPlayersTeleportRoutine);
                allPlayersTeleportRoutine = driver.StartCoroutine(TeleportPlayersToSpawnsRoutine(PlayerTeam.None, "player"));
                return;
            }

            TeleportPlayersToSpawnsPass(PlayerTeam.None, "player", finalAttempt: true);
        }

        public static void TeleportFieldingTeamToSpawns()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (driver != null)
            {
                if (fieldingTeleportRoutine != null)
                    driver.StopCoroutine(fieldingTeleportRoutine);
                fieldingTeleportRoutine = driver.StartCoroutine(TeleportPlayersToSpawnsRoutine(InningManager.FieldingTeam, "fielder"));
                return;
            }

            TeleportPlayersToSpawnsPass(InningManager.FieldingTeam, "fielder", finalAttempt: true);
        }

        private static IEnumerator TeleportPlayersToSpawnsRoutine(PlayerTeam onlyTeam, string label)
        {
            yield return null;

            for (int attempt = 0; attempt < TELEPORT_RETRY_ATTEMPTS; attempt++)
            {
                bool finalAttempt = attempt == TELEPORT_RETRY_ATTEMPTS - 1;
                bool pending = TeleportPlayersToSpawnsPass(onlyTeam, label, finalAttempt);
                if (!pending) break;

                yield return new WaitForSeconds(TELEPORT_RETRY_SECONDS);
            }

            if (onlyTeam == PlayerTeam.None)
                allPlayersTeleportRoutine = null;
            else
                fieldingTeleportRoutine = null;
        }

        private static bool TeleportPlayersToSpawnsPass(PlayerTeam onlyTeam, string label, bool finalAttempt)
        {
            try
            {
                var playerManager = PlayerManager.Instance;
                if (playerManager == null)
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] SpawnPointManager: PlayerManager not found");
                    return false;
                }

                bool pending = false;
                foreach (var player in playerManager.GetPlayers())
                {
                    if (player == null) continue;
                    if (player.Team != PlayerTeam.Blue && player.Team != PlayerTeam.Red) continue;
                    if (onlyTeam != PlayerTeam.None && player.Team != onlyTeam) continue;

                    ServerHooks.ApplyRoleForHalf(player);

                    Vector3 spawnPos = GetSpawnPositionForPlayer(player);
                    if (spawnPos == Vector3.zero)
                    {
                        Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: no {label} position for {player.Username.Value}, skipping");
                        continue;
                    }

                    Quaternion spawnRot = GetSpawnRotation(spawnPos);
                    if (!TryTeleportPlayerClean(player, spawnPos, spawnRot, label, finalAttempt))
                        pending = true;
                }

                return pending;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] SpawnPointManager: error teleporting {label}s: {ex}");
                return false;
            }
        }

        private static bool TryTeleportPlayerClean(Player player, Vector3 spawnPos, Quaternion spawnRot, string label, bool finalAttempt)
        {
            if (player == null) return true;

            if (player.PlayerBody == null)
            {
                BaseballSpawnDiagnostics.Log($"TryTeleportPlayerClean respawn-no-body id={player.OwnerClientId} label={label} target={spawnPos}");
                PuckApiCompat.RespawnCharacter(player, spawnPos, spawnRot, player.Role);
                Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: respawned {label} {player.Username.Value} at {spawnPos}");
                return true;
            }

            // Player already at their spawn — skip to avoid re-teleport spam during retry loop.
            if (Vector3.Distance(player.PlayerBody.transform.position, spawnPos) <= ALREADY_AT_SPAWN_TOLERANCE)
                return true;

            if (player.Stick == null)
            {
                if (finalAttempt)
                {
                    BaseballSpawnDiagnostics.Log($"TryTeleportPlayerClean respawn-missing-stick id={player.OwnerClientId} label={label} target={spawnPos}");
                    PuckApiCompat.RespawnCharacter(player, spawnPos, spawnRot, player.Role);
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] SpawnPointManager: respawned {label} {player.Username.Value}; stick was missing during teleport");
                    return true;
                }

                return false;
            }

            try
            {
                BaseballSpawnDiagnostics.Log($"TryTeleportPlayerClean teleport id={player.OwnerClientId} label={label} from={player.PlayerBody.transform.position} to={spawnPos}");
                TeleportPlayerClean(player, spawnPos, spawnRot);
                Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: teleported {label} {player.Username.Value} to {spawnPos}");
                return true;
            }
            catch (NullReferenceException ex)
            {
                if (finalAttempt)
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] SpawnPointManager: clean teleport failed for {player.Username.Value}, respawning instead: {ex.Message}");
                    BaseballSpawnDiagnostics.Log($"TryTeleportPlayerClean respawn-after-nre id={player.OwnerClientId} label={label} target={spawnPos} error={ex.Message}");
                    PuckApiCompat.RespawnCharacter(player, spawnPos, spawnRot, player.Role);
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Moves Puck's PlayerPosition GameObjects to our spawn locations so the game's
        /// own spawning system also lands in the right place.
        /// </summary>
        private static readonly Vector3    SelectionCamPos = new Vector3(8.445f, 14.040f, -9.036f);
        private static readonly Quaternion SelectionCamRot = Quaternion.Euler(20.600f, 314.100f, 0.000f);

        public static void RepositionSelectionCameras() { }

        private static void OnBaseCameraEnabled(Dictionary<string, object> message)
        {
            if (message == null || !message.TryGetValue("baseCamera", out var camObj) || camObj == null) return;

            var name = (camObj as UnityEngine.Object)?.name ?? "";
            if (!name.Contains("Position Select"))
            {
                Debug.Log($"[{Plugin.MOD_NAME}] OnBaseCameraEnabled: skipping non-selection camera '{name}'");
                return;
            }

            var t = (camObj as Component)?.transform;
            if (t == null) return;

            t.position = SelectionCamPos;
            t.rotation = SelectionCamRot;
            Debug.Log($"[{Plugin.MOD_NAME}] OnBaseCameraEnabled: placed '{name}' at {SelectionCamPos} rot {SelectionCamRot.eulerAngles}");

            var team = name.Contains("Blue") ? PlayerTeam.Blue : PlayerTeam.Red;
            AddOutfieldToUI(team);
        }

        public static void MovePlayerPositions()
        {
            try
            {
                // Flatten all 9 baseball spawn positions in order
                var order = new[]
                {
                    BaseballPosition.Pitcher, BaseballPosition.Catcher,
                    BaseballPosition.FirstBase, BaseballPosition.SecondBase,
                    BaseballPosition.Shortstop, BaseballPosition.ThirdBase,
                    BaseballPosition.LeftField, BaseballPosition.CenterField,
                    BaseballPosition.RightField,
                };

                MoveSlots(PuckApiCompat.GetPlayerPositions(PlayerTeam.Red),  order, "Red");
                MoveSlots(PuckApiCompat.GetPlayerPositions(PlayerTeam.Blue), order, "Blue");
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

            // PuckApiCompat.GetPlayerPositions returns slots sorted Goalie-first, then by
            // InstanceID. The single Goalie slot is always the catcher; remaining Attacker
            // slots take the other field positions in stable order. Aligning by Role (rather
            // than by index into `order`) keeps each Puck slot anchored to the baseball
            // position whose Role actually matches it — otherwise the Goalie slot lands at
            // the Pitcher's mound and surrogate Attackers all stack on home plate.
            var attackerOrder = new System.Collections.Generic.List<BaseballPosition>(order.Length);
            foreach (var pos in order)
                if (pos != BaseballPosition.Catcher) attackerOrder.Add(pos);

            int attackerIdx = 0;
            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];
                if (slot == null) continue;
                // Skip fake client-only GOs (no NetworkObject) — they position
                // themselves via Spawns[] in CreateOutfieldPositions and must not
                // consume an attackerIdx entry here, which would misalign all
                // subsequent native Puck slots.
                if (slot.GetComponent<NetworkObject>() == null) continue;

                BaseballPosition target;
                if (slot.Role == PlayerRole.Goalie)
                {
                    target = BaseballPosition.Catcher;
                }
                else
                {
                    if (attackerIdx >= attackerOrder.Count) continue;
                    target = attackerOrder[attackerIdx++];
                }

                var newPos = Spawns[target];
                slot.transform.position = newPos;
                slot.Name = PositionLabels[target];
                Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: moved {teamLabel}[{i}] role={slot.Role} -> {target} ({slot.Name}) at {newPos}");
            }
        }
    }

    // ── Harmony patches ──────────────────────────────────────────────────────

    [HarmonyPatch]
    public static class SpawnPointPatches
    {
        // Suppress Puck's character despawn during FaceOff when we have a spawn
        // override for this player.  Puck calls Server_DespawnCharacter then
        // Server_SpawnCharacter whenever a player transitions to Play state.
        // Without suppression that cycle creates a 1-2 frame vanish flash and a
        // duplicate body that the cleanup code has to remove.  By skipping the
        // despawn we keep the existing body and just teleport it in
        // Server_SpawnCharacter_Prefix below.
        [HarmonyPatch(typeof(Player), "Server_DespawnCharacter")]
        [HarmonyPrefix]
        public static bool Server_DespawnCharacter_Prefix(Player __instance)
        {
            try
            {
                if (NetworkManager.Singleton?.IsServer != true) return true;
                if (__instance.PlayerBody == null || __instance.Stick == null) return true;

                var gm = NetworkBehaviourSingleton<GameManager>.Instance;
                if (gm == null) return true;
                var phase = gm.GameState.Value.Phase;
                if (phase != GamePhase.FaceOff && phase != GamePhase.Play) return true;

                Vector3 custom = SpawnPointManager.GetSpawnPositionForPlayer(__instance);
                if (custom == Vector3.zero) return true;

                BaseballSpawnDiagnostics.Log($"Server_DespawnCharacter suppressed id={__instance.OwnerClientId} name={__instance.Username.Value} phase={phase}");
                return false; // skip despawn — Server_SpawnCharacter will teleport instead
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] DespawnCharacter patch error: {ex.Message}");
                return true;
            }
        }

        [HarmonyPatch(typeof(Player), nameof(Player.Server_SpawnCharacter))]
        [HarmonyPrefix]
        public static bool Server_SpawnCharacter_Prefix(Player __instance, ref Vector3 position, ref Quaternion rotation, PlayerRole role)
        {
            try
            {
                Vector3 custom = SpawnPointManager.GetSpawnPositionForPlayer(__instance);
                BaseballSpawnDiagnostics.Log($"SpawnCharacter_Prefix id={__instance?.OwnerClientId} name={__instance?.Username.Value} incoming={position} role={role} custom={custom}");
                if (custom != Vector3.zero)
                {
                    position = custom;
                    rotation = SpawnPointManager.GetSpawnRotation(custom);

                    // Despawn was suppressed — body still exists, just teleport it.
                    if (__instance.PlayerBody != null && __instance.Stick != null)
                    {
                        BaseballSpawnDiagnostics.Log($"SpawnCharacter_Prefix teleport-in-place id={__instance.OwnerClientId} name={__instance.Username.Value} target={position}");
                        Debug.Log($"[{Plugin.MOD_NAME}] SpawnCharacter: teleport-in-place {__instance.Username.Value} -> {position}");
                        __instance.PlayerBody.Server_Teleport(position, rotation);
                        return false;
                    }

                    Debug.Log($"[{Plugin.MOD_NAME}] SpawnCharacter: overriding {__instance.Username.Value} {position} -> {custom}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] SpawnCharacter patch error: {ex.Message}");
            }
            return true;
        }

        [HarmonyPatch(typeof(Player), nameof(Player.Server_SpawnPlayerBody))]
        [HarmonyPrefix]
        public static void Server_SpawnPlayerBody_Prefix(Player __instance, ref Vector3 position, ref Quaternion rotation, PlayerRole role)
        {
            try
            {
                Vector3 custom = SpawnPointManager.GetSpawnPositionForPlayer(__instance);
                BaseballSpawnDiagnostics.Log($"SpawnPlayerBody_Prefix id={__instance?.OwnerClientId} name={__instance?.Username.Value} incoming={position} role={role} custom={custom}");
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

    // Dedicated clients receive PlayerPosition NetworkObjects asynchronously
    // after the level loads — so when Event_Everyone_OnLevelSpawned fires, the
    // first MovePlayerPositions() finds 0 slots and the position-select UI is
    // left with Puck's default slot names ("Center", "Left Wing", ...). Clicks
    // then map to BaseballPosition.None and the patch falls through to Puck's
    // hockey handler, breaking baseball position-select on dedicated.
    //
    // Postfixing OnNetworkSpawn re-runs MovePlayerPositions as each slot
    // replicates in, so the slot's Name lands on its baseball label as soon as
    // it exists locally. Server-side this is a redundant idempotent rename;
    // client-side it's the only path that ever assigns the names.
    [HarmonyPatch]
    public static class PlayerPositionSpawnPatch
    {
        [HarmonyPatch(typeof(PlayerPosition), "OnNetworkSpawn")]
        [HarmonyPostfix]
        public static void OnNetworkSpawn_Postfix()
        {
            try { SpawnPointManager.MovePlayerPositions(); }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] PlayerPositionSpawnPatch: {ex.Message}");
            }
        }
    }
}

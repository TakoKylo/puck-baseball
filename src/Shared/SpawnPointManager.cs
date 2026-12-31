using System;
using System.Collections;
using System.Collections.Generic;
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
            { BaseballPosition.Catcher,     Batting.CatcherSpot(0f, 0.2f) },
            { BaseballPosition.FirstBase,   new Vector3( -5.967f,  0.000f,  29.337f) },
            { BaseballPosition.SecondBase,  new Vector3(-20.040f,  0.000f,  30.820f) },
            { BaseballPosition.Shortstop,   new Vector3(-29.610f,  0.000f,  17.750f) },
            { BaseballPosition.ThirdBase,   new Vector3(-29.110f,  0.000f,   4.290f) },
            { BaseballPosition.LeftField,   new Vector3(-60.883f,  0.000f,  10.250f) },
            { BaseballPosition.CenterField, new Vector3(-50.080f,  0.000f,  50.080f) },
            { BaseballPosition.RightField,  new Vector3( -9.980f,  0.000f,  59.760f) },
        };

        public static readonly Vector3 PitcherSpawnLH = new Vector3(-15.703f, 0.000f, 12.773f); // LH pitcher
        // Pitchers who shoot stand beside the ball. Those who throw it by hand stand on the mound.
        public static readonly Vector3 PitcherSpawnByHand = new Vector3(-13.576f, 0.470f, 13.581f);

        public static Vector3 GetBatterSpawnForPlayer(Player player)
            => Batting.Spot(player != null ? player.Handedness : PlayerHandedness.Right);

        public static Vector3 GetPitcherSpawnForPlayer(Player player)
        {
            if (player != null && ServerHooks.PitchesByHand(player.OwnerClientId)) return PitcherSpawnByHand;
            PlayerHandedness h = player != null ? player.Handedness : PlayerHandedness.Right;
            return h == PlayerHandedness.Left ? PitcherSpawnLH : Spawns[BaseballPosition.Pitcher];
        }

        // A seat for each position, from one end of the dugout to the other. There is no more room than that: the
        // walls begin 0.15 m further on. Somebody who sits in a wall is thrown out of it once they may move.
        private static readonly Vector3[] RedBenchPositions = Row(new Vector3(-7.768f, 0f, -22.732f), new Vector3(-21.569f, 0f, -21.570f));
        private static readonly Vector3[] BlueBenchPositions = Row(new Vector3(21.559f, 0f, 21.599f), new Vector3(22.659f, 0f, 7.742f));

        private static Vector3[] Row(Vector3 first, Vector3 last)
        {
            var seats = new Vector3[9];
            for (int i = 0; i < seats.Length; i++) seats[i] = Vector3.Lerp(first, last, i / (seats.Length - 1f));
            return seats;
        }

        // Everyone has the seat of their position, so no two ever share one.
        public static Vector3 GetBenchPosition(Player player)
        {
            int seat = GetSlotIndex(PositionManager.GetPositionForPlayer(player));
            return seat < 0 ? Vector3.zero : BenchOf(player.Team)[seat];
        }

        private static Vector3[] BenchOf(PlayerTeam team) => team == PlayerTeam.Red ? RedBenchPositions : BlueBenchPositions;

        // Deterministic bench slot for a player without any baseball position.
        // Used so 7th+ players on a team don't all stack at Puck's default
        // spawn (which sits on the pitcher's mound after MoveSlots).
        public static Vector3 GetOverflowBenchSpawn(Player player)
        {
            if (player == null) return Vector3.zero;
            PlayerTeam team = player.Team;
            if (team != PlayerTeam.Red && team != PlayerTeam.Blue) return Vector3.zero;
            return BenchOf(team)[player.OwnerClientId % 9];
        }

        private static readonly Vector3 HomePlate   = new Vector3(-0.257f, 0f,  0.253f);
        private static readonly Vector3 FieldViewTarget = new Vector3(-13.576f, 0f, 13.581f);
        private const float POST_TELEPORT_SETTLE_SECONDS = 0.15f;
        private const float TELEPORT_RETRY_SECONDS = 0.05f;
        private const int TELEPORT_RETRY_ATTEMPTS = 8;
        // Don't re-teleport players that are already within this distance of their spawn —
        // avoids visible "snap" spam when the retry loop sweeps players that already landed.
        private const float ALREADY_AT_SPAWN_TOLERANCE = 0.6f;

        // Returns the correct facing rotation for a given spawn position.
        // The bench faces the mound, everyone in the field faces home plate.
        public static Quaternion GetSpawnRotation(Vector3 spawnPos)
        {
            Vector3 spawnXZ = new Vector3(spawnPos.x, 0f, spawnPos.z);
            foreach (var hand in new[] { PlayerHandedness.Right, PlayerHandedness.Left })
                if (Vector3.Distance(spawnXZ, Batting.Spot(hand)) < 0.5f) return Batting.Facing(hand);

            Vector3 target = IsBenchPosition(spawnPos) ? FieldViewTarget : HomePlate;
            Vector3 dir = new Vector3(target.x - spawnPos.x, 0f, target.z - spawnPos.z);
            if (dir == Vector3.zero) return Quaternion.identity;
            return Quaternion.LookRotation(dir.normalized);
        }

        // On a seat or right next to one. Older servers have theirs up to 1.9 m away from ours.
        public static bool IsInDugout(Vector3 pos) => IsBenchPosition(pos, 2f);

        private static bool IsBenchPosition(Vector3 pos, float within = 0.5f)
        {
            Vector3 posXZ = new Vector3(pos.x, 0f, pos.z);
            foreach (Vector3 bench in RedBenchPositions)
            {
                if (Vector3.Distance(posXZ, new Vector3(bench.x, 0f, bench.z)) < within)
                    return true;
            }
            foreach (Vector3 bench in BlueBenchPositions)
            {
                if (Vector3.Distance(posXZ, new Vector3(bench.x, 0f, bench.z)) < within)
                    return true;
            }
            return false;
        }

        private static bool initialized = false;
        private static SpawnPointDriver driver;
        private static Coroutine allPlayersTeleportRoutine;
        private static Coroutine fieldingTeleportRoutine;

        // Where baseball has put the position spots and the picker's cameras. They are part of the arena and move along when
        // CompetitiveAdjustments changes its size, which can be at any time: for clients it is after they joined.
        private static readonly Dictionary<Transform, Vector3> places = new Dictionary<Transform, Vector3>();

        private sealed class SpawnPointDriver : MonoBehaviour
        {
            private void Update()
            {
                foreach (var thing in places)
                    if (thing.Key != null && (thing.Key.position - thing.Value).sqrMagnitude > 0.0001f) thing.Key.position = thing.Value;
            }
        }

        private static void Place(Transform thing, Vector3 place)
        {
            thing.position = place;
            places[thing] = place;
        }

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballSpawnPointManager");
            UnityEngine.Object.DontDestroyOnLoad(go);
            driver = go.AddComponent<SpawnPointDriver>();

            ModeEvents.Subscribe<LevelSpawned>(OnLevelStarted);
            ModeEvents.Subscribe<LevelSpawned>(OnLevelSpawned);
            ModeEvents.Subscribe<LevelDespawned>(OnLevelDespawned);
            ModeEvents.Subscribe<GameStateChanged>(OnGamePhaseChanged);
            ModeEvents.Subscribe<BaseCameraEnabled>(OnBaseCameraEnabled);
            ModeEvents.Subscribe<PlayerPositionSpawned>(OnPlayerPositionSpawned);
            ModeEvents.Subscribe<PlayerSpawned>(OnPlayerSpawned);
            ModeEvents.Subscribe<PlayerGameStateChanged>(OnPlayerGameStateChanged);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                ModeEvents.Unsubscribe<LevelSpawned>(OnLevelStarted);
                ModeEvents.Unsubscribe<LevelSpawned>(OnLevelSpawned);
                ModeEvents.Unsubscribe<LevelDespawned>(OnLevelDespawned);
                ModeEvents.Unsubscribe<GameStateChanged>(OnGamePhaseChanged);
                ModeEvents.Unsubscribe<BaseCameraEnabled>(OnBaseCameraEnabled);
                ModeEvents.Unsubscribe<PlayerPositionSpawned>(OnPlayerPositionSpawned);
                ModeEvents.Unsubscribe<PlayerSpawned>(OnPlayerSpawned);
                ModeEvents.Unsubscribe<PlayerGameStateChanged>(OnPlayerGameStateChanged);
            }
            catch { }

            CleanupOutfieldPositions();
            places.Clear();
            HockeyPlaces.Restore();
            RestoreSelectionCameras();
            allPlayersTeleportRoutine = null;
            fieldingTeleportRoutine = null;

            if (driver != null)
            {
                BaseballMode.Discard(driver.gameObject);
                driver = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager shutdown");
        }

        // ── Events ───────────────────────────────────────────────────────────

        private static void OnLevelStarted(LevelSpawned _)
        {
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: OnLevelStarted");
            MovePlayerPositions();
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

        private static void OnLevelSpawned(LevelSpawned _)
        {
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: OnLevelSpawned");
            MovePlayerPositions();
            RepositionSelectionCameras();
            CreateOutfieldPositions();
        }

        private static void OnLevelDespawned(LevelDespawned _)
        {
            CleanupOutfieldPositions();
            places.Clear();
        }

        // A client joining late receives the position objects one by one after the level.
        private static void OnPlayerPositionSpawned(PlayerPositionSpawned message)
        {
            if (!outfieldSlots.Contains(message.PlayerPosition)) MovePlayerPositions();
        }

        // The claim of a player can arrive before the player does, or before their team.
        private static void OnPlayerSpawned(PlayerSpawned _) => ShowOutfieldClaims();
        private static void OnPlayerGameStateChanged(PlayerGameStateChanged _) => ShowOutfieldClaims();

        // The game has six position objects a team, so three more a team stand in for the outfield. They have
        // no NetworkObject. On clients they make the position-select screen, the HUD and the scoreboard show
        // the outfield like any other position. Clicks on them are handled by PositionSelectPatches.
        // On the server they give outfielders a Player.PlayerPosition like everyone else's. Other mods take
        // for granted that whoever is on the field has one: CompetitiveAdjustments reads it in every physics
        // step, and without it outfielders couldn't move.
        private static readonly List<PlayerPosition> outfieldSlots = new List<PlayerPosition>();

        private static void CreateOutfieldPositions()
        {
            if (NetworkManager.Singleton == null) return;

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
                    outfieldSlots.Add(pp);
                    if (!NetworkManager.Singleton.IsClient) continue; // nobody there looks for free positions
                    PlayerRegistry.AddPosition(pp);
                    EventManager.Trigger(new PlayerPositionSpawned(pp));
                }
            }
            ShowOutfieldClaims();
            Debug.Log($"[{Plugin.MOD_NAME}] CreateOutfieldPositions: created {outfieldSlots.Count} fake outfield slots");
        }

        private static void CleanupOutfieldPositions()
        {
            foreach (var slot in outfieldSlots)
            {
                if (slot == null) continue;
                SetClaimant(slot, null);
                PlayerRegistry.RemovePosition(slot);
                EventManager.Trigger(new PlayerPositionDespawned(slot));
                UnityEngine.Object.Destroy(slot.gameObject);
            }
            outfieldSlots.Clear();
        }

        // Puts the players who hold an outfield position in our stand-in slots.
        public static void ShowOutfieldClaims()
        {
            foreach (var slot in outfieldSlots)
                if (slot != null) SetClaimant(slot, PositionManager.FindClaimant(slot.Team, LabelToPosition(slot.Name)));
        }

        private static void SetClaimant(PlayerPosition slot, Player player)
        {
            var previous = slot.ClaimedByPlayer;
            if (previous == player) return;
            slot.ClaimedByPlayer = player;
            EventManager.Trigger(new PlayerPositionClaimedByPlayerChanged(slot, previous, player));
        }

        private static void OnGamePhaseChanged(GameStateChanged message)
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
                BaseballSpawnDiagnostics.Log($"GetSpawnPositionForPlayer batting id={player?.OwnerClientId} name={player?.Username} target={battingSpawn}");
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
                BaseballSpawnDiagnostics.Log($"GetSpawnPositionForPlayer overflow-bench id={player?.OwnerClientId} name={player?.Username} target={fallback}");
                return fallback;
            }
            if (pos == BaseballPosition.Pitcher)
            {
                Vector3 pitcherSpawn = GetPitcherSpawnForPlayer(player);
                BaseballSpawnDiagnostics.Log($"GetSpawnPositionForPlayer pitcher id={player?.OwnerClientId} name={player?.Username} hand={player?.Handedness} target={pitcherSpawn}");
                return pitcherSpawn;
            }
            if (Spawns.TryGetValue(pos, out var v))
            {
                BaseballSpawnDiagnostics.Log($"GetSpawnPositionForPlayer field id={player?.OwnerClientId} name={player?.Username} pos={pos} target={v}");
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
                Debug.LogWarning($"[{Plugin.MOD_NAME}] SpawnPointManager: skipped settle teleport for {player.Username}: {ex.Message}");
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
            spotsAtPitch.Clear();
            ReturnFielders(afterPlay: true);
        }

        // Where people stood at the last pitch. As in HCBB they can play anywhere in fair territory,
        // except for the pitcher and the catcher.
        private static readonly Dictionary<ulong, Vector3> spotsAtPitch = new Dictionary<ulong, Vector3>();

        public static void RememberFieldersAtPitch()
        {
            spotsAtPitch.Clear();
            foreach (var player in PuckPlayers.All)
            {
                if (player.PlayerBody == null || player.Team != InningManager.FieldingTeam || !MayStandAnywhere(player)) continue;
                Vector3 pos = player.PlayerBody.transform.position;
                bool fair = pos.x < HomePlate.x && pos.z > HomePlate.z;
                if (fair) spotsAtPitch[player.OwnerClientId] = new Vector3(pos.x, 0f, pos.z);
            }
        }

        // With another position they start from its own place.
        public static void ForgetSpotAtPitch(ulong clientId) => spotsAtPitch.Remove(clientId);

        private static bool MayStandAnywhere(Player player)
        {
            var position = PositionManager.GetPositionForPlayer(player);
            return !BotIdentity.IsFakeClientId(player.OwnerClientId)
                && position != BaseballPosition.Pitcher && position != BaseballPosition.Catcher;
        }

        // After a play everyone goes back to where they stood at the pitch. After a pitch without a
        // play only bots, the pitcher and the catcher are put back.
        public static void ReturnFielders(bool afterPlay)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (driver != null)
            {
                if (fieldingTeleportRoutine != null)
                    driver.StopCoroutine(fieldingTeleportRoutine);
                fieldingTeleportRoutine = driver.StartCoroutine(TeleportPlayersToSpawnsRoutine(InningManager.FieldingTeam, "fielder", afterPlay));
                return;
            }

            TeleportPlayersToSpawnsPass(InningManager.FieldingTeam, "fielder", finalAttempt: true, afterPlay);
        }

        private static IEnumerator TeleportPlayersToSpawnsRoutine(PlayerTeam onlyTeam, string label, bool afterPlay = true)
        {
            yield return null;

            for (int attempt = 0; attempt < TELEPORT_RETRY_ATTEMPTS; attempt++)
            {
                bool finalAttempt = attempt == TELEPORT_RETRY_ATTEMPTS - 1;
                bool pending = TeleportPlayersToSpawnsPass(onlyTeam, label, finalAttempt, afterPlay);
                if (!pending) break;

                yield return new WaitForSeconds(TELEPORT_RETRY_SECONDS);
            }

            if (onlyTeam == PlayerTeam.None)
                allPlayersTeleportRoutine = null;
            else
                fieldingTeleportRoutine = null;
        }

        private static bool TeleportPlayersToSpawnsPass(PlayerTeam onlyTeam, string label, bool finalAttempt, bool afterPlay = true)
        {
            try
            {
                bool pending = false;
                foreach (var player in PuckPlayers.All)
                {
                    if (player == null) continue;
                    if (player.Team != PlayerTeam.Blue && player.Team != PlayerTeam.Red) continue;
                    if (onlyTeam != PlayerTeam.None && player.Team != onlyTeam) continue;
                    // Still choosing a position
                    if (PositionManager.GetPositionForPlayer(player) == BaseballPosition.None) continue;

                    ServerHooks.ApplyRoleForHalf(player);

                    Vector3 spawnPos = GetSpawnPositionForPlayer(player);
                    if (onlyTeam != PlayerTeam.None && MayStandAnywhere(player))
                    {
                        if (!afterPlay && player.PlayerBody != null) continue;
                        if (spotsAtPitch.TryGetValue(player.OwnerClientId, out Vector3 spot)) spawnPos = spot;
                    }
                    if (spawnPos == Vector3.zero)
                    {
                        Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: no {label} position for {player.Username}, skipping");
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
                Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: respawned {label} {player.Username} at {spawnPos}");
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
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] SpawnPointManager: respawned {label} {player.Username}; stick was missing during teleport");
                    return true;
                }

                return false;
            }

            try
            {
                BaseballSpawnDiagnostics.Log($"TryTeleportPlayerClean teleport id={player.OwnerClientId} label={label} from={player.PlayerBody.transform.position} to={spawnPos}");
                TeleportPlayerClean(player, spawnPos, spawnRot);
                Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: teleported {label} {player.Username} to {spawnPos}");
                return true;
            }
            catch (NullReferenceException ex)
            {
                if (finalAttempt)
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] SpawnPointManager: clean teleport failed for {player.Username}, respawning instead: {ex.Message}");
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

        private static readonly Dictionary<Transform, (Vector3 Position, Quaternion Rotation)> hockeyCameras
            = new Dictionary<Transform, (Vector3 Position, Quaternion Rotation)>();

        public static void RepositionSelectionCameras()
        {
            foreach (var camera in UnityEngine.Object.FindObjectsByType<BaseCamera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                PlaceSelectionCamera(camera);
        }

        private static void OnBaseCameraEnabled(BaseCameraEnabled message) => PlaceSelectionCamera(message.BaseCamera);

        private static void PlaceSelectionCamera(BaseCamera camera)
        {
            if (camera == null || !camera.name.Contains("Position Select")) return;

            var t = camera.transform;
            if (!hockeyCameras.ContainsKey(t)) hockeyCameras[t] = (t.localPosition, t.localRotation); // as in HockeyPlaces
            t.rotation = SelectionCamRot;
            Place(t, SelectionCamPos);
            Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: placed '{camera.name}' at {SelectionCamPos} rot {SelectionCamRot.eulerAngles}");
        }

        private static void RestoreSelectionCameras()
        {
            foreach (var camera in hockeyCameras)
                if (camera.Key != null) camera.Key.SetLocalPositionAndRotation(camera.Value.Position, camera.Value.Rotation);
            hockeyCameras.Clear();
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
            // network id. The single Goalie slot is always the catcher; remaining Attacker
            // slots take the other field positions in stable order. Aligning by Role (rather
            // than by index into `order`) keeps each Puck slot anchored to the baseball
            // position whose Role actually matches it — otherwise the Goalie slot lands at
            // the Pitcher's mound.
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

                HockeyPlaces.Remember(slot);
                var newPos = Spawns[target];
                Place(slot.transform, newPos);
                slot.Name = PositionLabels[target];
                Debug.Log($"[{Plugin.MOD_NAME}] SpawnPointManager: moved {teamLabel}[{i}] role={slot.Role} -> {target} ({slot.Name}) at {newPos}");
            }
        }
    }
}

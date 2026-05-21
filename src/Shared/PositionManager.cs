using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    public enum BaseballPosition : byte
    {
        None = 0,
        Pitcher = 1,
        Catcher = 2,
        FirstBase = 3,
        SecondBase = 4,
        Shortstop = 5,
        ThirdBase = 6,
        LeftField = 7,
        CenterField = 8,
        RightField = 9,
    }

    public static class PositionManager
    {
        private static bool initialized = false;

        // Server-side: per-team claim tracking
        private static Dictionary<PlayerTeam, Dictionary<BaseballPosition, ulong>> teamClaims
            = new Dictionary<PlayerTeam, Dictionary<BaseballPosition, ulong>>
            {
                { PlayerTeam.Red,  new Dictionary<BaseballPosition, ulong>() },
                { PlayerTeam.Blue, new Dictionary<BaseballPosition, ulong>() },
            };

        // Server-side: reverse lookup
        private static Dictionary<ulong, BaseballPosition> playerPosition
            = new Dictionary<ulong, BaseballPosition>();

        private const string MSG_CLAIM    = "baseball:ClaimPosition";
        private const string MSG_UPDATE   = "baseball:PositionUpdate";

        public static void Initialize()
        {
            if (initialized) return;

            EventManager.AddEventListener(
                "Event_Everyone_OnPlayerGameStateChanged", OnPlayerTeamChanged);

            // Defer NetworkManager-dependent setup until the level is ready
            EventManager.AddEventListener(
                "Event_Everyone_OnLevelSpawned", OnLevelStarted);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] PositionManager initialized");
        }

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
            var messaging = NetworkManager.Singleton?.CustomMessagingManager;
            if (messaging == null) return;

            // Register the appropriate messaging handler based on role
            if (NetworkManager.Singleton.IsServer)
            {
                messaging.RegisterNamedMessageHandler(MSG_CLAIM, OnClaimMessageReceived);
                Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: registered server claim handler");
            }
            else
            {
                messaging.RegisterNamedMessageHandler(MSG_UPDATE, OnPositionUpdateReceived);
                Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: registered client update handler");
            }
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnPlayerGameStateChanged", OnPlayerTeamChanged);
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnLevelSpawned", OnLevelStarted);
            }
            catch { }

            try
            {
                if (NetworkManager.Singleton?.CustomMessagingManager != null)
                {
                    NetworkManager.Singleton.CustomMessagingManager
                        .UnregisterNamedMessageHandler(MSG_CLAIM);
                    NetworkManager.Singleton.CustomMessagingManager
                        .UnregisterNamedMessageHandler(MSG_UPDATE);
                }
            }
            catch { }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] PositionManager shutdown");
        }

        // ── Public API ──────────────────────────────────────────────────────

        public static BaseballPosition GetPositionForPlayer(Player player)
        {
            if (player == null) return BaseballPosition.None;
            if (playerPosition.TryGetValue(player.OwnerClientId, out var pos))
                return pos;
            return BaseballPosition.None;
        }

        public static bool TryGetClientPosition(ulong clientId, PlayerTeam team, out BaseballPosition pos)
        {
            pos = BaseballPosition.None;

            if (playerPosition.TryGetValue(clientId, out pos))
                return true;

            if (!ClientTeamClaims.TryGetValue(team, out var claims))
                return false;

            foreach (var kv in claims)
            {
                if (kv.Value != clientId) continue;
                pos = kv.Key;
                return true;
            }

            return false;
        }

        public static bool IsTeamPositionClaimed(PlayerTeam team, BaseballPosition pos)
        {
            if (!teamClaims.TryGetValue(team, out var claims)) return false;
            return claims.ContainsKey(pos);
        }

        public static void ReconcileActivePlayerClaims()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            var pm = PlayerManager.Instance;
            if (pm == null) return;

            var players = pm.GetPlayers().Where(p => p != null).ToList();
            var activeIds = new HashSet<ulong>(players.Select(p => p.OwnerClientId));

            foreach (var teamEntry in teamClaims)
            {
                PlayerTeam team = teamEntry.Key;
                foreach (var claim in teamEntry.Value.ToArray())
                {
                    Player owner = pm.GetPlayerByClientId(claim.Value);
                    if (owner != null && owner.Team == team)
                        continue;

                    teamEntry.Value.Remove(claim.Key);
                    playerPosition.Remove(claim.Value);
                    BroadcastPositionUpdate(claim.Value, PlayerTeam.None, BaseballPosition.None);
                }
            }

            foreach (ulong id in playerPosition.Keys.ToArray())
            {
                if (!activeIds.Contains(id))
                    playerPosition.Remove(id);
            }

            foreach (Player player in players)
            {
                if (DebugCommandHandler.IsFakeClientId(player.OwnerClientId)) continue;
                PlayerTeam team = player.Team;
                if (team != PlayerTeam.Red && team != PlayerTeam.Blue) continue;

                if (playerPosition.TryGetValue(player.OwnerClientId, out BaseballPosition existing)
                    && teamClaims.TryGetValue(team, out var existingClaims)
                    && existingClaims.TryGetValue(existing, out ulong existingOwner)
                    && existingOwner == player.OwnerClientId)
                {
                    continue;
                }

                BaseballPosition pos = BaseballPosition.None;
                if (player.PlayerPosition != null)
                    pos = SpawnPointManager.LabelToPosition(player.PlayerPosition.Name);
                if (pos == BaseballPosition.None) continue;

                var claims = teamClaims[team];
                if (claims.TryGetValue(pos, out ulong occupant) && occupant != player.OwnerClientId)
                {
                    if (!DebugCommandHandler.IsFakeClientId(occupant))
                    {
                        Debug.LogWarning($"[{Plugin.MOD_NAME}] PositionManager: cannot reconcile {player.Username.Value} to {team} {pos}; occupied by {occupant}");
                        continue;
                    }

                    ClearPlayerClaimAcrossTeams(occupant);
                }

                ClearPlayerClaimAcrossTeams(player.OwnerClientId);
                claims[pos] = player.OwnerClientId;
                playerPosition[player.OwnerClientId] = pos;
                BroadcastPositionUpdate(player.OwnerClientId, team, pos);
                Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: reconciled {player.Username.Value} to {team} {pos}");
            }
        }

        // Called by DebugCommandHandler for bot assignment (bypasses networking/validation)
        public static void ForceSetPosition(ulong clientId, PlayerTeam team, BaseballPosition pos)
        {
            if (!teamClaims.ContainsKey(team)) return;
            ClearPlayerClaimAcrossTeams(clientId);
            teamClaims[team][pos] = clientId;
            playerPosition[clientId] = pos;
            BroadcastPositionUpdate(clientId, team, pos);
        }

        // Removes a client's claim from all teams (used by ForceSetPosition and bot cleanup)
        public static void ClearPlayerClaimAcrossTeams(ulong clientId)
        {
            foreach (var claims in teamClaims.Values)
            {
                BaseballPosition? toRemove = null;
                foreach (var kv in claims)
                    if (kv.Value == clientId) { toRemove = kv.Key; break; }
                if (toRemove.HasValue) claims.Remove(toRemove.Value);
            }
            playerPosition.Remove(clientId);
            BroadcastPositionUpdate(clientId, PlayerTeam.None, BaseballPosition.None);
        }

        public static void ResetClaims()
        {
            teamClaims[PlayerTeam.Red].Clear();
            teamClaims[PlayerTeam.Blue].Clear();
            playerPosition.Clear();
            Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: claims reset");
        }

        // ── Server: receive claim request from client ────────────────────────

        private static void OnClaimMessageReceived(ulong senderClientId, FastBufferReader reader)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            reader.ReadByte(out byte positionByte);
            var requestedPos = (BaseballPosition)positionByte;

            var playerManager = PlayerManager.Instance;
            if (playerManager == null) return;

            Player player = null;
            foreach (var p in playerManager.GetPlayers())
            {
                if (p.OwnerClientId == senderClientId) { player = p; break; }
            }
            if (player == null) return;

            PlayerTeam team = player.Team;
            if (team != PlayerTeam.Red && team != PlayerTeam.Blue) return;

            var claims = teamClaims[team];

            // Exclusivity: one real player per position, but bots yield. If a
            // bot is on the requested position, evict it so the real player can
            // take over. A real-player conflict is rejected with a chat hint.
            if (claims.TryGetValue(requestedPos, out ulong ownerId) && ownerId != senderClientId)
            {
                if (DebugCommandHandler.IsFakeClientId(ownerId))
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: bot id:{ownerId} yields {requestedPos} on {team} to {player.Username.Value}");
                    // EvictBot calls ClearPlayerClaimAcrossTeams which removes the
                    // bot's entry from this same teamClaims dictionary, so the
                    // claims reference below sees the post-eviction state.
                    DebugCommandHandler.EvictBot(ownerId);
                }
                else
                {
                    var occupant = playerManager.GetPlayerByClientId(ownerId);
                    string occupantName = occupant?.Username.Value.ToString() ?? $"id:{ownerId}";
                    Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: {requestedPos} already claimed on {team} by {ownerId}, rejecting {senderClientId}");
                    GameChat.Send($"[POS] {requestedPos} on {team} is taken by {occupantName}");
                    return;
                }
            }

            // Remove any previous claim by this player
            ClearPlayerClaim(senderClientId, team);

            // Record claim
            claims[requestedPos] = senderClientId;
            playerPosition[senderClientId] = requestedPos;
            Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: {player.Username.Value} claimed {requestedPos} on {team}");

            // Broadcast update to all clients
            BroadcastPositionUpdate(senderClientId, team, requestedPos);

            // Transition player into Play state by claiming any available Puck position slot
            TransitionPlayerToPlay(player, team, requestedPos);
        }

        private static void ClearPlayerClaim(ulong clientId, PlayerTeam team)
        {
            if (!teamClaims.TryGetValue(team, out var claims)) return;

            BaseballPosition? toRemove = null;
            foreach (var kv in claims)
            {
                if (kv.Value == clientId) { toRemove = kv.Key; break; }
            }
            if (toRemove.HasValue)
                claims.Remove(toRemove.Value);

            playerPosition.Remove(clientId);
        }

        private static void BroadcastPositionUpdate(ulong clientId, PlayerTeam team, BaseballPosition pos)
        {
            if (NetworkManager.Singleton?.CustomMessagingManager == null) return;

            var clients = NetworkManager.Singleton.ConnectedClientsIds;
            foreach (ulong targetId in clients)
            {
                using var writer = new FastBufferWriter(10, Allocator.Temp);
                writer.WriteValueSafe(clientId);
                writer.WriteByte((byte)team);
                writer.WriteByte((byte)pos);
                NetworkManager.Singleton.CustomMessagingManager
                    .SendNamedMessage(MSG_UPDATE, targetId, writer);
            }
        }

        public static PlayerRole GetRoleForPosition(BaseballPosition pos)
        {
            return pos == BaseballPosition.Catcher ? PlayerRole.Goalie : PlayerRole.Attacker;
        }

        public static PlayerRole GetRoleForPosition(BaseballPosition pos, PlayerTeam team)
        {
            if (pos != BaseballPosition.Catcher) return PlayerRole.Attacker;
            if (IsWarmupPhase()) return PlayerRole.Attacker;
            return team == InningManager.FieldingTeam ? PlayerRole.Goalie : PlayerRole.Attacker;
        }

        public static void ApplyCurrentRoleForHalf(Player player)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (player == null) return;
            if (player.Team != PlayerTeam.Blue && player.Team != PlayerTeam.Red) return;

            BaseballPosition pos = GetPositionForPlayer(player);
            PlayerRole desiredRole = GetRoleForPosition(pos, player.Team);
            if (player.Role == desiredRole) return;

            BaseballSpawnDiagnostics.Log($"ApplyCurrentRoleForHalf start id={player.OwnerClientId} name={player.Username.Value} team={player.Team} baseball={pos} currentRole={player.Role} desiredRole={desiredRole} body={(player.PlayerBody != null ? player.PlayerBody.transform.position.ToString("F2") : "null")}");
            EnsurePuckPositionReference(player, desiredRole);

            Vector3 spawnPos = player.PlayerBody != null
                ? player.PlayerBody.transform.position
                : SpawnPointManager.GetSpawnPositionForPlayer(player);
            Quaternion spawnRot = player.PlayerBody != null
                ? player.PlayerBody.transform.rotation
                : SpawnPointManager.GetSpawnRotation(spawnPos);

            if (spawnPos == Vector3.zero)
                spawnPos = SpawnPointManager.GetSpawnPosition(pos);
            if (spawnPos == Vector3.zero)
                return;
            if (spawnRot == default(Quaternion))
                spawnRot = SpawnPointManager.GetSpawnRotation(spawnPos);

            PuckApiCompat.RespawnCharacter(player, spawnPos, spawnRot, desiredRole);
            BaseballSpawnDiagnostics.Log($"ApplyCurrentRoleForHalf done id={player.OwnerClientId} target={spawnPos} desiredRole={desiredRole}");
            Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: switched {player.Username.Value} to {desiredRole} for {pos} on {player.Team}");
        }

        public static void RefreshAllPlayerRolesForCurrentHalf()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            try
            {
                var pm = PlayerManager.Instance;
                if (pm == null) return;

                foreach (var player in pm.GetPlayers())
                    ApplyCurrentRoleForHalf(player);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] PositionManager: role refresh error: {ex.Message}");
            }
        }

        private static bool IsWarmupPhase()
        {
            var gm = NetworkBehaviourSingleton<GameManager>.Instance;
            return gm != null && gm.GameState.Value.Phase == GamePhase.Warmup;
        }

        public static void TransitionPlayerToPlay(Player player, PlayerTeam team, BaseballPosition desiredPos = BaseballPosition.None)
        {
            try
            {
                var slots = PuckApiCompat.GetPlayerPositions(team);

                if (slots == null) return;

                PlayerRole desiredRole = GetRoleForPosition(desiredPos, team);
                PlayerPosition available = null;

                if (desiredPos != BaseballPosition.None)
                {
                    int desiredIndex = SpawnPointManager.GetSlotIndex(desiredPos);
                    if (desiredIndex >= 0 && desiredIndex < slots.Count)
                    {
                        var desiredSlot = slots[desiredIndex];
                        if (IsUsablePuckSlot(desiredSlot) && desiredSlot.Role == desiredRole &&
                            (!desiredSlot.IsClaimed || desiredSlot.ClaimedByPlayer == player))
                            available = desiredSlot;
                    }
                }

                // Claim a real networked Puck slot to trigger Play state. Outfield
                // baseball slots are client-only visuals, so they use any spare
                // networked slot here while the mod keeps the real baseball claim.
                if (available == null)
                    available = slots.FirstOrDefault(s => IsUsablePuckSlot(s) && !s.IsClaimed && s.Role == desiredRole);
                // Last resort for Attackers: any unclaimed slot that isn't the Goalie slot
                if (available == null && desiredRole == PlayerRole.Attacker)
                    available = slots.FirstOrDefault(s => IsUsablePuckSlot(s) && !s.IsClaimed && s.Role != PlayerRole.Goalie);
                if (available == null)
                    available = slots.FirstOrDefault(s => IsUsablePuckSlot(s) && !s.IsClaimed);
                if (available == null && player.PlayerPosition != null && IsUsablePuckSlot(player.PlayerPosition))
                    available = player.PlayerPosition;

                if (available != null)
                {
                    available.Server_Claim(player);
                    PuckApiCompat.SetPlayerGameState(player, PlayerPhase.Play, team, desiredRole);
                    Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: claimed Puck slot '{available.Name}' ({available.Role}) for {player.Username.Value}");
                }
                else
                {
                    var surrogate = FindSurrogatePuckSlot(slots, desiredRole);
                    if (surrogate != null)
                    {
                        AssignSurrogatePuckSlot(player, surrogate);
                        PuckApiCompat.SetPlayerGameState(player, PlayerPhase.Play, team, desiredRole);
                        SpawnAtBaseballPosition(player, desiredPos, desiredRole);
                        Debug.LogWarning($"[{Plugin.MOD_NAME}] PositionManager: using occupied Puck slot '{surrogate.Name}' as spawn surrogate for {player.Username.Value}; baseball claim remains {desiredPos}");
                        return;
                    }

                    PuckApiCompat.SetPlayerGameState(player, PlayerPhase.Play, team, desiredRole);
                    SpawnAtBaseballPosition(player, desiredPos, desiredRole);
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] PositionManager: no Puck slots available for {player.Username.Value}; spawned from baseball claim only");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] PositionManager: error transitioning to Play: {ex.Message}");
            }
        }

        private static bool IsUsablePuckSlot(PlayerPosition slot)
        {
            return slot != null && slot.GetComponent<NetworkObject>() != null;
        }

        private static bool EnsurePuckPositionReference(Player player, PlayerRole desiredRole)
        {
            if (player == null) return false;
            if (player.PlayerPosition != null && IsUsablePuckSlot(player.PlayerPosition)) return true;

            var slots = PuckApiCompat.GetPlayerPositions(player.Team);
            var surrogate = FindSurrogatePuckSlot(slots, desiredRole);
            if (surrogate == null) return false;

            AssignSurrogatePuckSlot(player, surrogate);
            return true;
        }

        private static PlayerPosition FindSurrogatePuckSlot(IReadOnlyList<PlayerPosition> slots, PlayerRole desiredRole)
        {
            if (slots == null) return null;

            var surrogate = slots.FirstOrDefault(s => IsUsablePuckSlot(s) && s.Role == desiredRole);
            if (surrogate == null && desiredRole == PlayerRole.Attacker)
                surrogate = slots.FirstOrDefault(s => IsUsablePuckSlot(s) && s.Role != PlayerRole.Goalie);
            if (surrogate == null)
                surrogate = slots.FirstOrDefault(IsUsablePuckSlot);

            return surrogate;
        }

        private static void AssignSurrogatePuckSlot(Player player, PlayerPosition slot)
        {
            if (player == null || !IsUsablePuckSlot(slot)) return;
            if (player.PlayerPositionReference == null) return;
            player.PlayerPositionReference.Value = new NetworkObjectReference(slot.NetworkObject);
        }

        private static void SpawnAtBaseballPosition(Player player, BaseballPosition desiredPos, PlayerRole role = PlayerRole.Attacker)
        {
            if (player == null || desiredPos == BaseballPosition.None) return;

            Vector3 spawnPos = SpawnPointManager.GetSpawnPositionForPlayer(player);
            if (spawnPos == Vector3.zero)
                spawnPos = SpawnPointManager.GetSpawnPosition(desiredPos);
            if (spawnPos == Vector3.zero)
                return;

            Vector3 homeDir = new Vector3(-0.257f, 0f, 0.253f) - spawnPos;
            homeDir.y = 0f;
            Quaternion rot = homeDir == Vector3.zero
                ? Quaternion.identity
                : Quaternion.LookRotation(homeDir.normalized);

            if (player.PlayerBody != null)
            {
                if (player.PlayerBody.Rigidbody != null)
                {
                    player.PlayerBody.Rigidbody.isKinematic = false;
                    player.PlayerBody.Rigidbody.constraints = RigidbodyConstraints.None;
                    player.PlayerBody.Rigidbody.linearVelocity = Vector3.zero;
                    player.PlayerBody.Rigidbody.angularVelocity = Vector3.zero;
                }
                player.PlayerBody.Server_Unfreeze();
                if (player.Stick?.Rigidbody != null)
                {
                    player.Stick.Rigidbody.isKinematic = false;
                    player.Stick.Rigidbody.constraints = RigidbodyConstraints.None;
                    player.Stick.Rigidbody.linearVelocity = Vector3.zero;
                    player.Stick.Rigidbody.angularVelocity = Vector3.zero;
                    player.Stick.Server_Unfreeze();
                }
                player.PlayerBody.Server_Teleport(spawnPos, rot);
            }
            else
                PuckApiCompat.RespawnCharacter(player, spawnPos, rot, role);
        }

        // ── Client: receive position update broadcast ────────────────────────

        // Client-side mirror of team claims (for UI greying)
        public static Dictionary<PlayerTeam, Dictionary<BaseballPosition, ulong>> ClientTeamClaims
            = new Dictionary<PlayerTeam, Dictionary<BaseballPosition, ulong>>
            {
                { PlayerTeam.Red,  new Dictionary<BaseballPosition, ulong>() },
                { PlayerTeam.Blue, new Dictionary<BaseballPosition, ulong>() },
            };

        private static void OnPositionUpdateReceived(ulong senderClientId, FastBufferReader reader)
        {
            reader.ReadValueSafe(out ulong playerId);
            reader.ReadByte(out byte teamByte);
            reader.ReadByte(out byte posByte);

            var team = (PlayerTeam)teamByte;
            var pos  = (BaseballPosition)posByte;

            // Remove any old claim for this player across both teams
            foreach (var claims in ClientTeamClaims.Values)
            {
                BaseballPosition? old = null;
                foreach (var kv in claims)
                    if (kv.Value == playerId) { old = kv.Key; break; }
                if (old.HasValue) claims.Remove(old.Value);
            }

            if (pos == BaseballPosition.None)
                return;

            if (!ClientTeamClaims.ContainsKey(team)) return;

            ClientTeamClaims[team][pos] = playerId;
            Debug.Log($"[{Plugin.MOD_NAME}] PositionManager (client): player {playerId} claimed {pos} on {team}");
        }

        // ── Event: clear claim when player leaves/switches team ─────────────

        private static void OnPlayerTeamChanged(Dictionary<string, object> message)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            if (!PuckApiCompat.TryGetPlayerTeamChange(message, out var player, out var oldTeam, out var newTeam))
                return;

            ClearPlayerClaim(player.OwnerClientId, oldTeam);

            // Auto-claim any Puck slot so the player can spawn immediately (pattern from de_dust_2 AutoPositionAssign)
            if (newTeam != PlayerTeam.Blue && newTeam != PlayerTeam.Red) return;

            try
            {
                var slots = PuckApiCompat.GetPlayerPositions(newTeam);
                if (slots == null) return;
                var available = slots.FirstOrDefault(s => IsUsablePuckSlot(s) && !s.IsClaimed);

                // Mid-match join: every slot may already be bot-claimed. Evict the
                // first bot-held slot so the new real player can spawn. Manual
                // claim through the position UI lets them pick a different spot
                // later — this is only the bootstrap to get them out of the
                // spectator/no-slot state.
                if (available == null)
                {
                    var botSlot = slots.FirstOrDefault(s =>
                        IsUsablePuckSlot(s)
                        && s.IsClaimed
                        && s.ClaimedByPlayer != null
                        && DebugCommandHandler.IsFakePlayer(s.ClaimedByPlayer));
                    if (botSlot != null && botSlot.ClaimedByPlayer != null)
                    {
                        ulong botId = botSlot.ClaimedByPlayer.OwnerClientId;
                        DebugCommandHandler.EvictBot(botId);
                        // Defensive: bot's own PlayerPosition may have pointed
                        // to a different slot, so explicitly unclaim the slot
                        // we're about to give the player. No-op if EvictBot
                        // already freed it.
                        if (botSlot.IsClaimed)
                            botSlot.Server_Unclaim();
                        available = botSlot;
                    }
                }

                if (available != null)
                {
                    available.Server_Claim(player);
                    Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: auto-claimed Puck slot '{available.Name}' for {player.Username.Value}");

                    // Also record the corresponding baseball position so fill_bots skips it
                    var baseballPos = SpawnPointManager.LabelToPosition(available.Name);
                    if (baseballPos != BaseballPosition.None)
                    {
                        ForceSetPosition(player.OwnerClientId, newTeam, baseballPos);
                        Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: auto-claimed baseball position {baseballPos} for {player.Username.Value}");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] PositionManager: auto-claim error: {ex.Message}");
            }
        }
    }
}

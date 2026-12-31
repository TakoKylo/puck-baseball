#if !CLIENT_BUILD
using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-only half of PositionManager. The Shared partial holds public API,
    // message constants, and the client-side claim mirror. This file owns the
    // server-authoritative teamClaims dictionary, the claim handler, role
    // transitions, and the network broadcast.
    //
    // A player's baseball position is the real one. The game's own PlayerPosition
    // slots only mirror it: there are six a team, and our own stand in for the
    // outfield (SpawnPointManager). The mirror is what the game shows on its
    // position-select screen and scoreboard, and what other mods go by.
    public static partial class PositionManager
    {
        // Per-team claim tracking — only populated on the server side.
        private static Dictionary<PlayerTeam, Dictionary<BaseballPosition, ulong>> teamClaims
            = new Dictionary<PlayerTeam, Dictionary<BaseballPosition, ulong>>
            {
                { PlayerTeam.Red,  new Dictionary<BaseballPosition, ulong>() },
                { PlayerTeam.Blue, new Dictionary<BaseballPosition, ulong>() },
            };

        // ── Partial method implementations ──────────────────────────────────

        static partial void RegisterServerClaimHandler()
        {
            NetworkManager.Singleton.CustomMessagingManager
                .RegisterNamedMessageHandler(MSG_CLAIM, OnClaimMessageReceived);

            // Expose the role-transition methods through Shared/ServerHooks so
            // BatterManager / SpawnPointManager can call them from their
            // server-only methods without referencing this Server-partial type.
            ServerHooks.ApplyRoleForHalf    = ApplyCurrentRoleForHalf;
            ServerHooks.RefreshRolesForHalf = RefreshAllPlayerRolesForCurrentHalf;
            ServerHooks.ResendPositions     = ResendPositions;

            Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: registered server claim handler");
        }

        static partial void ShutdownServer()
        {
            ServerHooks.ApplyRoleForHalf    = _ => { };
            ServerHooks.RefreshRolesForHalf = () => { };
            ServerHooks.ResendPositions     = () => { };
            ResetClaims();
        }

        // Disconnect cleanup: the stale claim must not block other players from
        // picking that position, nor the batting order from moving on.
        static partial void HandlePlayerRemoved(PlayerDespawned message)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            try
            {
                BatterManager.RemoveFromLineup(message.Player.OwnerClientId);
                ReconcileActivePlayerClaims();
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] PositionManager: error reconciling on player removal: {ex.Message}");
            }
        }

        // The game sends a player who picked a team on to position select, where they
        // pick one of that team's positions.
        static partial void HandlePlayerTeamChanged(PlayerGameStateChanged message)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!PuckApiCompat.TryGetPlayerTeamChange(message, out var player, out _, out _)) return;
            if (GetPositionForPlayer(player) != BaseballPosition.None) Server_Release(player);
            BatterManager.RemoveFromLineup(player.OwnerClientId);
        }

        // ── Public server-side API ──────────────────────────────────────────

        public static bool IsTeamPositionClaimed(PlayerTeam team, BaseballPosition pos)
        {
            if (!teamClaims.TryGetValue(team, out var claims)) return false;
            return claims.ContainsKey(pos);
        }

        // Drops claims whose player is gone or changed teams.
        public static void ReconcileActivePlayerClaims()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            foreach (var teamEntry in teamClaims)
            {
                PlayerTeam team = teamEntry.Key;
                foreach (var claim in teamEntry.Value.ToArray())
                {
                    Player owner = PuckPlayers.ByClientId(claim.Value);
                    if (owner != null && owner.Team == team)
                        continue;

                    teamEntry.Value.Remove(claim.Key);
                    playerPosition.Remove(claim.Value);
                    BroadcastPositionUpdate(claim.Value, PlayerTeam.None, BaseballPosition.None);
                }
            }

            var activeIds = new HashSet<ulong>(PuckPlayers.All.Select(p => p.OwnerClientId));
            foreach (ulong id in playerPosition.Keys.ToArray())
            {
                if (!activeIds.Contains(id))
                    playerPosition.Remove(id);
            }
        }

        public static void ForceSetPosition(ulong clientId, PlayerTeam team, BaseballPosition pos)
        {
            if (!teamClaims.ContainsKey(team)) return;
            ClearPlayerClaimAcrossTeams(clientId);
            teamClaims[team][pos] = clientId;
            playerPosition[clientId] = pos;
            BroadcastPositionUpdate(clientId, team, pos);
        }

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

        // The player gives up their position: they went back to position select or left the team.
        public static void Server_Release(Player player)
        {
            if (NetworkManager.Singleton?.IsServer != true || player == null) return;
            ClearPlayerClaimAcrossTeams(player.OwnerClientId);
            if (player.PlayerPosition != null) player.PlayerPosition.Server_Unclaim();
            BatterManager.StopBatting(player.OwnerClientId);
        }

        public static void ApplyCurrentRoleForHalf(Player player)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (player == null) return;
            if (player.Team != PlayerTeam.Blue && player.Team != PlayerTeam.Red) return;

            // Still choosing a position: the game shows them that screen, not the field.
            BaseballPosition pos = GetPositionForPlayer(player);
            if (pos == BaseballPosition.None) return;

            PlayerRole desiredRole = GetRoleForPosition(pos, player.Team);
            if (player.Role == desiredRole) return;

            BaseballSpawnDiagnostics.Log($"ApplyCurrentRoleForHalf start id={player.OwnerClientId} name={player.Username} team={player.Team} baseball={pos} currentRole={player.Role} desiredRole={desiredRole} body={(player.PlayerBody != null ? player.PlayerBody.transform.position.ToString("F2") : "null")}");

            Vector3 spawnPos = player.PlayerBody != null
                ? player.PlayerBody.transform.position
                : SpawnPointManager.GetSpawnPositionForPlayer(player);
            Quaternion spawnRot = player.PlayerBody != null
                ? player.PlayerBody.transform.rotation
                : SpawnPointManager.GetSpawnRotation(spawnPos);

            PuckApiCompat.RespawnCharacter(player, spawnPos, spawnRot, desiredRole);
            BaseballSpawnDiagnostics.Log($"ApplyCurrentRoleForHalf done id={player.OwnerClientId} target={spawnPos} desiredRole={desiredRole}");
            Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: switched {player.Username} to {desiredRole} for {pos} on {player.Team}");
        }

        public static void RefreshAllPlayerRolesForCurrentHalf()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            try
            {
                foreach (var player in PuckPlayers.All)
                    ApplyCurrentRoleForHalf(player);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] PositionManager: role refresh error: {ex.Message}");
            }
        }

        // Puts a player who holds a baseball position on the field.
        public static void TransitionPlayerToPlay(Player player, PlayerTeam team, BaseballPosition pos)
        {
            try
            {
                MirrorPuckSlot(player, team, pos);
                BatterManager.AddToLineup(player);

                PlayerRole role = GetRoleForPosition(pos, team);
                if (player.Phase != PlayerPhase.Play)
                {
                    // The game mode spawns the character when the phase changes.
                    PuckApiCompat.SetPlayerGameState(player, PlayerPhase.Play, team, role);
                    return;
                }

                Vector3 spawnPos = SpawnPointManager.GetSpawnPositionForPlayer(player);
                PuckApiCompat.RespawnCharacter(player, spawnPos, SpawnPointManager.GetSpawnRotation(spawnPos), role);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] PositionManager: error transitioning to Play: {ex}");
            }
        }

        // ── Server: claims ──────────────────────────────────────────────────

        // Outfield positions, which the game has no slot for, are claimed with our own message.
        private static void OnClaimMessageReceived(ulong senderClientId, FastBufferReader reader)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            reader.ReadByte(out byte positionByte);
            var player = PuckPlayers.ByClientId(senderClientId);
            if (player != null) Server_RequestClaim(player, (BaseballPosition)positionByte);
        }

        public static void Server_RequestClaim(Player player, BaseballPosition requestedPos)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (SpawnPointManager.GetSlotIndex(requestedPos) < 0) return;
            if (player.Phase != PlayerPhase.PositionSelect && player.Phase != PlayerPhase.Play) return;

            PlayerTeam team = player.Team;
            if (team != PlayerTeam.Red && team != PlayerTeam.Blue) return;

            ulong clientId = player.OwnerClientId;
            var claims = teamClaims[team];

            // Exclusivity: one real player per position, but bots yield. If a
            // bot is on the requested position, evict it so the real player can
            // take over. A real-player conflict is rejected with a chat hint.
            if (claims.TryGetValue(requestedPos, out ulong ownerId) && ownerId != clientId)
            {
                if (!BotIdentity.IsFakeClientId(ownerId))
                {
                    var occupant = PuckPlayers.ByClientId(ownerId);
                    string occupantName = occupant?.Username ?? $"id:{ownerId}";
                    Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: {requestedPos} already claimed on {team} by {ownerId}, rejecting {clientId}");
                    GameChat.Tell(clientId, $"{requestedPos} is already taken by {occupantName}", GameChat.Red);
                    return;
                }

                // Human displacing a bot. Relocate rather than despawn, but only
                // into another HCBB-legal bot slot — the generic unclaimed search
                // would park the bot at catcher or an infield spot, which that
                // scheme leaves unmanned on purpose.
                Player botPlayer = PuckPlayers.ByClientId(ownerId);

                // Search before clearing the bot's claim: clearing first frees
                // requestedPos and the search would hand it straight back.
                // A bot on base or at bat isn't moved: its new character would run on from the dugout.
                bool isBusy = BaseRunnerTracker.IsLiveRunner(ownerId) || BatterManager.IsBatter(ownerId);
                BaseballPosition newBotPos = isBusy ? BaseballPosition.None : DebugCommandHandler.FindFirstUnclaimedBotPosition(team);

                if (newBotPos != BaseballPosition.None && botPlayer != null)
                {
                    ForceSetPosition(ownerId, team, newBotPos);
                    TransitionPlayerToPlay(botPlayer, team, newBotPos);
                    Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: displaced bot {ownerId} from {requestedPos} to {newBotPos} on {team}");
                }
                else
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: bot id:{ownerId} yields {requestedPos} on {team} to {player.Username} ({(isBusy ? "on base or at bat" : "no free bot slot")})");
                    // EvictBot calls ClearPlayerClaimAcrossTeams which removes the
                    // bot's entry from this same teamClaims dictionary, so the
                    // claims reference below sees the post-eviction state.
                    DebugCommandHandler.EvictBot(ownerId);
                }
            }

            // Straight from another position, without position select. That ends their turn at bat just the same.
            if (player.Phase == PlayerPhase.Play) Server_Release(player);
            BaseRunnerTracker.GiveUpBase(clientId);
            SpawnPointManager.ForgetSpotAtPitch(clientId);
            ForceSetPosition(clientId, team, requestedPos);
            Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: {player.Username} claimed {requestedPos} on {team}");
            TransitionPlayerToPlay(player, team, requestedPos);

            GameTips.Welcome(clientId);
            if (!BallManager.IsWarmupPhase() && team == InningManager.FieldingTeam) GameTips.Fielder(player);
        }

        // Claims the game's slot for this position, if it has one, and gives up any other. Our own for the
        // outfield follow the claims by themselves (SpawnPointManager.ShowOutfieldClaims).
        public static void MirrorPuckSlot(Player player, PlayerTeam team, BaseballPosition pos)
        {
            var slots = PuckApiCompat.GetPlayerPositions(team).Where(s => s.GetComponent<NetworkObject>() != null).ToList();
            var slot = slots.FirstOrDefault(s => SpawnPointManager.LabelToPosition(s.Name) == pos);
            var previous = slots.FirstOrDefault(s => s.ClaimedByPlayer == player);
            if (slot == previous) return;
            if (slot != null) slot.Server_Claim(player);
            if (previous != null) previous.Server_Unclaim();
        }

        // ── Networking ──────────────────────────────────────────────────────

        private static void ResendPositions()
        {
            foreach (var teamEntry in teamClaims)
                foreach (var claim in teamEntry.Value)
                    BroadcastPositionUpdate(claim.Value, teamEntry.Key, claim.Key);
        }

        private static void BroadcastPositionUpdate(ulong clientId, PlayerTeam team, BaseballPosition pos)
        {
            SpawnPointManager.ShowOutfieldClaims();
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
    }
}
#endif

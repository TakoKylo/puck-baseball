using System.Collections.Generic;
using System.Linq;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    internal static class PuckApiCompat
    {
        public static bool TryGetGamePhaseChange(
            Dictionary<string, object> message,
            out GamePhase oldPhase,
            out GamePhase newPhase)
        {
            oldPhase = GamePhase.None;
            newPhase = GamePhase.None;

            if (message == null) return false;

            if (message.TryGetValue("oldGamePhase", out var oldPhaseObj) &&
                message.TryGetValue("newGamePhase", out var newPhaseObj) &&
                oldPhaseObj is GamePhase legacyOldPhase &&
                newPhaseObj is GamePhase legacyNewPhase)
            {
                oldPhase = legacyOldPhase;
                newPhase = legacyNewPhase;
                return true;
            }

            if (!message.TryGetValue("oldGameState", out var oldStateObj) ||
                !message.TryGetValue("newGameState", out var newStateObj) ||
                !(oldStateObj is GameState oldState) ||
                !(newStateObj is GameState newState))
            {
                return false;
            }

            oldPhase = oldState.Phase;
            newPhase = newState.Phase;
            return oldPhase != newPhase;
        }

        public static bool TryGetPlayerTeamChange(
            Dictionary<string, object> message,
            out Player player,
            out PlayerTeam oldTeam,
            out PlayerTeam newTeam)
        {
            player = null;
            oldTeam = PlayerTeam.None;
            newTeam = PlayerTeam.None;

            if (message == null) return false;
            if (message.TryGetValue("player", out var playerObj))
                player = playerObj as Player;
            if (player == null) return false;

            if (message.TryGetValue("oldTeam", out var oldTeamObj) &&
                oldTeamObj is PlayerTeam legacyOldTeam)
            {
                oldTeam = legacyOldTeam;
                newTeam = player.Team;
                return oldTeam != newTeam;
            }

            if (!message.TryGetValue("oldGameState", out var oldStateObj) ||
                !message.TryGetValue("newGameState", out var newStateObj) ||
                !(oldStateObj is PlayerGameState oldState) ||
                !(newStateObj is PlayerGameState newState))
            {
                return false;
            }

            oldTeam = oldState.Team;
            newTeam = newState.Team;
            return oldTeam != newTeam;
        }

        public static void SetPlayerGameState(
            Player player,
            PlayerPhase? phase = null,
            PlayerTeam? team = null,
            PlayerRole? role = null)
        {
            player?.Server_SetGameState(phase, team, role, null);
        }

        public static void RespawnCharacter(Player player, Vector3 position, Quaternion rotation, PlayerRole role)
        {
            if (player == null) return;

            BaseballSpawnDiagnostics.Log($"RespawnCharacter start id={player.OwnerClientId} name={player.Username.Value} requested={position} role={role} currentRole={player.Role} phase={player.Phase} body={(player.PlayerBody != null ? player.PlayerBody.transform.position.ToString("F2") : "null")} stick={(player.Stick != null)}");

            if (IsCharacterPartiallySpawned(player))
            {
                BaseballSpawnDiagnostics.Log($"RespawnCharacter despawn-partial-before-state id={player.OwnerClientId}");
                player.Server_DespawnCharacter();
            }

            PlayerPhase? phase = player.Phase == PlayerPhase.Play ? (PlayerPhase?)null : PlayerPhase.Play;
            PlayerRole? roleChange = player.Role == role ? (PlayerRole?)null : role;
            if (phase.HasValue || roleChange.HasValue)
            {
                BaseballSpawnDiagnostics.Log($"RespawnCharacter set-state id={player.OwnerClientId} phase={phase?.ToString() ?? "unchanged"} role={roleChange?.ToString() ?? "unchanged"}");
                SetPlayerGameState(player, phase, null, roleChange);
            }

            if (phase.HasValue && IsCharacterFullySpawned(player))
            {
                if (player.PlayerBody != null && player.Stick != null)
                {
                    BaseballSpawnDiagnostics.Log($"RespawnCharacter state-spawned-teleport id={player.OwnerClientId} target={position}");
                    player.PlayerBody.Server_Teleport(position, rotation);
                }
                return;
            }

            if (IsCharacterPartiallySpawned(player))
            {
                BaseballSpawnDiagnostics.Log($"RespawnCharacter despawn-partial-before-manual-spawn id={player.OwnerClientId}");
                player.Server_DespawnCharacter();
            }

            BaseballSpawnDiagnostics.Log($"RespawnCharacter manual-spawn id={player.OwnerClientId} target={position} role={role}");
            player.Server_SpawnCharacter(position, rotation, role);
        }

        private static bool IsCharacterFullySpawned(Player player)
        {
            return player != null
                && player.PlayerCamera != null
                && player.PlayerBody != null
                && player.StickPositioner != null
                && player.Stick != null;
        }

        private static bool IsCharacterPartiallySpawned(Player player)
        {
            return player != null
                && (player.PlayerCamera != null
                    || player.PlayerBody != null
                    || player.StickPositioner != null
                    || player.Stick != null);
        }

        public static List<PlayerPosition> GetPlayerPositions(PlayerTeam team)
        {
            // Sort by a stable key. We rename PlayerPosition.Name in SpawnPointManager
            // so any sort that touches Name reshuffles the list across calls, causing
            // a player whose PlayerPositionReference pins a specific slot to end up at a
            // different slot's transform on the next respawn (Wii-style change-sides stack
            // at home plate). InstanceID is stable for the GameObject's lifetime.
            return Object.FindObjectsOfType<PlayerPosition>()
                .Where(position => position != null && position.Team == team && position.GetComponent<NetworkObject>() != null)
                .OrderBy(position => position.Role == PlayerRole.Goalie ? 0 : 1)
                .ThenBy(position => position.GetInstanceID())
                .ToList();
        }

        public static PlayerCustomizationState DefaultCustomization()
        {
            return new PlayerCustomizationState
            {
                FlagID = -1,
                HeadgearIDBlueAttacker = 513,
                HeadgearIDRedAttacker = 513,
                HeadgearIDBlueGoalie = 527,
                HeadgearIDRedGoalie = 527,
                MustacheID = -1,
                BeardID = -1,
                JerseyIDBlueAttacker = 2048,
                JerseyIDRedAttacker = 2048,
                JerseyIDBlueGoalie = 2048,
                JerseyIDRedGoalie = 2048,
                StickSkinIDBlueAttacker = 2621,
                StickSkinIDRedAttacker = 2621,
                StickSkinIDBlueGoalie = 2621,
                StickSkinIDRedGoalie = 2621,
                StickShaftTapeIDBlueAttacker = -1,
                StickShaftTapeIDRedAttacker = -1,
                StickShaftTapeIDBlueGoalie = -1,
                StickShaftTapeIDRedGoalie = -1,
                StickBladeTapeIDBlueAttacker = -1,
                StickBladeTapeIDRedAttacker = -1,
                StickBladeTapeIDBlueGoalie = -1,
                StickBladeTapeIDRedGoalie = -1,
            };
        }
    }
}

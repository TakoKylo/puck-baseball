using System.Collections.Generic;
using System.Linq;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    internal static class PuckApiCompat
    {
        public static bool TryGetGamePhaseChange(
            GameStateChanged message,
            out GamePhase oldPhase,
            out GamePhase newPhase)
        {
            oldPhase = message.OldGameState.Phase;
            newPhase = message.NewGameState.Phase;
            return oldPhase != newPhase;
        }

        public static bool TryGetPlayerTeamChange(
            PlayerGameStateChanged message,
            out Player player,
            out PlayerTeam oldTeam,
            out PlayerTeam newTeam)
        {
            player = message.Player;
            oldTeam = message.OldGameState.Team;
            newTeam = message.NewGameState.Team;
            return player != null && !player.IsReplay && oldTeam != newTeam;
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

            BaseballSpawnDiagnostics.Log($"RespawnCharacter start id={player.OwnerClientId} name={player.Username} requested={position} role={role} currentRole={player.Role} phase={player.Phase} body={(player.PlayerBody != null ? player.PlayerBody.transform.position.ToString("F2") : "null")} stick={(player.Stick != null)}");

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

        // To the game a character without a stick is none: it leaves it standing when the player goes back to
        // position select, or a bot goes. Runners and the bench have no stick.
        public static void DespawnCharacter(Player player)
        {
            if (IsCharacterPartiallySpawned(player)) player.Server_DespawnCharacter();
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
            // so any sort that touches Name reshuffles the list across calls. The
            // network id is also the same on the server and every client.
            return Object.FindObjectsByType<PlayerPosition>(FindObjectsSortMode.None)
                .Where(position => position != null && position.Team == team)
                .OrderBy(position => position.Role == PlayerRole.Goalie ? 0 : 1)
                .ThenBy(position => position.NetworkObjectId)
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

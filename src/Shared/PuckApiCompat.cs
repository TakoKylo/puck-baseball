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

            if (player.PlayerPosition != null || player.Phase == PlayerPhase.Play)
                SetPlayerGameState(player, PlayerPhase.Play, null, role);
            else
                SetPlayerGameState(player, null, null, role);

            if (player.IsCharacterSpawned)
                player.Server_DespawnCharacter();

            player.Server_SpawnCharacter(position, rotation, role);
        }

        public static List<PlayerPosition> GetPlayerPositions(PlayerTeam team)
        {
            return Object.FindObjectsOfType<PlayerPosition>()
                .Where(position => position != null && position.Team == team)
                .OrderBy(position => position.Role == PlayerRole.Goalie ? 0 : 1)
                .ThenBy(position => position.Name)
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

using System.Collections.Generic;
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

    // Position management is partitioned across two files:
    //   * Shared/PositionManager.cs       — public API, message names,
    //     client-side claim mirror, and the playerPosition dictionary that
    //     Shared-folder code reads via GetPositionForPlayer().
    //   * Server/PositionManager.Server.cs (#if !CLIENT_BUILD) — server-
    //     authoritative claim state, position-claim handler, role transitions,
    //     surrogate Puck-slot assignment, and the BroadcastPositionUpdate
    //     network emit.
    //
    // The two halves share state through the static `playerPosition` dict;
    // Shared/Client builds simply observe it as empty when the server-only
    // partial is excluded.
    public static partial class PositionManager
    {
        public const string MSG_CLAIM  = "baseball:ClaimPosition";
        public const string MSG_UPDATE = "baseball:PositionUpdate";

        private static bool initialized = false;

        // Authoritative client-id → BaseballPosition lookup. Written by the
        // server-side claim handler in PositionManager.Server.cs; read by both
        // Shared and Server code via GetPositionForPlayer. Stays empty in pure
        // Client builds (the server partial is excluded) and callers on that
        // side use TryGetClientPosition / ClientTeamClaims instead.
        internal static Dictionary<ulong, BaseballPosition> playerPosition
            = new Dictionary<ulong, BaseballPosition>();

        // Client-side mirror of every team's current claims, broadcast by the
        // server's BroadcastPositionUpdate and consumed by PositionSelectUI for
        // showing which circles are claimed.
        public static Dictionary<PlayerTeam, Dictionary<BaseballPosition, ulong>> ClientTeamClaims
            = new Dictionary<PlayerTeam, Dictionary<BaseballPosition, ulong>>
            {
                { PlayerTeam.Red,  new Dictionary<BaseballPosition, ulong>() },
                { PlayerTeam.Blue, new Dictionary<BaseballPosition, ulong>() },
            };

        // ── Partial method seams ────────────────────────────────────────────
        // Server partial implements the bodies; in Client builds they're elided
        // by the C# partial-method rules (private void, no out params).
        static partial void RegisterServerClaimHandler();
        static partial void HandlePlayerTeamChanged(System.Collections.Generic.Dictionary<string, object> message);
        static partial void HandlePlayerRemoved(System.Collections.Generic.Dictionary<string, object> message);

        // ── Lifecycle ───────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;

            EventManager.AddEventListener(
                "Event_Everyone_OnPlayerGameStateChanged", OnPlayerTeamChanged);
            EventManager.AddEventListener(
                "Event_Everyone_OnPlayerRemoved", OnPlayerRemoved);
            EventManager.AddEventListener(
                "Event_Everyone_OnLevelSpawned", OnLevelStarted);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] PositionManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnPlayerGameStateChanged", OnPlayerTeamChanged);
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnPlayerRemoved", OnPlayerRemoved);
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

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
            var messaging = NetworkManager.Singleton?.CustomMessagingManager;
            if (messaging == null) return;

            if (NetworkManager.Singleton.IsServer)
            {
                RegisterServerClaimHandler();
            }
            else
            {
                messaging.RegisterNamedMessageHandler(MSG_UPDATE, OnPositionUpdateReceived);
                Debug.Log($"[{Plugin.MOD_NAME}] PositionManager: registered client update handler");
            }
        }

        private static void OnPlayerTeamChanged(Dictionary<string, object> message)
        {
            HandlePlayerTeamChanged(message);
        }

        private static void OnPlayerRemoved(Dictionary<string, object> message)
        {
            HandlePlayerRemoved(message);
        }

        // ── Public read API (works on both sides) ───────────────────────────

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

        private static bool IsWarmupPhase()
        {
            var gm = NetworkBehaviourSingleton<GameManager>.Instance;
            return gm != null && gm.GameState.Value.Phase == GamePhase.Warmup;
        }

        // ── Client-side handler ────────────────────────────────────────────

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
            {
                playerPosition.Remove(playerId);
                return;
            }

            if (!ClientTeamClaims.ContainsKey(team)) return;

            ClientTeamClaims[team][pos] = playerId;
            playerPosition[playerId] = pos;
            Debug.Log($"[{Plugin.MOD_NAME}] PositionManager (client): player {playerId} claimed {pos} on {team}");
        }
    }
}

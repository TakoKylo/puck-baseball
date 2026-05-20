#if !SERVER_BUILD
using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.UIElements;

namespace PuckBaseball
{
    // Position claiming now uses Puck's native position-select UI (press P).
    // This class only handles claim messaging and scoreboard label overrides.
    public static class PositionSelectUI
    {
        private const string MSG_CLAIM = "baseball:ClaimPosition";

        public static void Initialize() { }
        public static void Shutdown() { }

        // Send a baseball position claim to the server.
        public static void ClaimPosition(BaseballPosition pos)
        {
            var messaging = NetworkManager.Singleton?.CustomMessagingManager;
            if (messaging == null)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] PositionSelectUI: cannot send claim, network not ready");
                return;
            }

            using var writer = new FastBufferWriter(1, Allocator.Temp);
            writer.WriteByte((byte)pos);
            messaging.SendNamedMessage(MSG_CLAIM, NetworkManager.ServerClientId, writer);
            Debug.Log($"[{Plugin.MOD_NAME}] PositionSelectUI: sent claim for {pos}");
        }
    }

    [HarmonyPatch]
    public static class PositionSelectPatches
    {
        // Intercept every position-circle click and keep our baseball claim system in sync.
        // Native positions (with NetworkObject) also let Puck handle the Puck slot claim.
        // Fake outfield slots (no NetworkObject) are handled entirely by our MSG_CLAIM.
        [HarmonyPatch(typeof(PlayerController), "Event_OnPositionSelectClickPosition")]
        [HarmonyPrefix]
        public static bool HandlePositionClick(Dictionary<string, object> message)
        {
            if (message == null) return true;
            var pp = message["playerPosition"] as PlayerPosition;
            if (pp == null) return true;

            var baseballPos = SpawnPointManager.LabelToPosition(pp.Name);
            if (baseballPos == BaseballPosition.None) return true;

            PositionSelectUI.ClaimPosition(baseballPos);

            // Native positions have a NetworkObject — let Puck claim the slot too.
            // Outfield slots have no NetworkObject — block Puck's handler (it would crash).
            return pp.GetComponent<NetworkObject>() != null;
        }

        [HarmonyPatch(typeof(UIScoreboard), nameof(UIScoreboard.StylePlayer))]
        [HarmonyPostfix]
        public static void OverrideScoreboardPosition(UIScoreboard __instance, Player player)
        {
            try
            {
                if (player == null) return;
                if (!PositionManager.TryGetClientPosition(player.OwnerClientId, player.Team, out var pos)) return;
                if (pos == BaseballPosition.None) return;

                var map = Traverse.Create(__instance)
                    .Field("playerVisualElementMap")
                    .GetValue<Dictionary<Player, VisualElement>>();
                if (map == null || !map.TryGetValue(player, out var visualElement) || visualElement == null)
                    return;

                Label label = visualElement.Q<Label>("PositionLabel");
                if (label != null)
                    label.text = SpawnPointManager.GetPositionLabel(pos);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] PositionSelectUI: scoreboard patch error: {ex.Message}");
            }
        }

        [HarmonyPatch(typeof(UIScoreboard), nameof(UIScoreboard.StyleServer))]
        [HarmonyPrefix]
        public static void IgnoreBotsInScoreboardPlayerCount(ref int playerCount)
        {
            try
            {
                var pm = PlayerManager.Instance;
                if (pm == null) return;

                int realPlayers = 0;
                foreach (var player in pm.GetPlayers(false))
                {
                    if (player == null || DebugCommandHandler.IsFakeClientId(player.OwnerClientId)) continue;
                    realPlayers++;
                }
                playerCount = realPlayers;
            }
            catch { }
        }
    }
}
#endif

#if !SERVER_BUILD
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Position claiming uses Puck's native position-select UI (press P).
    // This class only handles claim messaging for the outfield, which has no native slots.
    public static class PositionSelectUI
    {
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
            messaging.SendNamedMessage(PositionManager.MSG_CLAIM, NetworkManager.ServerClientId, writer);
            Debug.Log($"[{Plugin.MOD_NAME}] PositionSelectUI: sent claim for {pos}");
        }
    }

    [HarmonyPatch]
    public static class PositionSelectPatches
    {
        // A click on a native position reaches BaseballGameMode as the game's own request. The
        // outfield slots exist only on this client (SpawnPointManager), so the game can't send those.
        [HarmonyPatch(typeof(Player), "OnPositionClaimRequested")]
        [HarmonyPrefix]
        public static bool ClaimOutfieldPosition(Player __instance, PositionClaimRequested message)
        {
            var slot = message.PlayerPosition;
            if (slot == null || slot.GetComponent<NetworkObject>() != null) return true;
            if (__instance.IsLocalPlayer) PositionSelectUI.ClaimPosition(SpawnPointManager.LabelToPosition(slot.Name));
            return false;
        }

        [HarmonyPatch(typeof(UIScoreboard), "StyleServer")]
        [HarmonyPrefix]
        public static void IgnoreBotsInScoreboardPlayerCount(ref int playerCount)
        {
            int realPlayers = 0;
            foreach (var player in PuckPlayers.All)
                if (!BotIdentity.IsFakeClientId(player.OwnerClientId)) realPlayers++;
            playerCount = realPlayers;
        }
    }
}
#endif

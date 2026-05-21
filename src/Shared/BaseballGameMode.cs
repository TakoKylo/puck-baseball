using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    [HarmonyPatch]
    public static class BaseballGameModePatches
    {
        // Keep the Playing phase timer alive indefinitely.
        // Until outs are implemented, innings never end by time.
        // The 3 existing periods act as innings; use "Next Inning" in the debug menu to advance.
        [HarmonyPatch(typeof(GameManager), "Server_Tick")]
        [HarmonyPrefix]
        public static bool InfinitePlaying(GameManager __instance)
        {
            if (NetworkManager.Singleton?.IsServer != true) return true;

            var state = __instance.GameState.Value;
            if (state.Phase == GamePhase.Play && state.Tick <= 0)
            {
                __instance.Server_SetGameState(null, 9999, null, null, null, null);
                Debug.Log($"[{Plugin.MOD_NAME}] BaseballGameMode: inning timer reset (outs not yet implemented)");
                return false;
            }

            return true;
        }

        // Block hockey goal scoring — runs scored in baseball will be tracked separately.
        [HarmonyPatch(typeof(Goal), nameof(Goal.Server_OnPuckEnterGoal))]
        [HarmonyPrefix]
        public static bool BlockGoal()
        {
            if (NetworkManager.Singleton?.IsServer != true) return true;
            Debug.Log($"[{Plugin.MOD_NAME}] BaseballGameMode: hockey goal blocked");
            return false;
        }
    }
}

using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    [HarmonyPatch(typeof(UIMinimap), nameof(UIMinimap.Initialize))]
    public static class MinimapInitializeHidePatch
    {
        [HarmonyPostfix]
        public static void Postfix(UIMinimap __instance)
        {
            if (Application.isBatchMode) return;
            __instance.Hide(ignoreAlwaysVisible: true);
        }
    }

    [HarmonyPatch(typeof(UIMinimap), nameof(UIMinimap.Show))]
    public static class MinimapShowHidePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(UIMinimap __instance)
        {
            if (Application.isBatchMode) return false;
            __instance.Hide(ignoreAlwaysVisible: true);
            return false;
        }
    }
}

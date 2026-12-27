#if !SERVER_BUILD
using HarmonyLib;

namespace PuckBaseball
{
    // The minimap shows a hockey rink. The game asks this every frame, so it comes back by itself.
    [HarmonyPatch(typeof(UIMinimap), "ShouldBeVisible", MethodType.Getter)]
    public static class MinimapHidePatch
    {
        [HarmonyPostfix]
        public static void Postfix(ref bool __result) => __result = false;
    }
}
#endif

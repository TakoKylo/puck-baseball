using HarmonyLib;
using Unity.Netcode;

namespace PuckBaseball
{
    [HarmonyPatch(typeof(PlayerBodyV2), "FixedUpdate")]
    public static class BenchPlayerPosePatch
    {
        private static bool Prefix(PlayerBodyV2 __instance)
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                return true;

            var player = __instance?.Player;
            if (!BatterManager.IsBenchPlayer(player))
                return true;

            __instance.IsSliding.Value = true;
            __instance.IsExtendedLeft.Value = false;
            __instance.IsExtendedRight.Value = false;
            return false;
        }
    }
}

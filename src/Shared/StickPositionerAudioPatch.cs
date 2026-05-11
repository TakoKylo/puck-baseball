using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    [HarmonyPatch(typeof(StickPositioner), "UpdateAudio")]
    public static class StickPositionerAudioPatch
    {
        private static bool Prefix(StickPositioner __instance)
        {
            var player = __instance?.Player;
            if (player == null || !BatterManager.IsSticklessRunner(player.OwnerClientId))
                return true;

            var sources = __instance.GetComponentsInChildren<AudioSource>(true);
            for (int i = 0; i < sources.Length; i++)
            {
                if (sources[i] == null) continue;
                sources[i].Stop();
                sources[i].volume = 0f;
            }

            return false;
        }
    }
}

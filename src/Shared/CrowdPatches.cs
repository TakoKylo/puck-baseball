using System;
using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    public static class CrowdPatches
    {
        private static bool initialized = false;
        private static Harmony harmony;

        public static void Initialize()
        {
            if (initialized) return;

            try
            {
                harmony = new Harmony(Plugin.MOD_GUID + "_CrowdPatches");

                var spawnMethod = typeof(SpectatorManager).GetMethod(
                    "SpawnSpectators",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

                if (spawnMethod != null)
                {
                    var prefix = typeof(CrowdPatches).GetMethod(
                        "Prefix_SpawnSpectators",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    harmony.Patch(spawnMethod, new HarmonyMethod(prefix));
                    Debug.Log($"[{Plugin.MOD_NAME}] CrowdPatches: patched SpectatorManager.SpawnSpectators");
                }
                else
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] CrowdPatches: SpawnSpectators not found");
                }

                initialized = true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] CrowdPatches failed: {ex.Message}");
            }
        }

        public static void Shutdown()
        {
            if (!initialized) return;
            try { harmony?.UnpatchSelf(); } catch { }
            initialized = false;
        }

        private static bool Prefix_SpawnSpectators()
        {
            Debug.Log($"[{Plugin.MOD_NAME}] CrowdPatches: blocked SpawnSpectators");
            return false;
        }
    }
}

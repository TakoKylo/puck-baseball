using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    public static class CrowdPatches
    {
        private static bool initialized = false;
        private static Harmony harmony;
        private static int blockedSpectatorPositions;

        public static void Initialize()
        {
            if (initialized) return;

            try
            {
                harmony = new Harmony(Plugin.MOD_GUID + "_CrowdPatches");

                var spawnMethod = typeof(SpectatorManager).GetMethod(
                    "RegisterSpectatorPosition",
                    BindingFlags.Public | BindingFlags.Instance);

                if (spawnMethod != null)
                {
                    var prefix = typeof(CrowdPatches).GetMethod(
                        "Prefix_RegisterSpectatorPosition",
                        BindingFlags.NonPublic | BindingFlags.Static);
                    harmony.Patch(spawnMethod, new HarmonyMethod(prefix));
                    Debug.Log($"[{Plugin.MOD_NAME}] CrowdPatches: patched SpectatorManager.RegisterSpectatorPosition");
                }
                else
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] CrowdPatches: RegisterSpectatorPosition not found");
                }

                EventManager.AddEventListener("Event_OnSceneLoaded", Event_OnSceneLoaded);
                EventManager.AddEventListener("Event_Everyone_OnLevelSpawned", Event_Everyone_OnLevelSpawned);
                RemoveExistingSpectators();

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
            try
            {
                EventManager.RemoveEventListener("Event_OnSceneLoaded", Event_OnSceneLoaded);
                EventManager.RemoveEventListener("Event_Everyone_OnLevelSpawned", Event_Everyone_OnLevelSpawned);
            }
            catch { }
            initialized = false;
        }

        private static bool Prefix_RegisterSpectatorPosition(SpectatorPosition position)
        {
            blockedSpectatorPositions++;
            if (blockedSpectatorPositions == 1)
                Debug.Log($"[{Plugin.MOD_NAME}] CrowdPatches: blocking spectator positions");
            return false;
        }

        private static void Event_OnSceneLoaded(Dictionary<string, object> _)
        {
            RemoveExistingSpectators();
        }

        private static void Event_Everyone_OnLevelSpawned(Dictionary<string, object> _)
        {
            RemoveExistingSpectators();
        }

        private static void RemoveExistingSpectators()
        {
            blockedSpectatorPositions = 0;
            int removed = 0;
            foreach (var spectator in UnityEngine.Object.FindObjectsByType<Spectator>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (spectator == null) continue;
                UnityEngine.Object.Destroy(spectator.gameObject);
                removed++;
            }

            var manager = SpectatorManager.Instance;
            if (manager != null)
            {
                try
                {
                    Traverse.Create(manager)
                        .Field("spectatorPositionSpectatorMap")
                        .SetValue(new Dictionary<SpectatorPosition, Spectator>());
                }
                catch { }
            }

            if (removed > 0)
                Debug.Log($"[{Plugin.MOD_NAME}] CrowdPatches: removed {removed} existing spectators");
        }
    }
}

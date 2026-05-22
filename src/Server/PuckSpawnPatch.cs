#if !CLIENT_BUILD
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    // Block the game's default phase-based puck spawning.
    // Baseball uses a single ball managed by BallManager instead.
    [HarmonyPatch]
    public static class PuckSpawnPatch
    {
        [HarmonyPatch(typeof(PuckManager), "Server_SpawnPucksForPhase")]
        [HarmonyPrefix]
        public static bool BlockDefaultPuckSpawn(GamePhase phase)
        {
            Debug.Log($"[{Plugin.MOD_NAME}] PuckSpawnPatch: blocked default puck spawn for phase {phase}");
            return false;
        }
    }
}
#endif

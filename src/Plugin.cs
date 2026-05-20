using System;
using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    public class Plugin : IPuckPlugin
    {
        public static string MOD_NAME = "puck-baseball";
        public static string MOD_GUID = "com.puck.puck-baseball";

        private StadiumReplacer stadiumReplacer;
        private static Harmony harmony;

        public bool OnEnable()
        {
            Debug.Log($"[{MOD_NAME}] Enabling...");

            try
            {
                harmony = new Harmony(MOD_GUID);
                harmony.PatchAll();
                ToasterPerformanceCompat.Initialize(harmony);

                // Chunked network sync — keeps vanilla 655f (1.5mm) precision
                // while extending range past the baseball field's ~61m corner.
                // Replaces the previous range-for-precision NetworkBoundsPatches.
                NetworkBoundsPatch.EnableChunkedPrecision();

                Debug.Log($"[{MOD_NAME}] Harmony patches applied.");

                var patched = harmony.GetPatchedMethods();
                int count = 0;
                foreach (var method in patched)
                {
                    count++;
                    Debug.Log($"[{MOD_NAME}] Patched: {method.DeclaringType?.Name}.{method.Name}");
                }
                Debug.Log($"[{MOD_NAME}] Total patches applied: {count}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{MOD_NAME}] CRITICAL: Failed to apply Harmony patches: {ex}");
            }

            stadiumReplacer = new StadiumReplacer();
            stadiumReplacer.Enable();

            BaseballAudioManager.Initialize(StadiumReplacer.GetModDirectory());
            CrowdPatches.Initialize();
            PositionManager.Initialize();
            SpawnPointManager.Initialize();
            InningManager.Initialize();
            GameStateManager.Initialize();
            BallManager.Initialize();
            AtBatManager.Initialize();
            BatterManager.Initialize();
            SwingDetector.Initialize();
            BaseRunnerTracker.Initialize();
            DiveManager.Initialize();
            BotAIManager.Initialize();
            BaseballResultSplash.Initialize();
            BaseballDiagnostics.Initialize();
            PitchRecorder.Initialize();

            DebugCommandHandler.Initialize();

#if !SERVER_BUILD
            ResultSplashUI.Initialize();
            ScoreCountUI.Initialize();
            PositionSelectUI.Initialize();
            DebugMenu.Initialize();
#endif

            Debug.Log($"[{MOD_NAME}] Enabled.");
            return true;
        }

        public bool OnDisable()
        {
#if !SERVER_BUILD
            DebugMenu.Shutdown();
            PositionSelectUI.Shutdown();
            ScoreCountUI.Shutdown();
            ResultSplashUI.Shutdown();
#endif
            PitchRecorder.Shutdown();
            BaseballDiagnostics.Shutdown();
            BaseballResultSplash.Shutdown();
            BotAIManager.Shutdown();
            DiveManager.Shutdown();
            BaseRunnerTracker.Shutdown();
            SwingDetector.Shutdown();
            BatterManager.Shutdown();
            AtBatManager.Shutdown();
            BallManager.Shutdown();
            GameStateManager.Shutdown();
            InningManager.Shutdown();
            DebugCommandHandler.Shutdown();
            SpawnPointManager.Shutdown();
            CrowdPatches.Shutdown();
            PositionManager.Shutdown();
            BaseballAudioManager.Shutdown();

            stadiumReplacer?.Disable();
            stadiumReplacer = null;

            try
            {
                NetworkBoundsPatch.Disable();
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{MOD_NAME}] NetworkBoundsPatch.Disable error: {ex.Message}");
            }

            try
            {
                harmony?.UnpatchSelf();
                Debug.Log($"[{MOD_NAME}] Harmony patches removed.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{MOD_NAME}] Failed to remove Harmony patches: {ex.Message}");
            }

            Debug.Log($"[{MOD_NAME}] Disabled.");
            return true;
        }
    }
}

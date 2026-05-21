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

            // Shared managers (state, data, broadcasts with client receivers)
            BaseballAudioManager.Initialize(StadiumReplacer.GetModDirectory());
            CrowdPatches.Initialize();
            PositionManager.Initialize();
            SpawnPointManager.Initialize();
            InningManager.Initialize();
            GameStateManager.Initialize();
            AtBatManager.Initialize();
            BatterManager.Initialize();
            BaseballResultSplash.Initialize();

#if !CLIENT_BUILD
            // Server-only managers (excluded from Client deploy)
            BallManager.Initialize();
            SwingDetector.Initialize();
            BaseRunnerTracker.Initialize();
            PitchRecorder.Initialize();
            BotAIManager.Initialize();
            BaseballDiagnostics.Initialize();
            DiveServer.Initialize();
            DebugCommandHandler.Initialize();
#endif

#if !SERVER_BUILD
            // Client-only UI (excluded from Server deploy)
            ResultSplashUI.Initialize();
            ScoreCountUI.Initialize();
            PositionSelectUI.Initialize();
            PitchClockUI.Initialize();
            DiveInput.Initialize();
            DebugMenu.Initialize();
#endif

            Debug.Log($"[{MOD_NAME}] Enabled.");
            return true;
        }

        public bool OnDisable()
        {
#if !SERVER_BUILD
            DebugMenu.Shutdown();
            DiveInput.Shutdown();
            PitchClockUI.Shutdown();
            PositionSelectUI.Shutdown();
            ScoreCountUI.Shutdown();
            ResultSplashUI.Shutdown();
#endif
#if !CLIENT_BUILD
            DebugCommandHandler.Shutdown();
            DiveServer.Shutdown();
            BaseballDiagnostics.Shutdown();
            BotAIManager.Shutdown();
            PitchRecorder.Shutdown();
            BaseRunnerTracker.Shutdown();
            SwingDetector.Shutdown();
            BallManager.Shutdown();
#endif
            BaseballResultSplash.Shutdown();
            BatterManager.Shutdown();
            AtBatManager.Shutdown();
            GameStateManager.Shutdown();
            InningManager.Shutdown();
            SpawnPointManager.Shutdown();
            CrowdPatches.Shutdown();
            PositionManager.Shutdown();
            BaseballAudioManager.Shutdown();

            stadiumReplacer?.Disable();
            stadiumReplacer = null;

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

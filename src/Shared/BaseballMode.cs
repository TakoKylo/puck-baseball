using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Turns baseball on and off inside a running session.
    //
    // The server starts it when its game mode becomes baseball (BaseballGameMode); clients follow the
    // server (ModeSync). While it is off nothing of the mod touches the game: every Harmony patch in
    // this assembly belongs to the mode, and every manager puts back what it changed in its Shutdown.
    internal static class BaseballMode
    {
        private sealed class Part
        {
            public readonly string Name;
            public readonly Action Start;
            public readonly Action Stop;

            public Part(string name, Action start, Action stop)
            {
                Name = name;
                Start = start;
                Stop = stop;
            }
        }

        private static readonly Harmony harmony = new Harmony(Plugin.MOD_GUID + ".mode");
        private static StadiumReplacer stadiumReplacer;

        // Started top to bottom, stopped bottom to top.
        private static readonly Part[] Parts =
        {
            new Part("Harmony patches", ApplyPatches, () => harmony.UnpatchSelf()),
            new Part("StadiumReplacer", StartStadium, StopStadium),

            // Shared managers (state, data, broadcasts with client receivers)
            new Part("BaseballAudioManager", () => BaseballAudioManager.Initialize(StadiumReplacer.GetModDirectory()), BaseballAudioManager.Shutdown),
            new Part("CrowdPatches", CrowdPatches.Initialize, CrowdPatches.Shutdown),
            new Part("PositionManager", PositionManager.Initialize, PositionManager.Shutdown),
            new Part("SpawnPointManager", SpawnPointManager.Initialize, SpawnPointManager.Shutdown),
            new Part("InningManager", InningManager.Initialize, InningManager.Shutdown),
            new Part("GameStateManager", GameStateManager.Initialize, GameStateManager.Shutdown),
            new Part("AtBatManager", AtBatManager.Initialize, AtBatManager.Shutdown),
            new Part("BatterManager", BatterManager.Initialize, BatterManager.Shutdown),
            new Part("BaseballResultSplash", BaseballResultSplash.Initialize, BaseballResultSplash.Shutdown),

#if !CLIENT_BUILD
            // Server-only managers (excluded from Client deploy)
            new Part("BallManager", BallManager.Initialize, BallManager.Shutdown),
            new Part("SwingDetector", SwingDetector.Initialize, SwingDetector.Shutdown),
            new Part("BaseRunnerTracker", BaseRunnerTracker.Initialize, BaseRunnerTracker.Shutdown),
            new Part("PitchRecorder", PitchRecorder.Initialize, PitchRecorder.Shutdown),
            new Part("PitchingServer", PitchingServer.Initialize, PitchingServer.Shutdown),
            new Part("BattingServer", BattingServer.Initialize, BattingServer.Shutdown),
            new Part("RunnerGuard", RunnerGuard.Initialize, RunnerGuard.Shutdown),
            new Part("BotAIManager", BotAIManager.Initialize, BotAIManager.Shutdown),
            new Part("SceneServer", SceneServer.Initialize, SceneServer.Shutdown),
            new Part("BaseballDiagnostics", BaseballDiagnostics.Initialize, BaseballDiagnostics.Shutdown),
            new Part("DebugCommandHandler", DebugCommandHandler.Initialize, DebugCommandHandler.Shutdown),
#endif

#if !SERVER_BUILD
            // Client-only UI (excluded from Server deploy)
            new Part("ResultSplashUI", ResultSplashUI.Initialize, ResultSplashUI.Shutdown),
            new Part("ScoreCountUI", ScoreCountUI.Initialize, ScoreCountUI.Shutdown),
            new Part("BallView", BallView.Initialize, BallView.Shutdown),
            new Part("BatView", BatView.Initialize, BatView.Shutdown),
            new Part("PitchView", PitchView.Initialize, PitchView.Shutdown),
            new Part("PitchInput", PitchInput.Initialize, PitchInput.Shutdown),
            new Part("WindupView", WindupView.Initialize, WindupView.Shutdown),
            new Part("BattingView", BattingView.Initialize, BattingView.Shutdown),
            new Part("PositionSelectUI", PositionSelectUI.Initialize, PositionSelectUI.Shutdown),
            new Part("ScoreBarUI", ScoreBarUI.Initialize, ScoreBarUI.Shutdown),
            new Part("MatchupUI", MatchupUI.Initialize, MatchupUI.Shutdown),
            new Part("NewsUI", NewsUI.Initialize, NewsUI.Shutdown),
            new Part("CardUI", CardUI.Initialize, CardUI.Shutdown),
            new Part("SceneView", SceneView.Initialize, SceneView.Shutdown),
            new Part("BenchView", BenchView.Initialize, BenchView.Shutdown),
            new Part("DebugMenu", DebugMenu.Initialize, DebugMenu.Shutdown),
#endif
        };

        public static bool Active { get; private set; }

        public static void Start()
        {
            if (Active) return;
            Active = true;
            Debug.Log($"[{Plugin.MOD_NAME}] Starting baseball...");

            foreach (var part in Parts) Guard("start", part.Name, part.Start);

            // The level is normally there already; if it isn't, its own event reaches us later.
            var level = FindSpawnedLevel();
            if (level != null) ModeEvents.Replay(new LevelSpawned(level));

            Debug.Log($"[{Plugin.MOD_NAME}] Baseball is on.");
        }

        public static void Stop()
        {
            if (!Active) return;
            Debug.Log($"[{Plugin.MOD_NAME}] Stopping baseball...");

            for (int i = Parts.Length - 1; i >= 0; i--) Guard("stop", Parts[i].Name, Parts[i].Stop);
            Active = false;

            Debug.Log($"[{Plugin.MOD_NAME}] Baseball is off.");
        }

        // Takes an object of one of the parts away, and at once. Destroy lets it run on until the end of the frame: after
        // baseball is over, or next to the new one if baseball starts again right then.
        public static void Discard(GameObject thing) => UnityEngine.Object.DestroyImmediate(thing);

        private static Level FindSpawnedLevel()
        {
            foreach (var level in UnityEngine.Object.FindObjectsByType<Level>(FindObjectsSortMode.None))
                if (level != null && level.IsSpawned) return level;
            return null;
        }

        // One part failing must not keep the others from starting, or worse, from stopping.
        private static void Guard(string what, string name, Action action)
        {
            try { action(); }
            catch (Exception ex) { Debug.LogError($"[{Plugin.MOD_NAME}] BaseballMode: {name} failed to {what}: {ex}"); }
        }

        private static void ApplyPatches()
        {
            int count = 0;
            foreach (var type in AccessTools.GetTypesFromAssembly(typeof(BaseballMode).Assembly))
            {
                // A game update breaking one patch class should not take the rest with it.
                try { count += harmony.CreateClassProcessor(type).Patch()?.Count ?? 0; }
                catch (Exception ex) { Debug.LogError($"[{Plugin.MOD_NAME}] BaseballMode: patch class {type.Name} failed: {ex}"); }
            }
            Debug.Log($"[{Plugin.MOD_NAME}] BaseballMode: {count} methods patched");
        }

        private static void StartStadium()
        {
            stadiumReplacer = new StadiumReplacer();
            stadiumReplacer.Enable();
        }

        private static void StopStadium()
        {
            stadiumReplacer?.Disable();
            stadiumReplacer = null;
        }
    }
}

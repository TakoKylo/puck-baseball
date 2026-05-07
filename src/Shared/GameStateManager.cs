using UnityEngine;

namespace PuckBaseball
{
    public enum BaseballState { PrePitch, Pitching, InPlay, PlayDead }

    public static class GameStateManager
    {
        public static BaseballState CurrentState { get; private set; } = BaseballState.PrePitch;

        private static bool initialized = false;

        public static void Initialize()
        {
            if (initialized) return;
            CurrentState = BaseballState.PrePitch;
            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] GameStateManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;
            CurrentState = BaseballState.PrePitch;
            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] GameStateManager shutdown");
        }

        public static void TransitionTo(BaseballState next)
        {
            if (CurrentState == next) return;
            Debug.Log($"[{Plugin.MOD_NAME}] GameState: {CurrentState} → {next}");
            CurrentState = next;
        }
    }
}

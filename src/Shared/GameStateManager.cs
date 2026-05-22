using System;
using UnityEngine;

namespace PuckBaseball
{
    public enum BaseballState { PrePitch, Pitching, InPlay, PlayDead }

    public static class GameStateManager
    {
        public static BaseballState CurrentState { get; private set; } = BaseballState.PrePitch;

        // Fires on a real transition (prev, next). Subscribers should be cheap;
        // PrePitch in particular fires after every strike/ball/foul.
        public static event Action<BaseballState, BaseballState> OnStateChanged;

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
            OnStateChanged = null;
            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] GameStateManager shutdown");
        }

        public static void TransitionTo(BaseballState next)
        {
            if (CurrentState == next) return;
            var prev = CurrentState;
            Debug.Log($"[{Plugin.MOD_NAME}] GameState: {prev} → {next}");
            CurrentState = next;
            try { OnStateChanged?.Invoke(prev, next); }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] GameStateManager: OnStateChanged subscriber threw: {ex.Message}");
            }
        }
    }
}

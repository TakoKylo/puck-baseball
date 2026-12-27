using System;
using System.Collections.Generic;

namespace PuckBaseball
{
    // The managers' game events. Baseball starts and stops while a level is already loaded, so
    // "level spawned" and "level despawned" have usually been and gone by then: BaseballMode replays
    // them to our own handlers here, without telling the rest of the game.
    internal static class ModeEvents
    {
        private static readonly List<Delegate> listeners = new List<Delegate>();

        public static void Subscribe<T>(Action<T> listener)
        {
            EventManager.Subscribe(listener);
            listeners.Add(listener);
        }

        public static void Unsubscribe<T>(Action<T> listener)
        {
            EventManager.Unsubscribe(listener);
            listeners.Remove(listener);
        }

        // Runs our listeners for this event in the order they subscribed.
        public static void Replay<T>(T message)
        {
            foreach (var listener in listeners.ToArray())
            {
                if (!(listener is Action<T> action)) continue;
                try { action(message); }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogError($"[{Plugin.MOD_NAME}] {typeof(T).Name} handler {action.Method.DeclaringType?.Name}.{action.Method.Name} failed: {ex}");
                }
            }
        }
    }
}

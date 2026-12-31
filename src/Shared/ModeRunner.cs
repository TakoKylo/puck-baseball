using System;
using System.Collections.Generic;
using UnityEngine;

namespace PuckBaseball
{
    // The one object that lives as long as the mod does, in and out of baseball.
    internal sealed class ModeRunner : MonoBehaviour
    {
        private static ModeRunner instance;
        private readonly List<Action> queued = new List<Action>();

        public static event Action Ticked;

        public static void Create()
        {
            if (instance != null) return;
            var go = new GameObject("BaseballModeRunner") { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(go);
            instance = go.AddComponent<ModeRunner>();
        }

        public static void Remove()
        {
            Ticked = null;
            if (instance != null) BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        public static void NextFrame(Action action)
        {
            if (instance != null) instance.queued.Add(action);
        }

        private void Update()
        {
            if (queued.Count > 0)
            {
                // An action may queue another, for the frame after this one.
                var now = queued.ToArray();
                queued.Clear();
                foreach (var action in now) Guard(action);
            }
            if (Ticked == null) return;
            foreach (Action tick in Ticked.GetInvocationList()) Guard(tick);
        }

        private static void Guard(Action action)
        {
            try { action(); }
            catch (Exception ex) { Debug.LogError($"[{Plugin.MOD_NAME}] ModeRunner: {ex}"); }
        }
    }
}

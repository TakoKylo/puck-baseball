using System.Collections.Generic;
using UnityEngine;

namespace PuckBaseball
{
    // Empties the hockey arena's seats while baseball is on. The game puts a spectator on every
    // CrowdPosition it hears about, and takes it away again when it hears the position is gone.
    public static class CrowdPatches
    {
        private static readonly HashSet<CrowdPosition> emptied = new HashSet<CrowdPosition>();
        private static bool initialized = false;
        private static bool restoring = false;

        public static void Initialize()
        {
            if (initialized) return;
            initialized = true;

            ModeEvents.Subscribe<CrowdPositionSpawned>(OnCrowdPositionSpawned);
            foreach (var position in Object.FindObjectsByType<CrowdPosition>(FindObjectsSortMode.None))
                Empty(position);
            Debug.Log($"[{Plugin.MOD_NAME}] CrowdPatches: {emptied.Count} seats emptied");
        }

        public static void Shutdown()
        {
            if (!initialized) return;
            ModeEvents.Unsubscribe<CrowdPositionSpawned>(OnCrowdPositionSpawned);

            restoring = true;
            foreach (var position in emptied)
                if (position != null) EventManager.Trigger(new CrowdPositionSpawned(position));
            restoring = false;

            emptied.Clear();
            initialized = false;
        }

        private static void OnCrowdPositionSpawned(CrowdPositionSpawned message)
        {
            if (!restoring) Empty(message.CrowdPosition);
        }

        private static void Empty(CrowdPosition position)
        {
            if (!emptied.Add(position)) return;
            EventManager.Trigger(new CrowdPositionDespawned(position));
        }
    }
}

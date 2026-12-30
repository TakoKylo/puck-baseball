using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    // Keeps the hockey arena's seats empty while baseball is on: they are in the middle of the field.
    //
    // The game puts a spectator on a CrowdPosition when the position spawns. ToasterReskinLoader does it
    // too, without the game's event, each time it applies its profile. That is also a few frames after a
    // map has loaded, so often after baseball has started. That's why nobody may sit down at all.
    public static class CrowdPatches
    {
        private static bool seatsClosed = false;

        public static void Initialize()
        {
            if (seatsClosed) return;
            seatsClosed = true;

            var seats = Object.FindObjectsByType<CrowdPosition>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var seat in seats) EventManager.Trigger(new CrowdPositionDespawned(seat));
            Debug.Log($"[{Plugin.MOD_NAME}] CrowdPatches: {seats.Length} seats emptied");
        }

        public static void Shutdown()
        {
            if (!seatsClosed) return;
            seatsClosed = false;

            foreach (var seat in Object.FindObjectsByType<CrowdPosition>(FindObjectsSortMode.None))
                EventManager.Trigger(new CrowdPositionSpawned(seat));
        }

        [HarmonyPatch(typeof(CrowdManager), "RegisterCrowdPosition")]
        private static class SeatsStayEmptyPatch
        {
            [HarmonyPrefix]
            private static bool Prefix() => !seatsClosed;
        }
    }
}

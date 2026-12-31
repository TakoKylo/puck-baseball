using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnitySceneManager = UnityEngine.SceneManagement.SceneManager;

namespace PuckBaseball
{
    // The names and places the game's own positions have in hockey, to give back after baseball.
    //
    // They are read off the arena the moment it is loaded, in every mode. Right after that the netcode puts each of
    // them where the server has it at that time. Somebody who joins during baseball would take baseball's places for
    // hockey's then, and the position picker would stay wrong in every mode after.
    internal static class HockeyPlaces
    {
        private static readonly Dictionary<PlayerPosition, (string Name, Vector3 Place)> places
            = new Dictionary<PlayerPosition, (string Name, Vector3 Place)>();

        public static void Initialize() => UnitySceneManager.sceneLoaded += OnSceneLoaded;

        public static void Shutdown()
        {
            UnitySceneManager.sceneLoaded -= OnSceneLoaded;
            places.Clear();
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode _)
        {
            // Those of an arena that is gone. This one may only be an addition to it.
            foreach (var slot in places.Keys.Where(slot => slot == null).ToList()) places.Remove(slot);
            foreach (var root in scene.GetRootGameObjects())
                foreach (var slot in root.GetComponentsInChildren<PlayerPosition>(true)) Remember(slot);
        }

        // Before baseball changes one. It is known already, unless the mod was switched on after the arena was loaded.
        public static void Remember(PlayerPosition slot)
        {
            // In the level's own measure: CompetitiveAdjustments can make all of it larger or smaller.
            if (!places.ContainsKey(slot)) places[slot] = (slot.Name, slot.transform.localPosition);
        }

        public static void Restore()
        {
            foreach (var slot in places)
            {
                if (slot.Key == null) continue;
                slot.Key.Name = slot.Value.Name;
                slot.Key.transform.localPosition = slot.Value.Place;
            }
        }
    }
}

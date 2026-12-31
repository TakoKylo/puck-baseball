using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    [HarmonyPatch(typeof(PlayerBody), "OnNetworkPostSpawn")]
    internal static class PlayerCharacterCleanup
    {
        private static void Postfix(PlayerBody __instance)
        {
            try
            {
                CleanupDuplicatesForSpawn(__instance);
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] PlayerBodyDuplicateCleanup: failed: {ex.Message}");
            }
        }

        public static void CleanupAllDuplicates()
        {
            PlayerBody[] bodies = Object.FindObjectsByType<PlayerBody>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (PlayerBody body in bodies)
            {
                if (body == null) continue;
                CleanupDuplicatesForSpawn(body);
            }
        }

        private static void CleanupDuplicatesForSpawn(PlayerBody currentSpawn)
        {
            Player player = currentSpawn?.Player;
            if (player == null) return;

            PlayerBody current = player.PlayerBody != null ? player.PlayerBody : currentSpawn;
            PlayerBody[] bodies = Object.FindObjectsByType<PlayerBody>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            int duplicates = 0;

            foreach (PlayerBody body in bodies)
            {
                if (body == null || body == current) continue;
                if (!BelongsToSamePlayer(body, player)) continue;

                duplicates++;
                RemoveDuplicateBody(player, body);
            }

            if (duplicates > 0)
            {
                Debug.LogWarning(
                    $"[{Plugin.MOD_NAME}] PlayerBodyDuplicateCleanup: removed {duplicates} duplicate body/bodies for {player.Username} ({player.OwnerClientId})");
            }
        }

        private static bool BelongsToSamePlayer(PlayerBody body, Player player)
        {
            if (body == null || player == null) return false;
            if (body.Player == player) return true;

            NetworkObject networkObject = body.NetworkObject;
            return networkObject != null && networkObject.OwnerClientId == player.OwnerClientId;
        }

        private static void RemoveDuplicateBody(Player player, PlayerBody body)
        {
            NetworkObject networkObject = body.NetworkObject;
            if (NetworkManager.Singleton != null
                && NetworkManager.Singleton.IsServer
                && networkObject != null
                && networkObject.IsSpawned)
            {
                // The camera and the stick positioner on it are objects of their own, and would stay. A client
                // shows the player's oldest camera, and looks around faster with every one too many.
                foreach (NetworkObject part in networkObject.GetComponentsInChildren<NetworkObject>(true))
                    if (part != networkObject && part.IsSpawned) part.Despawn(true);
                networkObject.Despawn(true);
                return;
            }

            DisableLocalBody(body);
        }

        private static void DisableLocalBody(PlayerBody body)
        {
            Rigidbody rb = body.Rigidbody;
            if (rb != null)
            {
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
                rb.isKinematic = true;
            }

            foreach (Renderer renderer in body.GetComponentsInChildren<Renderer>(true))
                if (renderer != null)
                    renderer.enabled = false;

            DisappearedCharacters.TakeCollidersAway(body);

            body.transform.position = new Vector3(0f, -500f, 0f);
        }
    }

    // The game takes an old character away at the end of the frame, and there can be a step of the physics before
    // that. Whoever takes over a bot's position appears right inside it. The push made some of them spin, and body
    // and stick made that worse and worse, until they were kilometres away and even the ball had no place any more.
    [HarmonyPatch]
    internal static class DisappearedCharacters
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(PlayerBody), nameof(PlayerBody.OnNetworkDespawn));
            yield return AccessTools.Method(typeof(Stick), nameof(Stick.OnNetworkDespawn));
        }

        private static void Postfix(NetworkBehaviour __instance) => TakeCollidersAway(__instance);

        public static void TakeCollidersAway(Component part)
        {
            foreach (Collider collider in part.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
        }
    }
}

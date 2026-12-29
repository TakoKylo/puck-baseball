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

            foreach (Collider collider in body.GetComponentsInChildren<Collider>(true))
                if (collider != null)
                    collider.enabled = false;

            body.transform.position = new Vector3(0f, -500f, 0f);
        }
    }
}

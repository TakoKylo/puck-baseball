using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    [HarmonyPatch(typeof(PlayerBody), "FixedUpdate")]
    public static class BenchPlayerPosePatch
    {
        private static bool Prefix(PlayerBody __instance)
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                return true;

            var player = __instance?.Player;
            if (!BatterManager.IsBenchPlayer(player))
                return true;

            if (__instance.Rigidbody != null)
            {
                __instance.Rigidbody.linearVelocity = Vector3.zero;
                __instance.Rigidbody.angularVelocity = Vector3.zero;
            }

            __instance.IsSliding.Value = false;
            __instance.IsExtendedLeft.Value = false;
            __instance.IsExtendedRight.Value = false;

            if (player.PlayerInput != null)
            {
                player.PlayerInput.MoveInput.ServerValue = Vector2.zero;
                player.PlayerInput.SprintInput.ServerValue = false;
                player.PlayerInput.StopInput.ServerValue = false;
                player.PlayerInput.SlideInput.ServerValue = false;
                player.PlayerInput.LateralLeftInput.ServerValue = false;
                player.PlayerInput.LateralRightInput.ServerValue = false;
            }

            foreach (var audio in __instance.GetComponentsInChildren<SynchronizedAudio>(true))
                audio?.Server_SetVolume(0f);

            return false;
        }
    }
}

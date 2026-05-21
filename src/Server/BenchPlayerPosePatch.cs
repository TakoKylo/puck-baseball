#if !CLIENT_BUILD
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

            // Keep bench players standing upright — a teleport that happened mid-slip
            // or mid-fall would leave HasFallen=true and KeepUpright.Balance≈0, so
            // the body lies face-down on the bench until the recovery tween finishes.
            BatterManager.ResetUprightPose(__instance);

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
#endif

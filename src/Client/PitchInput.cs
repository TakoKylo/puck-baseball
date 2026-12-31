#if !SERVER_BUILD
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

namespace PuckBaseball
{
    // The pitcher's scroll wheel goes through the pitches. The throw itself is a swing of the stick, which the
    // server sees anyway (Server/PitchingServer.cs). On a server from before that, left click throws: held to
    // wind up, and let go.
    public sealed class PitchInput : MonoBehaviour
    {
        private const float SCROLL_PAUSE = 0.09f; // seconds; a flick of the wheel is one step

        private static PitchInput instance;

        private Grip grip;
        private bool told; // the server knows that this client pitches by hand
        private float scrolledAt;

        public static int Chosen { get; private set; } // of Pitching.Sorts; kept from game to game
        public static bool IsWindingUp => instance != null && instance.grip == Grip.Held;
        public static bool HoldsButton => PitchView.HaveBall && !PitchView.BySwing; // left click is for the throw

        public static void Initialize()
        {
            if (instance != null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
            var go = new GameObject("BaseballPitchInput");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<PitchInput>();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        private void Update()
        {
            if (!PitchView.Heard) return; // a server without pitching by hand

            Mouse mouse = Mouse.current;
            bool mine = PitchView.HaveBall;
            bool blocked = mouse == null || !Application.isFocused || GlobalStateManager.UIState.IsGameMouseInputBlocked;

            Grip now = grip;
            if (grip == Grip.Held) now = !mine || blocked ? Grip.Dropped : mouse.leftButton.isPressed ? Grip.Held : Grip.Released;
            else if (HoldsButton && !blocked && mouse.leftButton.wasPressedThisFrame) now = Grip.Held;

            int chosen = Chosen;
            float wheel = mine && !blocked ? mouse.scroll.ReadValue().y : 0f;
            if (wheel != 0f && Time.unscaledTime - scrolledAt > SCROLL_PAUSE)
            {
                scrolledAt = Time.unscaledTime;
                int count = Pitching.Sorts.Length;
                chosen = (chosen + (wheel > 0f ? count - 1 : 1)) % count;
            }

            if (told && now == grip && chosen == Chosen) return;
            told = true;
            grip = now;
            Chosen = chosen;
            using var writer = new FastBufferWriter(2, Allocator.Temp);
            writer.WriteValueSafe((byte)grip);
            writer.WriteValueSafe((byte)Chosen);
            NetworkManager.Singleton?.CustomMessagingManager?.SendNamedMessage(PitchProtocol.Hand, NetworkManager.ServerClientId, writer);
        }
    }

    // Left click also looks at the puck and the wheel turns the blade. Not while the pitcher needs them.
    [HarmonyPatch(typeof(PlayerInput), "UpdateInputs")]
    public static class PitchInputTrackPatch
    {
        [HarmonyPostfix]
        public static void Postfix(PlayerInput __instance)
        {
            if (PitchInput.HoldsButton) __instance.TrackInput.ClientValue = false;
        }
    }

    [HarmonyPatch]
    public static class PitchInputWheelPatch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(PlayerInput), "OnBladeAngleUpActionPerformed");
            yield return AccessTools.Method(typeof(PlayerInput), "OnBladeAngleDownActionPerformed");
        }

        [HarmonyPrefix]
        public static bool Prefix() => !PitchView.HaveBall;
    }
}
#endif

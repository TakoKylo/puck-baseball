#if !SERVER_BUILD
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.Rendering;

namespace PuckBaseball
{
    // The button that holds the ball on the stick, the pitcher's and everyone's in the field. It is the one the game
    // has for looking at the puck: left click, unless the player has changed that. What it does to the ball is up to
    // the server (Server/HeldThrow.cs). The pitcher's scroll wheel goes through the pitches.
    public sealed class PitchInput : MonoBehaviour
    {
        private const float SCROLL_PAUSE = 0.09f; // seconds; a flick of the wheel is one step

        private static PitchInput instance;

        private Grip grip;
        private bool told; // the server knows that this client pitches by hand
        private float scrolledAt;

        public static int Chosen { get; private set; } // of Pitching.Sorts; kept from game to game
        public static bool IsHolding => instance != null && instance.grip == Grip.Held;

        // The ball is on this player's own stick, so there is no use in looking at it.
        public static bool TakesButton => PitchView.HaveBall && !PitchView.BySwing || PitchView.HoldsBall;

        // For the lines that tell the player what to do
        public static string ButtonName
        {
            get
            {
                string name = IsSet ? InputManager.GetKeyBindDisplayString(InputManager.TrackAction) : "LMB";
                return name == "LMB" ? "left click" : name == "RMB" ? "right click" : name;
            }
        }

        // Whoever has taken the button away from looking at the puck still has the left one of the mouse.
        private static bool IsSet => InputManager.TrackAction != null && InputManager.TrackAction.controls.Count > 0;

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
            Grip now = Next(!blocked && !GlobalStateManager.UIState.IsClickClaimed && (PitchView.ByButton ? MayHoldBall(PuckPlayers.Local) : mine && !PitchView.BySwing));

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

        // In the warmup everybody can try it.
        private static bool MayHoldBall(Player me) => me != null && me.PlayerBody != null
            && (me.Team == InningManager.FieldingTeam || GlobalStateManager.GameState.Phase == GamePhase.Warmup);

        // counts: the button is for the ball now. If the player holds it already when that begins, it is as good as
        // pressed then. Not on a server from before ByButton, where letting go of it would throw the ball.
        private Grip Next(bool counts)
        {
            if (!counts) return grip == Grip.Held ? Grip.Dropped : grip;
            InputAction button = InputManager.TrackAction;
            ButtonControl left = Mouse.current.leftButton;
            if (!(IsSet ? button.IsPressed() : left.isPressed)) return grip == Grip.Held ? Grip.Released : grip;
            return PitchView.ByButton || (IsSet ? button.WasPressedThisFrame() : left.wasPressedThisFrame) ? Grip.Held : grip;
        }
    }

    // The button also looks at the puck and the wheel turns the blade. Not while they are for the ball.
    [HarmonyPatch(typeof(PlayerInput), "UpdateInputs")]
    public static class PitchInputTrackPatch
    {
        [HarmonyPostfix]
        public static void Postfix(PlayerInput __instance)
        {
            if (PitchInput.TakesButton) __instance.TrackInput.ClientValue = false;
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

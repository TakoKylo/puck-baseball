#if !SERVER_BUILD
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PuckBaseball
{
    // Client half of the dive system. Owns the F-key InputAction and sends a
    // baseball:Dive request to the server when fired. Physics + cooldown live
    // on Server/DiveServer.cs.
    public class DiveInput : MonoBehaviour
    {
        private static DiveInput instance;
        private static bool initialized;

        private InputAction diveAction;

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballDiveInput");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<DiveInput>();

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] DiveInput initialized (F to dive)");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            instance?.CleanupInput();
            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] DiveInput shutdown");
        }

        private void Start()
        {
            var nm = NetworkManager.Singleton;
            if (nm != null && nm.IsServer && !nm.IsClient) return;

            diveAction = new InputAction("BaseballDive", InputActionType.Button);
            diveAction.AddBinding("<Keyboard>/f");
            diveAction.performed += _ => SendDiveRequest();
            diveAction.Enable();
        }

        private void CleanupInput()
        {
            diveAction?.Disable();
            diveAction?.Dispose();
            diveAction = null;
        }

        private static void SendDiveRequest()
        {
            var nm = NetworkManager.Singleton;
            if (nm?.CustomMessagingManager == null || !nm.IsClient) return;
            // Not while typing or in a menu
            if (PuckPlayers.Local == null || !InputUtils.IsGameplayInputAllowed()) return;

            using var writer = new FastBufferWriter(1, Allocator.Temp);
            nm.CustomMessagingManager.SendNamedMessage(DiveProtocol.MessageName, NetworkManager.ServerClientId, writer);
        }
    }
}
#endif

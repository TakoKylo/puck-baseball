using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PuckBaseball
{
    public class DiveManager : MonoBehaviour
    {
        private const string MSG_DIVE = "baseball:Dive";
        private const float STAMINA_COST = 0.5f;
        private const float COOLDOWN_SECONDS = 0.35f;
        private const float GROUND_SLIDE_SECONDS = 0.55f;
        private const float GROUND_SLIDE_SPEED = 9.0f;
        private const float GROUND_SLIDE_PITCH_TORQUE = 5.5f;
        private const float GROUND_SLIDE_TOPPLE_FORCE = 2.5f;
        private const float AIR_DIVE_SPEED = 11.5f;
        private const float AIR_DIVE_UP_SPEED = 1.2f;
        private const float AIR_DIVE_PITCH_TORQUE = 4.0f;

        private static DiveManager instance;
        private static bool initialized;
        private static bool messageRegistered;

        private readonly Dictionary<ulong, float> lastDiveTimes = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, float> slideHoldUntil = new Dictionary<ulong, float>();

#if !SERVER_BUILD
        private InputAction diveAction;
#endif

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballDiveManager");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<DiveManager>();

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnLevelStarted", OnLevelStarted);

            initialized = true;
            RegisterMessageHandler();
            Debug.Log($"[{Plugin.MOD_NAME}] DiveManager initialized (F to dive)");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

#if !SERVER_BUILD
            instance?.CleanupInput();
#endif

            try
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnLevelStarted", OnLevelStarted);
            }
            catch { }

            try
            {
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MSG_DIVE);
            }
            catch { }

            messageRegistered = false;

            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] DiveManager shutdown");
        }

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
            RegisterMessageHandler();
        }

        private static void RegisterMessageHandler()
        {
            var nm = NetworkManager.Singleton;
            if (messageRegistered || nm?.CustomMessagingManager == null || !nm.IsServer) return;

            nm.CustomMessagingManager.RegisterNamedMessageHandler(MSG_DIVE, OnDiveMessageReceived);
            messageRegistered = true;
        }

#if !SERVER_BUILD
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
            if (NetworkBehaviourSingleton<UIManager>.Instance?.isMouseActive == true) return;
            if (NetworkBehaviourSingleton<PlayerManager>.Instance?.GetLocalPlayer() == null) return;

            using var writer = new FastBufferWriter(1, Allocator.Temp);
            nm.CustomMessagingManager.SendNamedMessage(MSG_DIVE, NetworkManager.ServerClientId, writer);
        }
#endif

        private void FixedUpdate()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            UpdateSlideHolds();
        }

        private void UpdateSlideHolds()
        {
            if (slideHoldUntil.Count == 0) return;

            var pm = NetworkBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            float now = Time.time;
            var toRemove = new List<ulong>();
            foreach (var kvp in slideHoldUntil)
            {
                ulong clientId = kvp.Key;
                Player player = pm.GetPlayerByClientId(clientId);
                if (player?.PlayerInput == null || player.PlayerBody == null || now >= kvp.Value)
                {
                    if (player?.PlayerInput != null)
                        player.PlayerInput.SlideInput.ServerValue = false;
                    toRemove.Add(clientId);
                    continue;
                }

                player.PlayerInput.SlideInput.ServerValue = true;
                player.PlayerBody.IsSliding.Value = true;
            }

            foreach (ulong clientId in toRemove)
                slideHoldUntil.Remove(clientId);
        }

        private static void OnDiveMessageReceived(ulong senderClientId, FastBufferReader _)
        {
            instance?.TryDive(senderClientId);
        }

        private void TryDive(ulong clientId)
        {
            Player player = NetworkBehaviourSingleton<PlayerManager>.Instance?.GetPlayerByClientId(clientId);
            PlayerBodyV2 body = player?.PlayerBody;
            Rigidbody rb = body?.Rigidbody;
            if (player == null || body == null || rb == null) return;

            if (!CanDive(player, body)) return;

            float now = Time.time;
            if (lastDiveTimes.TryGetValue(clientId, out float lastTime)
                && now - lastTime < COOLDOWN_SECONDS)
                return;

            if (body.Stamina < STAMINA_COST) return;

            lastDiveTimes[clientId] = now;
            body.Stamina = Mathf.Max(0f, body.Stamina - STAMINA_COST);

            Vector3 forward = HorizontalForward(body);
            rb.constraints = RigidbodyConstraints.None;
            rb.isKinematic = false;

            if (body.IsGrounded)
                ApplyGroundSlide(player, body, rb, forward);
            else
                ApplyAirDive(body, rb, forward);
        }

        private static bool CanDive(Player player, PlayerBodyV2 body)
        {
            if (NetworkManager.Singleton?.IsServer != true) return false;
            if (body.Rigidbody.isKinematic) return false;
            if (body.Rigidbody.constraints == RigidbodyConstraints.FreezeAll) return false;
            if (player.IsReplay.Value) return false;

            bool isBatter = BatterManager.CurrentBatterClientId.HasValue
                         && BatterManager.CurrentBatterClientId.Value == player.OwnerClientId;
            bool isFielder = player.Team.Value == InningManager.FieldingTeam;
            return isBatter || isFielder;
        }

        private static void ApplyGroundSlide(Player player, PlayerBodyV2 body, Rigidbody rb, Vector3 forward)
        {
            if (player.PlayerInput != null)
                player.PlayerInput.SlideInput.ServerValue = true;

            body.IsSliding.Value = true;
            instance.slideHoldUntil[player.OwnerClientId] = Time.time + GROUND_SLIDE_SECONDS;

            Vector3 velocity = rb.linearVelocity;
            Vector3 horizontal = new Vector3(velocity.x, 0f, velocity.z);
            Vector3 targetHorizontal = forward * Mathf.Max(GROUND_SLIDE_SPEED, Vector3.Dot(horizontal, forward));
            rb.linearVelocity = new Vector3(targetHorizontal.x, velocity.y, targetHorizontal.z);
            rb.AddForce(forward * 2.0f, ForceMode.VelocityChange);
            body.OnSlip();
            if (body.KeepUpright != null)
                body.KeepUpright.Balance = Mathf.Min(body.KeepUpright.Balance, 0.15f);
            rb.AddTorque(-body.transform.right * GROUND_SLIDE_PITCH_TORQUE, ForceMode.VelocityChange);
            rb.AddForceAtPosition(
                forward * GROUND_SLIDE_TOPPLE_FORCE,
                rb.worldCenterOfMass + body.transform.up * 0.6f,
                ForceMode.VelocityChange);

            Debug.Log($"[{Plugin.MOD_NAME}] DiveManager: {player.Username.Value} slide");
        }

        private static void ApplyAirDive(PlayerBodyV2 body, Rigidbody rb, Vector3 forward)
        {
            Vector3 velocity = rb.linearVelocity;
            Vector3 horizontal = new Vector3(velocity.x, 0f, velocity.z);
            Vector3 targetHorizontal = forward * Mathf.Max(AIR_DIVE_SPEED, Vector3.Dot(horizontal, forward));
            rb.linearVelocity = new Vector3(targetHorizontal.x, Mathf.Max(velocity.y, AIR_DIVE_UP_SPEED), targetHorizontal.z);

            body.OnSlip();
            rb.AddTorque(-body.transform.right * AIR_DIVE_PITCH_TORQUE, ForceMode.VelocityChange);

            Debug.Log($"[{Plugin.MOD_NAME}] DiveManager: {body.Player?.Username.Value} air dive");
        }

        private static Vector3 HorizontalForward(PlayerBodyV2 body)
        {
            Vector3 forward = body.MovementDirection != null
                ? body.MovementDirection.forward
                : body.transform.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.001f)
                forward = body.transform.forward;
            forward.y = 0f;
            return forward.sqrMagnitude < 0.001f ? Vector3.forward : forward.normalized;
        }
    }
}

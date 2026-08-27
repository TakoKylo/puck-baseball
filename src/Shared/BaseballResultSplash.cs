using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    public enum BaseballResultSplashType : byte
    {
        Ball = 1,
        Strike = 2,
        Foul = 3,
        Out = 4,
        Strikeout = 5,
        Single = 6,
        Double = 7,
        Triple = 8,
        HomeRun = 9,
        ChangeSides = 10,
        Walk = 11,
    }

    public static class BaseballResultSplash
    {
        public const string MessageName = "baseball:ResultSplash";

        private static bool initialized;
        private static bool handlerRegistered;

        public static void Initialize()
        {
            if (initialized) return;

            EventManager.AddEventListener(
                "Event_Everyone_OnLevelSpawned", OnLevelStarted);
            EventManager.AddEventListener(
                "Event_Everyone_OnLevelDespawned", OnLevelDespawned);
            initialized = true;
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnLevelSpawned", OnLevelStarted);
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnLevelDespawned", OnLevelDespawned);
            }
            catch { }

            UnregisterHandler();
            initialized = false;
        }

        public static void Broadcast(BaseballResultSplashType type, float audioDelaySeconds = 0f)
        {
            var nm = NetworkManager.Singleton;
            if (nm?.IsServer != true) return;

            var messaging = nm.CustomMessagingManager;
            if (messaging == null) return;

            int sent = 0;
            foreach (ulong clientId in nm.ConnectedClientsIds)
            {
                // SendNamedMessage doesn't loop back to the host's own client, so
                // dispatch the splash directly when this iteration is the host.
                // Mirrors the LocalClientId guard used by BaseballAudioManager's
                // PlayClipForClient / PlaySfxClipForClient.
                if (nm.IsClient && clientId == nm.LocalClientId)
                {
#if !SERVER_BUILD
                    ResultSplashUI.Show(type);
#endif
                    continue;
                }

                using var writer = new FastBufferWriter(1, Allocator.Temp);
                writer.WriteByte((byte)type);
                messaging.SendNamedMessage(MessageName, clientId, writer);
                sent++;
            }
            Debug.Log($"[{Plugin.MOD_NAME}] ResultSplash: broadcast {type} to {sent} client(s)");

            // Hits get a layered announcer call + jingle that fires alongside the
            // visual splash. Other splash types use their own audio paths upstream.
            if (type == BaseballResultSplashType.Single
             || type == BaseballResultSplashType.Double
             || type == BaseballResultSplashType.Triple
             || type == BaseballResultSplashType.HomeRun)
            {
                BaseballAudioManager.PlayHitResult(type, audioDelaySeconds);
            }
        }

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
#if !SERVER_BUILD
            RegisterHandler();
#endif
        }

        // Reset handler state on despawn so the next level start re-registers with
        // the fresh CustomMessagingManager. Without this, NM.Shutdown() clears all
        // named-message handlers while handlerRegistered stays true, silently
        // swallowing every splash broadcast in the following session.
        private static void OnLevelDespawned(Dictionary<string, object> _)
        {
            UnregisterHandler();
        }

#if !SERVER_BUILD
        // Retry-safe wrapper used by ResultSplashUI's MonoBehaviour to keep
        // attempting registration if NetworkManager wasn't ready when
        // OnLevelStarted fired.
        public static void EnsureHandlerRegistered()
        {
            RegisterHandler();
        }

        public static bool IsHandlerRegistered => handlerRegistered;

        private static void RegisterHandler()
        {
            if (handlerRegistered) return;
            if (NetworkManager.Singleton?.CustomMessagingManager == null) return;

            NetworkManager.Singleton.CustomMessagingManager
                .RegisterNamedMessageHandler(MessageName, OnResultMessageReceived);
            handlerRegistered = true;
            Debug.Log($"[{Plugin.MOD_NAME}] Result splash message handler registered");
        }

        private static void OnResultMessageReceived(ulong _, FastBufferReader reader)
        {
            reader.ReadByte(out byte value);
            var type = (BaseballResultSplashType)value;
            Debug.Log($"[{Plugin.MOD_NAME}] ResultSplash: received {type}");
            ResultSplashUI.Show(type);
        }
#else
        private static void RegisterHandler() { }
#endif

        private static void UnregisterHandler()
        {
            if (!handlerRegistered) return;

            try
            {
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MessageName);
            }
            catch { }

            handlerRegistered = false;
        }
    }
}

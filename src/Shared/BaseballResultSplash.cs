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
            initialized = true;
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnLevelSpawned", OnLevelStarted);
            }
            catch { }

            UnregisterHandler();
            initialized = false;
        }

        public static void Broadcast(BaseballResultSplashType type)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            var messaging = NetworkManager.Singleton.CustomMessagingManager;
            if (messaging == null) return;

            foreach (ulong clientId in NetworkManager.Singleton.ConnectedClientsIds)
            {
                using var writer = new FastBufferWriter(1, Allocator.Temp);
                writer.WriteByte((byte)type);
                messaging.SendNamedMessage(MessageName, clientId, writer);
            }

            // Hits get a layered announcer call + jingle that fires alongside the
            // visual splash. Other splash types use their own audio paths upstream.
            if (type == BaseballResultSplashType.Single
             || type == BaseballResultSplashType.Double
             || type == BaseballResultSplashType.Triple
             || type == BaseballResultSplashType.HomeRun)
            {
                BaseballAudioManager.PlayHitResult(type);
            }
        }

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
#if !SERVER_BUILD
            RegisterHandler();
#endif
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
            ResultSplashUI.Show((BaseballResultSplashType)value);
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

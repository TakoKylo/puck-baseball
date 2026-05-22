using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Tracks ball/strike count for the current at-bat.
    // Server-authoritative; broadcasts count to clients for display.
    //
    // This file holds the **shared** half of the class — state, constants,
    // client-side message receiver, and lifecycle. The server-only at-bat
    // event methods (OnStrike, OnBall, OnHit, OnFairHit, OnFoulBall, OnFlyOut)
    // and the count broadcast live in src/Server/AtBatManager.Server.cs, which
    // is excluded from Client builds via `#if !CLIENT_BUILD`.
    public static partial class AtBatManager
    {
        public const int MAX_STRIKES = 3;
        public const int MAX_BALLS   = 4;
        public const string MSG_COUNT = "baseball:AtBatCount";

        public static int Balls   { get; internal set; } = 0;
        public static int Strikes { get; internal set; } = 0;

        public static event Action OnCountChanged;

        private static bool initialized = false;

        // Server-only broadcast — implementation lives in the Server partial.
        // In Client builds the implementation is excluded, so call sites become
        // no-ops at compile time (partial-method elision).
        static partial void Broadcast();

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;

            EventManager.AddEventListener(
                "Event_Everyone_OnLevelSpawned", OnLevelStarted);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] AtBatManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnLevelSpawned", OnLevelStarted);
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MSG_COUNT);
            }
            catch { }

            initialized = false;
        }

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
            if (NetworkManager.Singleton?.CustomMessagingManager == null) return;
            if (NetworkManager.Singleton?.IsServer != true)
            {
                NetworkManager.Singleton.CustomMessagingManager
                    .RegisterNamedMessageHandler(MSG_COUNT, OnCountReceived);
            }

            Reset(broadcast: false);
        }

        public static void Reset(bool broadcast = true)
        {
            Balls   = 0;
            Strikes = 0;
            if (broadcast) Broadcast();
        }

        // ── Client-side handler ─────────────────────────────────────────────

        private static void OnCountReceived(ulong _, FastBufferReader reader)
        {
            reader.ReadByte(out byte b);
            reader.ReadByte(out byte s);
            Balls   = b;
            Strikes = s;
            OnCountChanged?.Invoke();
        }

        // Used by the server partial to fire the change event after a broadcast.
        internal static void InvokeCountChanged() => OnCountChanged?.Invoke();
    }
}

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

        // Occupied bases, for the display: 1 for 1B, 2 for 2B, 4 for 3B
        public static int Bases   { get; internal set; } = 0;

        // Who is at bat and who comes next, for the display. Nobody if it isn't certain who does.
        public const ulong NoBatter = ulong.MaxValue;
        public static ulong BatterId { get; internal set; } = NoBatter;
        public static ulong OnDeckId { get; internal set; } = NoBatter;

        // How the one at bat did in this game so far
        public static int AtBats { get; internal set; } = 0;
        public static int Hits   { get; internal set; } = 0;

        public static event Action OnCountChanged;

        private static bool initialized = false;

        // Server-only broadcast — implementation lives in the Server partial.
        // In Client builds the implementation is excluded, so call sites become
        // no-ops at compile time (partial-method elision).
        static partial void Broadcast();

        // For a client that has just joined or switched to baseball.
        public static void Server_Resend() => Broadcast();

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;

            ModeEvents.Subscribe<LevelSpawned>(OnLevelStarted);

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] AtBatManager initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                ModeEvents.Unsubscribe<LevelSpawned>(OnLevelStarted);
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MSG_COUNT);
            }
            catch { }

            initialized = false;
        }

        private static void OnLevelStarted(LevelSpawned _)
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
            reader.ReadByte(out byte bases);
            Balls   = b;
            Strikes = s;
            Bases   = bases;
            if (reader.Length > reader.Position)
            {
                reader.ReadValueSafe(out ulong batter);
                BatterId = batter;
            }
            OnDeckId = NoBatter;
            AtBats = Hits = 0;
            if (reader.Length > reader.Position)
            {
                reader.ReadValueSafe(out ulong onDeck);
                reader.ReadValueSafe(out byte atBats);
                reader.ReadValueSafe(out byte hits);
                OnDeckId = onDeck;
                AtBats   = atBats;
                Hits     = hits;
            }
            OnCountChanged?.Invoke();
        }

        // Used by the server partial to fire the change event after a broadcast.
        internal static void InvokeCountChanged() => OnCountChanged?.Invoke();
    }
}

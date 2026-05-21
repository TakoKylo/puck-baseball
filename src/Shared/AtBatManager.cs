using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Tracks ball/strike count for the current at-bat.
    // Server-authoritative; broadcasts count to clients for display.
    public static class AtBatManager
    {
        private const int MAX_STRIKES = 3;
        private const int MAX_BALLS   = 4;
        private const string MSG_COUNT = "baseball:AtBatCount";

        public static int Balls   { get; private set; } = 0;
        public static int Strikes { get; private set; } = 0;

        public static event Action OnCountChanged;

        private static bool initialized = false;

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

        // ── At-bat events ────────────────────────────────────────────────────

        public static void OnStrike(bool swinging, string playerName = "")
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            PitchRecorder.CancelPlayback("strike");

            Strikes++;
            string type = swinging ? "swinging" : "looking";
            string who  = string.IsNullOrEmpty(playerName) ? "" : $"{playerName} ";

            if (Strikes >= MAX_STRIKES)
            {
                bool endsHalfInning = InningManager.Outs + 1 >= 3;
                GameChat.Send($"[OUT] {who}struck out! ({Balls}-{Strikes})");
                BaseballResultSplash.Broadcast(BaseballResultSplashType.Strikeout);
                BaseballAudioManager.PlayStrikeout(BatterManager.CurrentBatterClientId);
                InningManager.Server_AddOut();
                if (!endsHalfInning)
                {
                    BatterManager.QueueBatterAdvance(retire: true); // fires when PrePitch
                    Reset();
                    GameStateManager.TransitionTo(BaseballState.PrePitch);
                    BallManager.Server_RespawnBall();
                }
                else
                {
                    Reset();
                    GameStateManager.TransitionTo(BaseballState.PrePitch);
                }
            }
            else
            {
                GameChat.Send($"[STRIKE {Strikes}] {who}({type}) — Count: {Balls}-{Strikes}");
                BaseballResultSplash.Broadcast(BaseballResultSplashType.Strike);
                BaseballAudioManager.PlayStrike();
                Broadcast();
                GameStateManager.TransitionTo(BaseballState.PrePitch);
                BallManager.Server_RespawnBall();
                BatterManager.LockBatterInBox(); // snap back to box and freeze
            }
        }

        public static void OnBall(string playerName = "")
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            PitchRecorder.CancelPlayback("ball");

            Balls++;

            if (Balls >= MAX_BALLS)
            {
                GameChat.Send($"[WALK] Ball 4 — batter takes first  ({Balls}-{Strikes})");
                BaseballResultSplash.Broadcast(BaseballResultSplashType.Ball);
                BaseballAudioManager.PlayBallFour();
                if (BatterManager.CurrentBatterClientId.HasValue)
                {
                    BaseRunnerTracker.RegisterBatterAsRunner(BatterManager.CurrentBatterClientId.Value);
                    BaseRunnerTracker.TeleportForcedRunnersToBases();
                    BotAIManager.QueueForcedBotRunners("walk"); // no-op for teleported runners
                }
                BatterManager.QueueBatterAdvance(retire: false); // fires when PrePitch
                Reset();
                GameStateManager.TransitionTo(BaseballState.PrePitch);
                BallManager.Server_RespawnBall();
            }
            else
            {
                GameChat.Send($"[BALL {Balls}] Count: {Balls}-{Strikes}");
                BaseballResultSplash.Broadcast(BaseballResultSplashType.Ball);
                BaseballAudioManager.PlayBall();
                Broadcast();
                GameStateManager.TransitionTo(BaseballState.PrePitch);
                BallManager.Server_RespawnBall();
                BatterManager.LockBatterInBox();
            }
        }

        // Contact confirmed — defer fair/foul decision to FoulDetector.
        public static void OnHit(string playerName = "")
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            PitchRecorder.CancelPlayback("hit");
            BatterManager.BeginStickTossWatch();
            BallAirCatchWatcher.BeginBattedBall(BallManager.CurrentBall, playerName);
            FoulDetector.StartBallInPlay(playerName);
        }

        public static void OnFlyOut(string batterName = "", string fielderName = "")
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            PitchRecorder.CancelPlayback("fly out");

            string who = string.IsNullOrEmpty(batterName)
                ? (BatterManager.GetCurrentBatter()?.Username.Value.ToString() ?? "Batter")
                : batterName;
            string caughtBy = string.IsNullOrEmpty(fielderName) ? "" : $" caught by {fielderName}";
            bool endsHalfInning = InningManager.Outs + 1 >= 3;

            FoulDetector.ClearBallInPlay();
            BatterManager.CancelStickTossWatch(restoreStick: true);
            GameChat.Send($"[OUT] {who} flies out{caughtBy}!");
            BaseballResultSplash.Broadcast(BaseballResultSplashType.Out);
            BaseballAudioManager.PlayOut();
            InningManager.Server_AddOut();
            Reset();

            if (!endsHalfInning)
            {
                // Tag-up: any live runner off their bag at this moment is doubled
                // off. May add enough outs to end the half itself, in which case
                // AdvanceHalfInning has already transitioned state and cleared bases.
                int outsBefore = InningManager.Outs;
                BaseRunnerTracker.EnforceTagUp("fly out");
                bool tagUpEndedHalf = InningManager.Outs < outsBefore;

                if (!tagUpEndedHalf)
                {
                    BatterManager.QueueBatterAdvance(retire: true);
                    GameStateManager.TransitionTo(BaseballState.PrePitch);
                    BallManager.Server_RespawnBall();
                }
            }
        }

        // Called by FoulDetector when ball lands in fair territory.
        public static void OnFairHit(string playerName = "")
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            string who = string.IsNullOrEmpty(playerName) ? "Batter" : playerName;
            GameChat.Send($"[HIT] {who} hits it fair! Count was {Balls}-{Strikes}");
            if (BatterManager.CurrentBatterClientId.HasValue)
            {
                ulong id = BatterManager.CurrentBatterClientId.Value;
                BaseRunnerTracker.RegisterBatterAsRunner(id);
                BotAIManager.QueueForcedBotRunners("fair hit");
            }
            GameStateManager.TransitionTo(BaseballState.InPlay);
            BatterManager.QueueBatterAdvance(retire: false); // fires when ball goes out of play
            Reset();
        }

        // Called by FoulDetector when ball lands in foul territory.
        public static void OnFoulBall(string playerName = "")
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            PitchRecorder.CancelPlayback("foul");
            BatterManager.CancelStickTossWatch(restoreStick: true);
            string who = string.IsNullOrEmpty(playerName) ? "Batter" : playerName;
            if (Strikes < 2)
            {
                Strikes++;
                GameChat.Send($"[FOUL] {who} — Strike {Strikes}. Count: {Balls}-{Strikes}");
            }
            else
            {
                GameChat.Send($"[FOUL] {who} — Count stays {Balls}-{Strikes}");
            }
            BaseballAudioManager.PlayFoulBall();
            BaseballResultSplash.Broadcast(BaseballResultSplashType.Foul);
            Broadcast();
            GameStateManager.TransitionTo(BaseballState.PrePitch);
            // Batter stays free to move until the foul delay expires — LockBatterInBox is
            // called by FoulDetector when it finally triggers Server_RespawnBall.
        }

        public static void Reset(bool broadcast = true)
        {
            Balls   = 0;
            Strikes = 0;
            if (broadcast) Broadcast();
        }

        // ── Networking ───────────────────────────────────────────────────────

        private static void Broadcast()
        {
            var mgr = NetworkManager.Singleton?.CustomMessagingManager;
            if (mgr == null) return;

            foreach (ulong clientId in NetworkManager.Singleton.ConnectedClientsIds)
            {
                using var writer = new FastBufferWriter(8, Allocator.Temp);
                writer.WriteByte((byte)Balls);
                writer.WriteByte((byte)Strikes);
                mgr.SendNamedMessage(MSG_COUNT, clientId, writer);
            }

            OnCountChanged?.Invoke();
        }

        private static void OnCountReceived(ulong _, FastBufferReader reader)
        {
            reader.ReadByte(out byte b);
            reader.ReadByte(out byte s);
            Balls   = b;
            Strikes = s;
            OnCountChanged?.Invoke();
        }
    }
}

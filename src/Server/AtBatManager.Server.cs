#if !CLIENT_BUILD
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-only at-bat event handlers. The shared half of AtBatManager
    // (state + client receiver + lifecycle) lives in src/Shared/AtBatManager.cs.
    public static partial class AtBatManager
    {
        // ── At-bat events ────────────────────────────────────────────────────

        public static void OnStrike(bool swinging, string playerName = "")
        {
            if (!NetworkManager.Singleton.IsServer) return;
            // Re-entry guard: once the at-bat ended this pitch (3 strikes), don't
            // accept another strike before Reset() ran. Prevents a stray late
            // OnSwingAndMiss/OnStrike from rolling Strikes to 4.
            if (Strikes >= MAX_STRIKES) return;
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
                BatterManager.QueueBatterAdvance(retire: true); // fires when PrePitch
                InningManager.Server_AddOut();
                if (!endsHalfInning)
                {
                    Reset();
                    EndPitch();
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
                EndPitch();
                BatterManager.LockBatterInBox(); // snap back to box and freeze
            }
        }

        public static void OnBall(string playerName = "")
        {
            if (!NetworkManager.Singleton.IsServer) return;
            // Re-entry guard: same as OnStrike — don't count a 5th ball.
            if (Balls >= MAX_BALLS) return;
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
                }
                BatterManager.QueueBatterAdvance(retire: false); // fires when PrePitch
                Reset();
                EndPitch();
            }
            else
            {
                GameChat.Send($"[BALL {Balls}] Count: {Balls}-{Strikes}");
                BaseballResultSplash.Broadcast(BaseballResultSplashType.Ball);
                BaseballAudioManager.PlayBall();
                Broadcast();
                EndPitch();
                BatterManager.LockBatterInBox();
            }
        }

        // The ball goes back to the pitcher, unless a runner is stealing: then it stays live and the
        // catcher can throw him out. The same batter stays up either way.
        private static void EndPitch()
        {
            if (BaseRunnerTracker.AnyRunnerGoing())
            {
                BallManager.Server_GiveToFieldingTeam();
                BaseRunnerTracker.BeginPlay("runner going on the pitch", steal: true);
                return;
            }
            GameStateManager.TransitionTo(BaseballState.PrePitch);
            BallManager.Server_RespawnBall(afterPlay: false);
        }

        // Contact confirmed — defer fair/foul decision to FoulDetector.
        public static void OnHit(string playerName = "")
        {
            if (!NetworkManager.Singleton.IsServer) return;
            PitchRecorder.CancelPlayback("hit");
            BatterManager.BeginStickTossWatch();
            BaseRunnerTracker.OnContact(BatterManager.CurrentBatterClientId ?? ulong.MaxValue);
            BallAirCatchWatcher.BeginBattedBall(BallManager.CurrentBall, playerName);
            FoulDetector.StartBallInPlay(playerName);
        }

        // With runners on base this is called at the catch, because the ball stays live and they may
        // tag up. Otherwise a moment later, so that players see the catch before the ball is gone.
        public static void OnFlyOut(string batterName = "", string fielderName = "")
        {
            if (!NetworkManager.Singleton.IsServer) return;
            PitchRecorder.CancelPlayback("fly out");

            string who = string.IsNullOrEmpty(batterName)
                ? (BatterManager.GetCurrentBatter()?.Username ?? "Batter")
                : batterName;
            string caughtBy = string.IsNullOrEmpty(fielderName) ? "" : $" caught by {fielderName}";
            bool endsHalfInning = InningManager.Outs + 1 >= 3;

            FoulDetector.ClearBallInPlay();
            BatterManager.CancelStickTossWatch(restoreStick: true);
            GameChat.Send($"[OUT] {who} flies out{caughtBy}!");
            BaseballResultSplash.Broadcast(BaseballResultSplashType.Out);
            BaseballAudioManager.PlayOut();
            BatterManager.QueueBatterAdvance(retire: true);
            InningManager.Server_AddOut();
            Reset();
            if (endsHalfInning) return;

            BaseRunnerTracker.OnFlyCaught();
            if (BaseRunnerTracker.HasRunners)
            {
                BaseRunnerTracker.BeginPlay("fly caught", steal: false);
            }
            else
            {
                GameStateManager.TransitionTo(BaseballState.PrePitch);
                BallManager.Server_RespawnBall();
            }
        }

        // Called by FoulDetector when ball lands in fair territory.
        public static void OnFairHit(string playerName = "")
        {
            if (!NetworkManager.Singleton.IsServer) return;
            string who = string.IsNullOrEmpty(playerName) ? "Batter" : playerName;
            GameChat.Send($"[HIT] {who} hits it fair! Count was {Balls}-{Strikes}");
            if (BatterManager.CurrentBatterClientId.HasValue)
            {
                ulong id = BatterManager.CurrentBatterClientId.Value;
                BaseRunnerTracker.RegisterBatterAsRunner(id);
            }
            BaseRunnerTracker.BeginPlay("fair ball", steal: false);
            BatterManager.QueueBatterAdvance(retire: false); // fires when ball goes out of play
            Reset();
        }

        // Over the fence without touching the ground. Everyone scores without having to run.
        public static void OnHomeRun(string playerName = "")
        {
            if (!NetworkManager.Singleton.IsServer || !BatterManager.CurrentBatterClientId.HasValue) return;
            PitchRecorder.CancelPlayback("home run");
            GameChat.Send($"[HOME RUN!] {(string.IsNullOrEmpty(playerName) ? "The batter" : playerName)} hits it over the fence!");
            BaseRunnerTracker.RegisterBatterAsRunner(BatterManager.CurrentBatterClientId.Value);
            BatterManager.QueueBatterAdvance(retire: false);
            Reset();
            BaseRunnerTracker.AwardBases(4, "home run");
        }

        // Called by FoulDetector when ball lands in foul territory.
        public static void OnFoulBall(string playerName = "")
        {
            if (!NetworkManager.Singleton.IsServer) return;
            PitchRecorder.CancelPlayback("foul");
            BatterManager.CancelStickTossWatch(restoreStick: true);
            BaseRunnerTracker.OnFoul();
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

        // ── Networking ───────────────────────────────────────────────────────

        static partial void Broadcast()
        {
            var mgr = NetworkManager.Singleton?.CustomMessagingManager;
            if (mgr == null) return;

            foreach (ulong clientId in NetworkManager.Singleton.ConnectedClientsIds)
            {
                using var writer = new FastBufferWriter(8, Allocator.Temp);
                writer.WriteByte((byte)Balls);
                writer.WriteByte((byte)Strikes);
                writer.WriteByte((byte)Bases);
                mgr.SendNamedMessage(MSG_COUNT, clientId, writer);
            }

            InvokeCountChanged();
        }
    }
}
#endif

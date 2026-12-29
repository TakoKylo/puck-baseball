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
        // Balls, strikes and fouls stay out of the chat: the splash and the count already show them.

        private static string BatterName(string playerName)
        {
            if (BatterManager.CurrentBatterClientId.HasValue) return GameChat.Name(BatterManager.CurrentBatterClientId.Value);
            return string.IsNullOrEmpty(playerName) ? "The batter" : playerName;
        }

        public static void OnStrike(bool swinging, string playerName = "")
        {
            if (!NetworkManager.Singleton.IsServer) return;
            // Re-entry guard: once the at-bat ended this pitch (3 strikes), don't
            // accept another strike before Reset() ran. Prevents a stray late
            // OnSwingAndMiss/OnStrike from rolling Strikes to 4.
            if (Strikes >= MAX_STRIKES) return;
            PitchRecorder.CancelPlayback("strike");

            Strikes++;

            if (Strikes >= MAX_STRIKES)
            {
                bool endsHalfInning = InningManager.Outs + 1 >= 3;
                GameChat.Out($"{BatterName(playerName)} strikes out {(swinging ? "swinging" : "looking")}");
                BaseballResultSplash.Broadcast(BaseballResultSplashType.Strikeout);
                BaseballAudioManager.PlayStrikeout(BatterManager.CurrentBatterClientId);
                BatterManager.QueueBatterAdvance(retire: true); // fires when PrePitch
                InningManager.Server_AddOut();
                Reset();
                if (!endsHalfInning) EndPitch();
            }
            else
            {
                BaseballResultSplash.Broadcast(BaseballResultSplashType.Strike);
                BaseballAudioManager.PlayStrike();
                Broadcast();
                EndPitch();
                BatterManager.LockBatterInBox();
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
                GameChat.Send($"[WALK] {BatterName(playerName)} walks to first base", GameChat.Green);
                BaseballResultSplash.Broadcast(BaseballResultSplashType.Ball);
                BaseballAudioManager.PlayBallFour();
                if (BatterManager.CurrentBatterClientId.HasValue)
                {
                    BaseRunnerTracker.RegisterBatterAsRunner(BatterManager.CurrentBatterClientId.Value);
                    BaseRunnerTracker.TeleportForcedRunnersToBases();
                }
                BatterManager.QueueBatterAdvance(retire: false); // fires when PrePitch
                Reset();
                if (!InningManager.Server_EndIfWon()) EndPitch(); // a runner may have been walked in
            }
            else
            {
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
            BallAirCatchWatcher.BeginBattedBall(BallManager.CurrentBall, playerName);
            FoulDetector.StartBallInPlay(playerName);
            // There is nowhere to run on a foul: the batter stays in the box, ready for the next pitch.
            BaseRunnerTracker.OnContact(FoulDetector.GoingFoul ? NoBatter : BatterManager.CurrentBatterClientId ?? NoBatter);
        }

        // With runners on base this is called at the catch, because the ball stays live and they may
        // tag up. Otherwise a moment later, so that players see the catch before the ball is gone.
        public static void OnFlyOut(string batterName = "", string fielderName = "")
        {
            if (!NetworkManager.Singleton.IsServer) return;
            PitchRecorder.CancelPlayback("fly out");

            string caughtBy = string.IsNullOrEmpty(fielderName) ? "" : $", caught by {fielderName}";
            bool endsHalfInning = InningManager.Outs + 1 >= 3;

            FoulDetector.ClearBallInPlay();
            BatterManager.CancelStickTossWatch(restoreStick: false);
            GameChat.Out($"{BatterName(batterName)} flies out{caughtBy}");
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
            GameChat.Send($"[HOME RUN!] {BatterName(playerName)} hits it over the fence!", GameChat.Gold);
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
            if (Strikes < 2) Strikes++;
            BaseballAudioManager.PlayFoulBall();
            BaseballResultSplash.Broadcast(BaseballResultSplashType.Foul);
            Broadcast();
            GameStateManager.TransitionTo(BaseballState.PrePitch);
            // The next pitch has to wait until FoulDetector brings the ball back. A batter who ran on a ball
            // that looked fair is put back into the box right away (BattingServer).
        }

        // ── Networking ───────────────────────────────────────────────────────

        static partial void Broadcast()
        {
            var mgr = NetworkManager.Singleton?.CustomMessagingManager;
            if (mgr == null || !NetworkManager.Singleton.IsServer) return;

            BatterId = BatterManager.CurrentBatterClientId ?? NoBatter;

            foreach (ulong clientId in NetworkManager.Singleton.ConnectedClientsIds)
            {
                using var writer = new FastBufferWriter(16, Allocator.Temp);
                writer.WriteByte((byte)Balls);
                writer.WriteByte((byte)Strikes);
                writer.WriteByte((byte)Bases);
                writer.WriteValueSafe(BatterId); // added later, see InningManager.BroadcastState
                mgr.SendNamedMessage(MSG_COUNT, clientId, writer);
            }

            InvokeCountChanged();
        }
    }
}
#endif

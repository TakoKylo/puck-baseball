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
        // Balls, strikes and fouls are no news: the splash and the count already show them.

        private static ulong Batter => BatterManager.CurrentBatterClientId ?? NoBatter;

        public static void OnStrike(bool swinging)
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
                PlayNews.Send(News.Strikeout, Batter, swinging ? 1 : 0);
                BaseballResultSplash.Broadcast(BaseballResultSplashType.Strikeout);
                SceneServer.Remember(BatterManager.CurrentBatterClientId, BaseballResultSplashType.Strikeout);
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

        public static void OnBall()
        {
            if (!NetworkManager.Singleton.IsServer) return;
            // Re-entry guard: same as OnStrike — don't count a 5th ball.
            if (Balls >= MAX_BALLS) return;
            PitchRecorder.CancelPlayback("ball");

            Balls++;

            if (Balls >= MAX_BALLS)
            {
                PlayNews.Send(News.Walk, Batter);
                BaseballResultSplash.Broadcast(BaseballResultSplashType.Walk);
                BaseballAudioManager.PlayBallFour();
                SceneServer.Remember(BatterManager.CurrentBatterClientId, BaseballResultSplashType.Walk);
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

        // The ball goes back to the pitcher. Nobody runs on a pitch that wasn't hit.
        private static void EndPitch()
        {
            GameStateManager.TransitionTo(BaseballState.PrePitch);
            BallManager.Server_RespawnBall(afterPlay: false);
        }

        // Contact confirmed — defer fair/foul decision to FoulDetector.
        public static void OnHit()
        {
            if (!NetworkManager.Singleton.IsServer) return;
            PitchRecorder.CancelPlayback("hit");
            BatterManager.BeginStickTossWatch();
            BallAirCatchWatcher.BeginBattedBall(BallManager.CurrentBall);
            FoulDetector.StartBallInPlay();
            // There is nowhere to run on a foul: the batter stays in the box, ready for the next pitch.
            BaseRunnerTracker.OnContact(FoulDetector.GoingFoul ? NoBatter : Batter);
        }

        // With runners on base this is called at the catch, because the ball stays live and they may
        // tag up. Otherwise a moment later, so that players see the catch before the ball is gone.
        public static void OnFlyOut(ulong fielder)
        {
            if (!NetworkManager.Singleton.IsServer) return;
            PitchRecorder.CancelPlayback("fly out");

            bool endsHalfInning = InningManager.Outs + 1 >= 3;

            FoulDetector.ClearBallInPlay();
            BatterManager.CancelStickTossWatch(restoreStick: false);
            PlayNews.Send(News.FlyOut, Batter, other: fielder);
            BaseballResultSplash.Broadcast(BaseballResultSplashType.Out);
            SceneServer.Remember(BatterManager.CurrentBatterClientId, BaseballResultSplashType.Out);
            BaseballAudioManager.PlayOut();
            BatterManager.QueueBatterAdvance(retire: true);
            InningManager.Server_AddOut();
            Reset();
            if (endsHalfInning) return;

            BaseRunnerTracker.OnFlyCaught();
            if (BaseRunnerTracker.HasRunners)
            {
                BaseRunnerTracker.BeginPlay("fly caught");
                Player batter = BatterManager.GetCurrentBatter();
                if (batter != null) BatterManager.TeleportToBench(batter);
            }
            else
            {
                GameStateManager.TransitionTo(BaseballState.PrePitch);
                BallManager.Server_RespawnBall();
            }
        }

        // Called by FoulDetector when ball lands in fair territory.
        public static void OnFairHit()
        {
            if (!NetworkManager.Singleton.IsServer) return;
            if (BatterManager.CurrentBatterClientId.HasValue)
            {
                ulong id = BatterManager.CurrentBatterClientId.Value;
                BaseRunnerTracker.RegisterBatterAsRunner(id);
            }
            BaseRunnerTracker.BeginPlay("fair ball");
            BatterManager.QueueBatterAdvance(retire: false); // fires when ball goes out of play
            Reset();
        }

        // Over the fence without touching the ground. Everyone scores without having to run.
        public static void OnHomeRun()
        {
            if (!NetworkManager.Singleton.IsServer) return;
            PitchRecorder.CancelPlayback("home run");
            // Without a batter, who left while the ball was in the air, it still brings the runners home.
            bool batted = BatterManager.CurrentBatterClientId.HasValue;
            if (batted)
            {
                BaseRunnerTracker.RegisterBatterAsRunner(Batter);
                PlayNews.Send(News.HomeRun, Batter, BaseRunnerTracker.GetLiveRunners().Count);
            }
            BatterManager.QueueBatterAdvance(retire: false);
            Reset();
            BaseRunnerTracker.AwardBases(4, "home run", announceRuns: !batted); // the home run already says how many
        }

        // Called by FoulDetector when ball lands in foul territory.
        public static void OnFoulBall()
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

            BatterId = Batter;
            OnDeckId = BatterManager.GetOnDeckBatterClientId() ?? NoBatter;
            (AtBats, Hits) = SceneServer.Tally(BatterId);

            foreach (ulong clientId in NetworkManager.Singleton.ConnectedClientsIds)
            {
                using var writer = new FastBufferWriter(32, Allocator.Temp);
                writer.WriteByte((byte)Balls);
                writer.WriteByte((byte)Strikes);
                writer.WriteByte((byte)Bases);
                writer.WriteValueSafe(BatterId); // added later, see InningManager.BroadcastState
                writer.WriteValueSafe(OnDeckId); // ... and even later
                writer.WriteValueSafe((byte)AtBats);
                writer.WriteValueSafe((byte)Hits);
                mgr.SendNamedMessage(MSG_COUNT, clientId, writer);
            }

            InvokeCountChanged();
        }
    }
}
#endif

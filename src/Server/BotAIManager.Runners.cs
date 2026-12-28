#if !CLIENT_BUILD
using System.Collections.Generic;
using UnityEngine;

namespace PuckBaseball
{
    // Base running for bots. They lead off, sometimes steal, run on contact with two outs, tag up on
    // fly balls and take the next base when they expect to beat the throw.
    public partial class BotAIManager
    {
        // ── Tuning ───────────────────────────────────────────────────────────
        private const float LEAD_DISTANCE        = 3.3f;  // just off the base, close enough to get back
        private const float STEAL_SECOND_CHANCE  = 0.10f; // per pitch
        private const float STEAL_THIRD_CHANCE   = 0.04f;
        private const float STEAL_NO_CATCHER     = 1.8f;  // times more often without a catcher
        private const float SAFE_MARGIN          = 0.5f;  // seconds a bot wants to be ahead of the ball
        private const float TWO_OUT_MARGIN       = 0.2f;
        private const float RUNNER_THINK_SECONDS = 0.15f;
        private const float RUN_SPEED            = 7.5f;
        private const float RUN_ACCELERATION     = 3.5f;
        private const float FIELD_SPEED          = 7f;
        private const float FIELD_RELEASE        = 0.8f;  // from reaching the ball to throwing it
        private const float FIELD_RELEASE_CATCH  = 1.4f;  // a caught ball stays in the stick for a second
        private const float FIELD_THROW_SPEED    = 28f;

        private sealed class RunnerPlan
        {
            public int   From;
            public bool  Going;
            public bool  Stealing;
            public bool  RunThrough; // carry on past the next base
            public float NextThink;
        }

        private static readonly Dictionary<ulong, RunnerPlan> runnerPlans = new Dictionary<ulong, RunnerPlan>();

        public static void StopRunnerMovement(ulong runnerId)
        {
            if (runnerPlans.Remove(runnerId))
                ClearRunnerInput(runnerId, stop: false);
        }

        public static void ClearAllRunnerMovement()
        {
            foreach (ulong id in new List<ulong>(runnerPlans.Keys))
                StopRunnerMovement(id);
        }

        private static void UpdateBotRunners()
        {
            if (!IsMatchActive()) return;

            foreach (ulong id in BaseRunnerTracker.GetLiveRunners())
            {
                if (!BotIdentity.IsFakeClientId(id) || !TryGetSkater(id, out Player player)) continue;
                if (!BaseRunnerTracker.TryGetRunnerLastBase(id, out int last)) continue;

                RunnerPlan plan = GetPlan(id, last);
                if (Time.time >= plan.NextThink)
                {
                    plan.NextThink = Time.time + RUNNER_THINK_SECONDS;
                    Think(id, player, plan);
                }

                int next = (last + 1) % 4;
                if (plan.Going) Skate(player, GetBasePos(next), stopThere: next != 0 && !plan.RunThrough);
                else WaitAtBase(player, last);
            }

            RunOutBattedBall();
        }

        // The batter runs as soon as he hits the ball, and stops at 1B until it is down.
        private static void RunOutBattedBall()
        {
            ulong id = BaseRunnerTracker.AirborneBatterId;
            if (!FoulDetector.BallInPlay || !BotIdentity.IsFakeClientId(id) || !TryGetSkater(id, out Player player)) return;

            GetPlan(id, 0).Going = true;
            Skate(player, GetBasePos(1), stopThere: BaseRunnerTracker.AirborneBatterBase >= 1);
        }

        private static RunnerPlan GetPlan(ulong id, int last)
        {
            if (runnerPlans.TryGetValue(id, out RunnerPlan plan) && plan.From == last) return plan;
            return runnerPlans[id] = new RunnerPlan { From = last };
        }

        private static bool TryGetSkater(ulong id, out Player player)
        {
            player = PuckPlayers.ByClientId(id);
            return player?.PlayerBody?.Rigidbody != null && player.PlayerInput != null;
        }

        // ── Decisions ────────────────────────────────────────────────────────

        private static void Think(ulong id, Player player, RunnerPlan plan)
        {
            int next = (plan.From + 1) % 4;
            plan.Going = WantsNextBase(id, player, plan, next);
            // The batter may overrun 1B, so he doesn't slow down for it.
            plan.RunThrough = plan.Going && (plan.From == 0
                || (next != 0 && GameStateManager.CurrentState == BaseballState.InPlay
                    && CanTakeBase(id, player, (next + 1) % 4, viaNext: true)));
        }

        private static bool WantsNextBase(ulong id, Player player, RunnerPlan plan, int next)
        {
            if (!BallManager.IsBallLive || BaseRunnerTracker.MustTagUp(id)) return false;
            if (BaseRunnerTracker.TryGetForcedBase(id, out _)) return true;

            // Ball in the air: wait on the base if it may be caught, unless that ends the inning anyway.
            if (FoulDetector.BallInPlay)
            {
                plan.Stealing = false;
                return (InningManager.Outs == 2 || !CanBeCaught()) && IsNextBaseFree(id, next);
            }

            if (GameStateManager.CurrentState != BaseballState.InPlay)
                return plan.Stealing && StrikeZone.IsPitchActive;

            // A steal is a race with the catcher's throw. Only turn back if the ball is already there.
            if (plan.Stealing && !BaseRunnerTracker.DefenceHoldsBase(next)) return true;

            return CanTakeBase(id, player, next, viaNext: false);
        }

        private static bool CanTakeBase(ulong id, Player player, int target, bool viaNext)
        {
            if (!IsNextBaseFree(id, target)) return false;

            Vector3 pos = player.PlayerBody.transform.position;
            Vector3 goal = GetBasePos(target);
            float run;
            if (viaNext)
            {
                // Seen from the base he is about to reach, already at speed
                Vector3 corner = GetBasePos((target + 3) % 4);
                run = FlatDistance(pos, corner) / RUN_SPEED + FlatDistance(corner, goal) / RUN_SPEED + 0.5f;
            }
            else
            {
                run = EstimateRun(player, goal);
            }

            bool halfway = !viaNext && BaseRunnerTracker.GetProgress(id) % 1f > 0.5f;
            if (halfway && !BaseRunnerTracker.DefenceHoldsBase(target)) return true;

            float margin = halfway ? -0.3f : InningManager.Outs == 2 ? TWO_OUT_MARGIN : SAFE_MARGIN;
            return run + margin < EstimateDefence(target);
        }

        private static bool IsNextBaseFree(ulong id, int next)
        {
            if (next == 0) return true;
            foreach (ulong other in BaseRunnerTracker.GetLiveRunners())
            {
                if (other == id || !BaseRunnerTracker.TryGetRunnerLastBase(other, out int on) || on != next) continue;
                bool leaving = BaseRunnerTracker.TryGetForcedBase(other, out _)
                    || BaseRunnerTracker.IsGoing(other)
                    || (runnerPlans.TryGetValue(other, out RunnerPlan plan) && (plan.Going || plan.Stealing));
                if (!leaving) return false;
            }
            return true;
        }

        // Called as the pitch is thrown.
        private static void DecideSteals()
        {
            bool fullCountTwoOuts = InningManager.Outs == 2
                && AtBatManager.Balls == AtBatManager.MAX_BALLS - 1
                && AtBatManager.Strikes == AtBatManager.MAX_STRIKES - 1;
            float factor = HasCatcher() ? 1f : STEAL_NO_CATCHER;

            foreach (ulong id in BaseRunnerTracker.GetLiveRunners())
            {
                if (!BotIdentity.IsFakeClientId(id) || !BaseRunnerTracker.TryGetRunnerLastBase(id, out int last)) continue;
                RunnerPlan plan = GetPlan(id, last);
                plan.NextThink = 0f;
                plan.Stealing = false;
                if (last < 1 || last > 2 || !IsNextBaseFree(id, last + 1)) continue;

                // Nothing to lose: a strike ends the inning, a ball walks everyone along, and a hit
                // needs him to run.
                bool runWithPitch = fullCountTwoOuts && last == 1;
                float chance = (last == 1 ? STEAL_SECOND_CHANCE : STEAL_THIRD_CHANCE) * factor;
                plan.Stealing = runWithPitch || Random.value < chance;
                if (plan.Stealing)
                    Debug.Log($"[{Plugin.MOD_NAME}] BotAIManager: bot {id} steals {BaseRunnerTracker.GetBaseName(last + 1)}");
            }
        }

        private static bool HasCatcher()
        {
            foreach (var player in PuckPlayers.All)
                if (player.Team == InningManager.FieldingTeam
                    && PositionManager.GetPositionForPlayer(player) == BaseballPosition.Catcher)
                    return true;
            return false;
        }

        // ── Estimates, in seconds ────────────────────────────────────────────

        private static float EstimateRun(Player runner, Vector3 goal)
        {
            Vector3 way = goal - runner.PlayerBody.transform.position;
            way.y = 0f;
            float distance = Mathf.Max(0f, way.magnitude - BaseRunnerTracker.BASE_RADIUS);
            float speed = Mathf.Clamp(Vector3.Dot(runner.PlayerBody.Rigidbody.linearVelocity, way.normalized), -RUN_SPEED, RUN_SPEED);

            float speedUp = (RUN_SPEED - speed) / RUN_ACCELERATION;
            float speedUpDistance = (speed + RUN_SPEED) * 0.5f * speedUp;
            if (speedUpDistance <= distance) return speedUp + (distance - speedUpDistance) / RUN_SPEED;
            return (-speed + Mathf.Sqrt(speed * speed + 2f * RUN_ACCELERATION * distance)) / RUN_ACCELERATION;
        }

        // Until the defence can have the ball at a base with someone there to take it.
        private static float EstimateDefence(int baseIdx)
        {
            Puck ball = BallManager.CurrentBall;
            if (ball?.Rigidbody == null) return 0f;
            if (BaseRunnerTracker.DefenceHoldsBase(baseIdx)) return 0f;

            Vector3 goal = GetBasePos(baseIdx);
            Vector3 toBase = goal - ball.transform.position;
            Vector3 velocity = ball.Rigidbody.isKinematic ? Vector3.zero : ball.Rigidbody.linearVelocity;
            bool thrownThere = velocity.magnitude > 15f
                && BallManager.PuckLastTouchedByTeam == InningManager.FieldingTeam
                && Vector3.Dot(velocity.normalized, toBase.normalized) > 0.9f;

            Player first = null;
            Vector3 where = Vector3.zero;
            float reach = 99f;
            foreach (var player in PuckPlayers.All)
            {
                if (player.PlayerBody?.Rigidbody == null || player.Team != InningManager.FieldingTeam) continue;
                float seconds = TimeToBall(player, ball, out Vector3 at, out _);
                if (seconds >= reach) continue;
                reach = seconds;
                where = at;
                first = player;
            }
            if (first == null) return 99f;
            float byThrow = thrownThere
                ? toBase.magnitude / velocity.magnitude
                : reach + (ball.Rigidbody.isKinematic ? FIELD_RELEASE_CATCH : FIELD_RELEASE) + FlatDistance(where, goal) / FIELD_THROW_SPEED;

            NearestFielder(goal, first, out float toCover);
            float cover = Mathf.Max(0f, toCover - BaseRunnerTracker.BASE_RADIUS) / FIELD_SPEED;
            float byCarrying = reach + FlatDistance(where, goal) / FIELD_SPEED;
            return Mathf.Min(Mathf.Max(byThrow, cover), byCarrying);
        }

        private static bool CanBeCaught()
        {
            Puck ball = BallManager.CurrentBall;
            if (ball?.Rigidbody == null || ball.Rigidbody.isKinematic) return true;
            foreach (var player in PuckPlayers.All)
            {
                if (player.PlayerBody?.Rigidbody == null || player.Team != InningManager.FieldingTeam) continue;
                TimeToBall(player, ball, out _, out bool inTheAir);
                if (inTheAir) return true;
            }
            return false;
        }

        private static Player NearestFielder(Vector3 to, Player except, out float distance)
        {
            Player best = null;
            distance = float.MaxValue;
            foreach (var player in PuckPlayers.All)
            {
                if (player == except || player.PlayerBody == null || player.Team != InningManager.FieldingTeam) continue;
                float d = FlatDistance(player.PlayerBody.transform.position, to);
                if (d >= distance) continue;
                distance = d;
                best = player;
            }
            return best;
        }

        private static float FlatDistance(Vector3 a, Vector3 b) => new Vector2(a.x - b.x, a.z - b.z).magnitude;

        // ── Skating ──────────────────────────────────────────────────────────

        private static void WaitAtBase(Player player, int last)
        {
            Vector3 bag = GetBasePos(last);
            Vector3 towardsNext = (GetBasePos((last + 1) % 4) - bag).normalized;
            bool lead = last != 0 && BallManager.IsBallLive && !FoulDetector.BallInPlay
                && GameStateManager.CurrentState != BaseballState.InPlay;
            Vector3 spot = lead ? bag + towardsNext * LEAD_DISTANCE : bag;

            if (FlatDistance(player.PlayerBody.transform.position, spot) > 0.7f)
            {
                Skate(player, spot, stopThere: true);
                return;
            }

            // Look at the next base, ready to go
            ClearRunnerInput(player, stop: true);
            player.PlayerBody.Server_Unfreeze();
            player.PlayerInput.MoveInput.ServerValue = new Vector2(TurnTowards(player, towardsNext, out _), 0f);
        }

        private static void Skate(Player player, Vector3 target, bool stopThere)
        {
            PlayerBody body = player.PlayerBody;
            PlayerInput input = player.PlayerInput;
            if (body.Rigidbody.isKinematic) return;
            body.Server_Unfreeze();
            player.Stick?.Server_Unfreeze();

            Vector3 way = target - body.transform.position;
            way.y = 0f;
            float distance = way.magnitude;
            if (distance < 0.01f) return;
            Vector3 direction = way / distance;

            Vector3 velocity = body.Rigidbody.linearVelocity;
            velocity.y = 0f;
            float closing = Vector3.Dot(velocity, direction);
            float drift = (velocity - direction * closing).magnitude;

            // Turning around takes two seconds, so short ways back are skated backwards.
            TurnTowards(player, direction, out float angle);
            bool backwards = distance < 7f && angle > 100f;
            float turn = TurnTowards(player, backwards ? -direction : direction, out angle);

            bool stop = (stopThere && closing > 0.5f && distance <= BrakingDistance(closing))
                || drift > 2.5f || closing < -1.5f;
            float forward = angle < 70f ? (backwards ? -1f : 1f) : 0f;

            input.MoveInput.ServerValue = new Vector2(turn, stop ? 0f : forward);
            input.StopInput.ServerValue = stop;
            input.SprintInput.ServerValue = !stop && !backwards && angle < 40f && distance > 4f
                && body.Stamina > (body.IsSprinting ? 0.02f : BOT_RUN_SPRINT_MIN_STAMINA);
            // Sliding doubles the turning speed, and costs nothing while standing.
            input.SlideInput.ServerValue = !stop && angle > 50f && velocity.magnitude < 2f;
            input.LateralLeftInput.ServerValue = false;
            input.LateralRightInput.ServerValue = false;
            input.TrackInput.ServerValue = false;
            input.LookInput.ServerValue = false;
        }

        // The stop key damps the speed instead of taking off a fixed amount per second.
        private static float BrakingDistance(float speed) => speed / 2.5f;

        private static float TurnTowards(Player player, Vector3 direction, out float angle)
        {
            Vector3 forward = player.PlayerBody.transform.forward;
            forward.y = 0f;
            float signed = Vector3.SignedAngle(forward, direction, Vector3.up);
            angle = Mathf.Abs(signed);
            return angle > BOT_RUN_TURN_DEADZONE_DEG ? Mathf.Sign(signed) : 0f;
        }
    }
}
#endif

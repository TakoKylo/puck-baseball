#if !CLIENT_BUILD
using System.Collections.Generic;
using System.Linq;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-side base running. After a hit runners go as far as they dare: they can take an extra base
    // or tag up, and the defence can throw them out while they are off a base.
    //
    //   Lead      there is no stealing. Until the ball is hit runners get no further than a few steps from
    //             their base, also when the pitcher throws there to catch them off it.
    //   Force     the batter must reach 1B, and pushes the runners in front of him. It is enough for the
    //             out if a fielder has the ball at the base he has to reach, or throws it there.
    //   Tag       any other runner is out if a fielder has the ball next to him off a base, or if a
    //             fielder is waiting with the ball at the base he comes to.
    //   Fly out   runners who left their base early must touch it again before they can advance, and
    //             are out if the ball gets there first.
    //   Foul      dead ball: runners go back to where they were at the pitch.
    //
    // A play goes on after an out. It ends when every runner stands on a base, or when the ball is
    // back on the mound and nobody is running.
    public class BaseRunnerTracker : MonoBehaviour
    {
        // ── Base positions (bag locations, not fielder spawns) ────────────────
        private static readonly Vector3 PosHome = new Vector3( -0.257f, 0.150f,  0.253f);
        private static readonly Vector3 Pos1B   = new Vector3( -0.665f, 0.150f, 26.530f);
        private static readonly Vector3 Pos2B   = new Vector3(-27.081f, 0.150f, 27.071f);
        private static readonly Vector3 Pos3B   = new Vector3(-26.526f, 0.150f,  0.674f);

        private static readonly Vector3[] Bases     = { PosHome, Pos1B, Pos2B, Pos3B };
        private static readonly string[]  BaseNames = { "Home", "1B", "2B", "3B" };

        public  const float BASE_RADIUS   = 2.5f;  // touching a base
        public  const float LEAD_LIMIT    = 6f;    // farther from the base than this, a runner is running
        private const float LEAD_STOPS    = 5.8f;  // until the ball is hit
        private const float GOING_SPEED   = 3f;    // m/s towards the next base
        private const float TAG_RADIUS    = 2.0f;  // ball to runner
        private const float TAG_BY_STICK  = 1.5f;  // ... with a ball that somebody holds on their stick and can point with
        private const float FIELDER_REACH = 3.0f;  // a fielder this close to a slow ball has it
        private const float CONTROL_SPEED = 14f;   // a faster ball is a throw passing by
        private const float OVERRUN_SECONDS  = 4f; // the batter may run through 1B
        private const float OVERRUN_TURN     = 4f; // ... unless he turns towards 2B

        private const float CHECK_INTERVAL   = 0.1f;
        private const float SETTLED_REQUIRED = 1.5f; // everyone on a base
        private const float MOUND_REQUIRED   = 0.7f; // ball back on the mound
        private const float IDLE_LIMIT       = 10f;  // nobody moves
        private const float PLAY_LIMIT       = 45f;  // no base and no out
        private const float PICKOFF_LIMIT    = 5f;   // ... after a throw to a base: time to tag a runner who stays off it
        // When a runner-out and a batter-advance fire on the same play, the out
        // announcer hits the serial channel and the hit announcer hits the SFX
        // channel — without an offset they layer and sound terrible. ~1.2s lines
        // up with typical "youreout" clip length so the hit lands cleanly after.
        private const float HIT_AFTER_OUT_DELAY = 1.2f;

        // ── Runner state ─────────────────────────────────────────────────────
        private static readonly HashSet<ulong>         liveRunners    = new HashSet<ulong>();
        // Last base each runner safely touched (0=just left home, 1=1B, 2=2B, 3=3B)
        private static readonly Dictionary<ulong, int> runnerLastBase = new Dictionary<ulong, int>();
        // The base each runner had when the pitch was thrown
        private static readonly Dictionary<ulong, int> baseAtPitch    = new Dictionary<ulong, int>();
        // Runner → base they have to reach. Only filled during a play.
        private static readonly Dictionary<ulong, int> forcedRunners  = new Dictionary<ulong, int>();
        // Left before a catch and have to touch their base again
        private static readonly HashSet<ulong>         mustTagUp      = new HashSet<ulong>();
        private static readonly HashSet<ulong>         offBase        = new HashSet<ulong>();

        // Went to position select or took another position. They count until the ball has come down, as before,
        // but they aren't running any more: by then they may sit in the dugout with a new character.
        private static readonly HashSet<ulong>         gaveUp         = new HashSet<ulong>();

        // While a batted ball is in the air nothing counts yet: it may be caught or land foul.
        private static readonly HashSet<ulong> reachedHomeInAir = new HashSet<ulong>();
        private static ulong airborneBatterId = ulong.MaxValue;
        private static int   airborneBatterBase;

        private static ulong overrunId = ulong.MaxValue;
        private static float overrunUntil;

        private static ulong pendingBatterRunnerId = ulong.MaxValue;
        private static int   pendingBatterResultBase = -1;
        private static bool  pendingBatterScored;

        // ── Play state ───────────────────────────────────────────────────────
        private static bool  pickoffPlay;        // it began with a throw to a base, not with a hit
        private static int   runsThisPlay;
        private static float settledTimer;
        private static float moundTimer;
        private static float lastOutTime  = -10f;
        private static float lastEventTime;      // last base or out
        private static float lastMoveTime;
        private static readonly Dictionary<ulong, Vector3> movementMarks = new Dictionary<ulong, Vector3>();
        // Changes when the bases are cleared, which can happen in the middle of a check
        private static int epoch;

        private static BaseRunnerTracker instance;
        private static bool initialized = false;
        private float checkTimer = 0f;

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballBaseRunnerTracker");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BaseRunnerTracker>();

            ModeEvents.Subscribe<GameStateChanged>(OnPhaseChanged);

            // Wire the Shared/ServerHooks indirection so shared-folder callers
            // (BatterManager, InningManager) can query/clear runners without
            // referencing the server-only BaseRunnerTracker symbol directly.
            ServerHooks.IsLiveRunner          = IsLiveRunner;
            ServerHooks.ClearBases            = ClearBases;
            ServerHooks.RecycleRunnerAsBatter = RecycleRunnerAsBatter;

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker initialized");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                ModeEvents.Unsubscribe<GameStateChanged>(OnPhaseChanged);
            }
            catch { }

            ServerHooks.IsLiveRunner          = _ => false;
            ServerHooks.ClearBases            = () => { };
            ServerHooks.RecycleRunnerAsBatter = _ => { };

            ClearBases();

            if (instance != null)
            {
                BaseballMode.Discard(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker shutdown");
        }

        private static void OnPhaseChanged(GameStateChanged msg)
        {
            if (!PuckApiCompat.TryGetGamePhaseChange(msg, out _, out var phase)) return;
            if (phase == GamePhase.FaceOff || phase == GamePhase.Warmup)
                ClearBases();
        }

        public static void ClearBases()
        {
            BotAIManager.ClearAllRunnerMovement();
            BatterManager.CancelStickTossWatch(restoreStick: false);

            // Send any remaining live runners back to their bench before clearing.
            foreach (ulong id in liveRunners.ToList())
                SendToBench(id);

            liveRunners.Clear();
            gaveUp.Clear();
            runnerLastBase.Clear();
            baseAtPitch.Clear();
            airborneBatterBase = 0;
            reachedHomeInAir.Clear();
            ClearPlay();
            ClearPendingBatterResult();
            epoch++;
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: bases cleared");
        }

        private static void ClearPlay()
        {
            airborneBatterId = ulong.MaxValue;
            forcedRunners.Clear();
            mustTagUp.Clear();
            offBase.Clear();
            movementMarks.Clear();
            overrunId = ulong.MaxValue;
            pickoffPlay = false;
            runsThisPlay = 0;
            settledTimer = 0f;
            moundTimer = 0f;
        }

        private static void Forget(ulong id)
        {
            liveRunners.Remove(id);
            gaveUp.Remove(id);
            runnerLastBase.Remove(id);
            baseAtPitch.Remove(id);
            forcedRunners.Remove(id);
            mustTagUp.Remove(id);
            offBase.Remove(id);
            reachedHomeInAir.Remove(id);
            movementMarks.Remove(id);
            if (overrunId == id) overrunId = ulong.MaxValue;
        }

        // ── Queries ──────────────────────────────────────────────────────────

        public static bool HasRunners => liveRunners.Count > 0;

        // Only a hit lets runners go on. It is in the air first, and then in play.
        public static bool CanAdvance => FoulDetector.BallInPlay
            || GameStateManager.CurrentState == BaseballState.InPlay && !pickoffPlay;

        public static bool IsLiveRunner(ulong clientId) => liveRunners.Contains(clientId) && !gaveUp.Contains(clientId);

        // The batter from contact until the ball comes down: running, but not a runner yet.
        public static bool IsAirborneBatter(ulong clientId) => clientId == airborneBatterId;

        public static ulong AirborneBatterId => airborneBatterId;

        public static int AirborneBatterBase => airborneBatterBase;

        public static bool MustTagUp(ulong clientId) => mustTagUp.Contains(clientId);

        public static bool TryGetRunnerLastBase(ulong clientId, out int baseIdx) =>
            runnerLastBase.TryGetValue(clientId, out baseIdx);

        public static bool TryGetForcedBase(ulong clientId, out int baseIdx) =>
            forcedRunners.TryGetValue(clientId, out baseIdx);

        public static bool TryGetBaseAtPitch(ulong clientId, out int baseIdx) =>
            baseAtPitch.TryGetValue(clientId, out baseIdx);

        public static Vector3 GetBasePosition(int baseIdx)
        {
            if (baseIdx < 0 || baseIdx >= Bases.Length) return Pos1B;
            return Bases[baseIdx];
        }

        public static string GetBaseName(int baseIdx)
        {
            if (baseIdx < 0 || baseIdx >= BaseNames.Length) return "?";
            return BaseNames[baseIdx];
        }

        // The runner closest to home first, so that a base is free for the one behind. If two stand at the same base,
        // that's the one it belongs to.
        public static List<ulong> GetLiveRunners() =>
            liveRunners.OrderByDescending(GetProgress)
                .ThenByDescending(id => runnerLastBase.TryGetValue(id, out int last) ? last : 0).ToList();

        // 1.5 = halfway between 1B and 2B
        public static float GetProgress(ulong id)
        {
            if (!runnerLastBase.TryGetValue(id, out int last)) return 0f;
            if (!TryGetPosition(id, out Vector3 pos)) return last;
            Vector3 segment = Flat(Bases[(last + 1) % 4] - Bases[last]);
            return last + Mathf.Clamp01(Vector3.Dot(Flat(pos - Bases[last]), segment) / segment.sqrMagnitude);
        }

        public static bool IsOnOwnBase(ulong id) =>
            runnerLastBase.TryGetValue(id, out int last)
            && TryGetPosition(id, out Vector3 pos)
            && Touches(pos, last);

        // Past a normal lead, or on the way to the next base.
        public static bool IsGoing(ulong id)
        {
            if (!runnerLastBase.TryGetValue(id, out int last) || !TryGetPosition(id, out Vector3 pos)) return false;
            float distance = Vector3.Distance(pos, Bases[last]);
            if (distance > LEAD_LIMIT) return true;
            if (distance <= BASE_RADIUS) return false;
            Vector3 towardsNext = Flat(Bases[(last + 1) % 4] - Bases[last]).normalized;
            return Vector3.Dot(GetVelocity(id), towardsNext) >= GOING_SPEED;
        }

        public static bool HasRunner(int baseIdx) => runnerLastBase.ContainsValue(baseIdx);

        // Who hit the ball of this play, for as long as they may still get a hit for it. PlayNews.Nobody otherwise.
        public static ulong BatterRunnerId => pendingBatterRunnerId;

        // A fielder is at this base with the ball under control.
        public static bool DefenceHoldsBase(int baseIdx) =>
            BallAtBase(baseIdx) && DefenceHasBall();

        public static string GetRunnerStatus()
        {
            if (liveRunners.Count == 0) return "bases empty";
            var sb = new System.Text.StringBuilder();
            foreach (ulong id in liveRunners)
            {
                if (sb.Length > 0) sb.Append(", ");
                runnerLastBase.TryGetValue(id, out int b);
                sb.Append($"id:{id}@{BaseNames[b]}");
                if (forcedRunners.TryGetValue(id, out int forced))
                    sb.Append($"(forced→{BaseNames[forced]})");
                if (mustTagUp.Contains(id))
                    sb.Append("(must tag up)");
            }
            return sb.ToString();
        }

        // ── What happens at the plate ────────────────────────────────────────

        // The bases count from here: on a foul or a caught fly runners return to them.
        public static void OnPitch()
        {
            baseAtPitch.Clear();
            foreach (var kvp in runnerLastBase)
                baseAtPitch[kvp.Key] = kvp.Value;
        }

        public static void OnContact(ulong batterId)
        {
            airborneBatterId = batterId;
            airborneBatterBase = 0;
        }

        public static void OnFoul()
        {
            ReturnToBaseAtPitch();
        }

        // The batter is out. Everyone who is off their base has to go back before they can advance.
        public static void OnFlyCaught()
        {
            ReturnToBaseAtPitch();
            foreach (ulong id in liveRunners)
                if (!IsOnOwnBase(id))
                    mustTagUp.Add(id);
        }

        private static void ReturnToBaseAtPitch()
        {
            BotAIManager.StopRunnerMovement(airborneBatterId);
            airborneBatterId = ulong.MaxValue;
            reachedHomeInAir.Clear();
            foreach (ulong id in liveRunners)
                if (baseAtPitch.TryGetValue(id, out int origin))
                    runnerLastBase[id] = origin;
        }

        // The batter becomes a runner on a fair ball or a walk, and forces the runners in an
        // unbroken row in front of him.
        public static void RegisterBatterAsRunner(ulong batterId)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            var byBase = new Dictionary<int, ulong>();
            foreach (ulong id in liveRunners)
            {
                if (!baseAtPitch.TryGetValue(id, out int origin) && !runnerLastBase.TryGetValue(id, out origin)) continue;
                byBase[origin] = id;
            }

            int reached = airborneBatterId == batterId ? airborneBatterBase : 0;
            airborneBatterId = ulong.MaxValue;
            airborneBatterBase = 0;

            liveRunners.Add(batterId);
            runnerLastBase[batterId] = reached;
            baseAtPitch[batterId] = 0;
            pendingBatterRunnerId = batterId;
            pendingBatterResultBase = reached > 0 ? reached : -1;
            pendingBatterScored = false;

            forcedRunners.Clear();
            if (reached < 1) forcedRunners[batterId] = 1;
            for (int b = 1; b <= 3 && byBase.TryGetValue(b, out ulong runner); b++)
                if (runnerLastBase[runner] == b) // not if he has already taken the next base
                    forcedRunners[runner] = (b + 1) % 4;

            string forcedLog = string.Join(", ",
                forcedRunners.Select(kv => $"id:{kv.Key}→{BaseNames[kv.Value]}"));
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: id:{batterId} registered. Forced: [{forcedLog}]");
        }

        // Walk handling: teleport every forced runner (the new batter on 1B and any
        // cascading runners) directly to their forced base. Runners forced home score
        // immediately.
        public static void TeleportForcedRunnersToBases()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            foreach (ulong runnerId in GetLiveRunners())
            {
                if (!forcedRunners.TryGetValue(runnerId, out int targetBase)) continue;
                var player = PuckPlayers.ByClientId(runnerId);
                if (player == null) continue;

                forcedRunners.Remove(runnerId);
                if (targetBase == 0)
                {
                    Score(runnerId, walkedIn: true);
                    continue;
                }

                runnerLastBase[runnerId] = targetBase;
                PlaceOnBase(runnerId);
                GameTips.Runner(runnerId);
            }

            // Walks aren't hits — clear the pending batter splash that
            // RegisterBatterAsRunner set up. Otherwise a subsequent play's
            // FlushPendingBatterResult would broadcast a stale "Single" for
            // the walked batter.
            ClearPendingBatterResult();
        }

        // Everyone goes on this many bases from where they were at the pitch, and the play is over:
        // 4 for a home run, 2 when the ball bounces over the fence. Whoever calls this has announced it.
        public static void AwardBases(int count, string reason, bool announceRuns)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            foreach (ulong id in GetLiveRunners())
            {
                int origin = baseAtPitch.TryGetValue(id, out int b) ? b : runnerLastBase[id];
                int target = Mathf.Max(origin + count, runnerLastBase[id]);
                if (target >= 4)
                {
                    Score(id, announce: announceRuns);
                    continue;
                }
                runnerLastBase[id] = target;
                TrackBatterResult(id, target);
                PlaceOnBase(id);
            }
            EndPlay(reason, announceHit: false);
        }

        // Everyone starts running or throwing: after a fair ball, after a catch that runners may tag up on,
        // and when the pitcher throws to a base.
        public static void BeginPlay(string reason, bool pickoff = false)
        {
            settledTimer = 0f;
            moundTimer = 0f;
            pickoffPlay = pickoff;
            runsThisPlay = 0;
            lastEventTime = Time.time;
            lastMoveTime = Time.time;
            movementMarks.Clear();
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: play begins ({reason}). {GetRunnerStatus()}");

            // Runners who got home while a fair ball was in the air
            foreach (ulong id in reachedHomeInAir.ToArray())
                Score(id);
            reachedHomeInAir.Clear();

            GameStateManager.TransitionTo(BaseballState.InPlay);
        }

        // For a new ball on the mound: leads are fine, but nobody starts halfway to the next base.
        public static void ReturnWanderers()
        {
            foreach (ulong id in liveRunners)
            {
                if (!TryGetPosition(id, out Vector3 pos)) continue;
                if (Vector3.Distance(pos, Bases[runnerLastBase[id]]) > LEAD_LIMIT)
                    PlaceOnBase(id);
            }
        }

        // ── Checks ───────────────────────────────────────────────────────────

        private void Update()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            checkTimer += Time.deltaTime;
            if (checkTimer < CHECK_INTERVAL) return;
            checkTimer = 0f;

            PruneMissingRunners();
            ShowOccupiedBases();

            if (!BallManager.IsBallLive) return;

            bool inAir  = FoulDetector.BallInPlay;
            bool inPlay = GameStateManager.CurrentState == BaseballState.InPlay;
            int  before = epoch;

            if (inAir) FollowAirborneBatter();
            CheckBases(inAir);
            if (epoch != before || inAir) return;

            if (!CheckBallAtBase()) CheckTagOuts();
            if (epoch != before || !inPlay) return;

            CheckPlayEnd();
        }

        // Holds runners near their base until the ball is hit. Not after a play or a foul, when they may be
        // anywhere: ReturnWanderers takes care of those.
        private void FixedUpdate()
        {
            if (NetworkManager.Singleton?.IsServer != true || CanAdvance || Managers.Game?.Phase != GamePhase.Play) return;
            if (GameStateManager.CurrentState == BaseballState.PlayDead || FoulDetector.FoulDead) return;

            foreach (ulong id in liveRunners)
            {
                Rigidbody rb = PuckPlayers.ByClientId(id)?.PlayerBody?.Rigidbody;
                if (rb == null || gaveUp.Contains(id)) continue;
                Vector3 way = Flat(rb.position - Bases[runnerLastBase[id]]);
                float tooFar = way.magnitude - LEAD_STOPS;
                if (tooFar <= 0f) continue;
                BattingServer.PushBack(rb, -way.normalized, tooFar);
                GameTips.LeadEnds(id);
            }
        }

        private static void FollowAirborneBatter()
        {
            if (airborneBatterBase >= 3 || !TryGetPosition(airborneBatterId, out Vector3 pos)) return;
            if (Touches(pos, airborneBatterBase + 1)) airborneBatterBase++;
        }

        private static void CheckBases(bool inAir)
        {
            foreach (ulong id in GetLiveRunners())
            {
                if (reachedHomeInAir.Contains(id) || !TryGetPosition(id, out Vector3 pos)) continue;

                int current = runnerLastBase[id];
                bool forced = forcedRunners.TryGetValue(id, out int forcedTo);

                if (current != 0 && Touches(pos, current))
                {
                    if (offBase.Remove(id))
                    {
                        if (!forced && !inAir && overrunId != id && DefenceHoldsBase(current))
                        {
                            RecordOut(id, News.TaggedGoingBack, current);
                            return;
                        }
                        if (overrunId == id) overrunId = ulong.MaxValue;
                    }
                    mustTagUp.Remove(id);
                    continue;
                }
                if (current != 0) offBase.Add(id);

                int next = (current + 1) % 4;
                if (!CanAdvance || mustTagUp.Contains(id) || !Touches(pos, next)) continue;
                if (next != 0 && IsHeldByOtherRunner(id, next)) continue;

                if (!forced && !inAir && DefenceHoldsBase(next))
                {
                    RecordOut(id, News.TaggedAtBase, next);
                    return;
                }

                if (next == 0)
                {
                    if (inAir) reachedHomeInAir.Add(id);
                    else Score(id);
                    continue;
                }

                runnerLastBase[id] = next;
                offBase.Remove(id);
                if (forced && forcedTo == next) forcedRunners.Remove(id);
                lastEventTime = Time.time;
                TrackBatterResult(id, next);
                if (id == pendingBatterRunnerId && next == 1)
                {
                    overrunId = id;
                    overrunUntil = Time.time + OVERRUN_SECONDS;
                }

                Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: id:{id} on {BaseNames[next]}");
            }
        }

        // A runner has a right to his base unless he is forced off it or has clearly left.
        private static bool IsHeldByOtherRunner(ulong runnerId, int baseIdx)
        {
            foreach (ulong otherId in liveRunners)
            {
                if (otherId == runnerId || forcedRunners.ContainsKey(otherId)) continue;
                if (runnerLastBase[otherId] != baseIdx || !TryGetPosition(otherId, out Vector3 pos)) continue;
                if (Vector3.Distance(pos, Bases[baseIdx]) <= LEAD_LIMIT) return true;
            }
            return false;
        }

        // Force outs, and runners who left before a catch. Returns true if someone is out.
        private static bool CheckBallAtBase()
        {
            foreach (var kvp in forcedRunners)
            {
                if (!DefencePlaysBase(kvp.Value)) continue;
                RecordOut(kvp.Key, News.ForcedOut, kvp.Value);
                return true;
            }
            foreach (ulong id in mustTagUp)
            {
                if (!DefencePlaysBase(runnerLastBase[id])) continue;
                RecordOut(id, News.DoubledOff, runnerLastBase[id]);
                return true;
            }
            return false;
        }

        private static void CheckTagOuts()
        {
            if (liveRunners.Count == 0 || !DefenceHasBall()) return;

            Vector3 ballPos = BallManager.GetBallPosition();
            float reach = BallAirCatchWatcher.Holder != PitchProtocol.Nobody ? TAG_BY_STICK : TAG_RADIUS;
            foreach (ulong id in liveRunners)
            {
                if (!TryGetPosition(id, out Vector3 pos)) continue;
                if (Vector3.Distance(ballPos, pos) > reach) continue;
                if (Touches(pos, runnerLastBase[id]) || IsOverrunningFirst(id, pos)) continue;

                RecordOut(id, News.TaggedOffBase);
                return;
            }
        }

        // The batter can't stop on 1B at full speed, so he may run through it.
        private static bool IsOverrunningFirst(ulong id, Vector3 pos)
        {
            if (id != overrunId) return false;
            Vector3 towardsSecond = Flat(Pos2B - Pos1B).normalized;
            if (Time.time <= overrunUntil && Vector3.Dot(Flat(pos - Pos1B), towardsSecond) < OVERRUN_TURN) return true;
            overrunId = ulong.MaxValue;
            return false;
        }

        private static void CheckPlayEnd()
        {
            if (liveRunners.Count == 0)
            {
                EndPlay("no runners left");
                return;
            }

            bool unfinished = forcedRunners.Count > 0 || mustTagUp.Count > 0;

            bool settled = !unfinished && liveRunners.All(id =>
                !TryGetPosition(id, out Vector3 pos) || Touches(pos, runnerLastBase[id]) || IsOverrunningFirst(id, pos));
            settledTimer = settled ? settledTimer + CHECK_INTERVAL : 0f;
            if (settledTimer >= SETTLED_REQUIRED)
            {
                EndPlay("all runners settled");
                return;
            }

            bool onMound = !unfinished && !liveRunners.Any(IsGoing) && BallManager.IsBallOnMound();
            moundTimer = onMound ? moundTimer + CHECK_INTERVAL : 0f;
            if (moundTimer >= MOUND_REQUIRED)
            {
                EndPlay("ball back on the mound");
                return;
            }

            foreach (ulong id in liveRunners)
            {
                if (!TryGetPosition(id, out Vector3 pos)) continue;
                if (movementMarks.TryGetValue(id, out Vector3 mark) && Vector3.Distance(mark, pos) < 1.5f) continue;
                movementMarks[id] = pos;
                lastMoveTime = Time.time;
            }

            if (Time.time - lastMoveTime >= IDLE_LIMIT)
            {
                // A batter or forced runner who just stands there would hold up the game.
                foreach (var kvp in forcedRunners)
                {
                    lastMoveTime = Time.time;
                    RecordOut(kvp.Key, News.DidNotRun, kvp.Value);
                    return;
                }
                EndPlay("nobody is moving");
            }
            else if (Time.time - lastEventTime >= (pickoffPlay ? PICKOFF_LIMIT : PLAY_LIMIT))
            {
                foreach (var kvp in forcedRunners.OrderBy(kv => kv.Value == 0 ? 0 : 4 - kv.Value).ToArray())
                {
                    if (kvp.Value == 0) Score(kvp.Key);
                    else runnerLastBase[kvp.Key] = kvp.Value;
                }
                EndPlay("time limit");
            }
        }

        private static void EndPlay(string reason, bool announceHit = true)
        {
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: play over ({reason}). {GetRunnerStatus()}");
            ResolveSharedBases();
            ClearPlay();
            GameStateManager.TransitionTo(BaseballState.PlayDead);
            FlushPendingBatterResult(Time.time - lastOutTime < HIT_AFTER_OUT_DELAY ? HIT_AFTER_OUT_DELAY : 0f, announceHit);
            if (InningManager.Server_EndIfWon()) return;
            foreach (ulong id in liveRunners) GameTips.Runner(id);
            BallManager.Server_RespawnBall();
        }

        // Two runners can end up with the same base if the first leaves it and comes back.
        // It belongs to him, and the one behind goes back one.
        private static void ResolveSharedBases()
        {
            int limit = 4;
            foreach (ulong id in GetLiveRunners())
            {
                int own = Mathf.Min(runnerLastBase[id], limit - 1);
                if (own < 1) own = 1;
                limit = own;
                if (own == runnerLastBase[id]) continue;
                runnerLastBase[id] = own;
                PlaceOnBase(id);
            }
        }

        private static void ShowOccupiedBases()
        {
            int bases = 0;
            foreach (ulong id in liveRunners)
                if (runnerLastBase.TryGetValue(id, out int last) && last > 0) bases |= 1 << (last - 1);
            if (bases == AtBatManager.Bases) return;

            AtBatManager.Bases = bases;
            AtBatManager.Server_Resend();
        }

        // Whoever takes another position gives up their base, also if they never went to position select.
        public static void GiveUpBase(ulong clientId)
        {
            if (liveRunners.Contains(clientId)) gaveUp.Add(clientId);
        }

        // Drop runners who gave up their base or left the server. Runs every tick so stale entries don't pile up
        // outside the InPlay window.
        private static void PruneMissingRunners()
        {
            // A batter who gave up their position while their ball was in the air isn't running any more.
            if (airborneBatterId != BatterManager.CurrentBatterClientId) airborneBatterId = ulong.MaxValue;

            foreach (ulong id in liveRunners)
                if (PuckPlayers.ByClientId(id)?.PlayerBody == null) gaveUp.Add(id);

            foreach (ulong id in gaveUp.ToArray())
            {
                if (!liveRunners.Contains(id)) return; // the one before was the third out
                // Position select is no way around an out. While the ball is in the air nothing counts yet.
                bool stillHere = PuckPlayers.ByClientId(id) != null;
                if (stillHere && FoulDetector.BallInPlay) continue;
                if (stillHere && GameStateManager.CurrentState == BaseballState.InPlay)
                {
                    RecordOut(id, News.LeftTheField);
                    continue;
                }
                Forget(id);
                Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: pruned missing runner id:{id}");
            }
        }

        // ── Results ──────────────────────────────────────────────────────────

        private static void Score(ulong id, bool walkedIn = false, bool announce = true)
        {
            var player = PuckPlayers.ByClientId(id);
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: id:{id} scores");
            if (announce) PlayNews.Send(News.Run, id, walkedIn ? 1 : 0);
            TrackBatterResult(id, 0);
            BotAIManager.StopRunnerMovement(id);
            Forget(id);
            runsThisPlay++;
            lastEventTime = Time.time;
            InningManager.Server_AddRun();

            if (player != null) SendToBench(id);
        }

        // atBase: where it happened, or the one he belongs to
        private static void RecordOut(ulong runnerId, News how, int atBase = 0)
        {
            bool forced = forcedRunners.ContainsKey(runnerId);
            int origin = baseAtPitch.TryGetValue(runnerId, out int b) ? b : runnerLastBase[runnerId];
            bool isBatter = runnerId == pendingBatterRunnerId;

            BotAIManager.StopRunnerMovement(runnerId);
            Forget(runnerId);

            // The runners in front of him no longer have to run.
            foreach (ulong id in forcedRunners.Keys.ToArray())
                if (baseAtPitch.TryGetValue(id, out int ahead) && ahead > origin)
                    forcedRunners.Remove(id);

            PlayNews.Send(how, runnerId, atBase);
            BaseballResultSplash.Broadcast(BaseballResultSplashType.Out);
            BaseballAudioManager.PlayOut();
            lastOutTime = lastEventTime = Time.time;

            // A batter who is put out after reaching a base still has the hit, which comes at the end of the play.
            if (isBatter && pendingBatterResultBase < 1) SceneServer.Remember(runnerId, BaseballResultSplashType.Out);

            // The batter only reached because another runner was forced out: not a hit.
            if (forced && !isBatter && pendingBatterRunnerId != ulong.MaxValue)
            {
                SceneServer.CountAtBat(pendingBatterRunnerId, hit: false);
                ClearPendingBatterResult();
            }

            bool endsHalf = InningManager.Outs + 1 >= 3;
            if (endsHalf)
            {
                if (forced && runsThisPlay > 0)
                {
                    InningManager.Server_CancelRuns(runsThisPlay);
                    PlayNews.Send(News.RunsTakenBack, detail: runsThisPlay);
                }
                FlushPendingBatterResult(HIT_AFTER_OUT_DELAY);
            }
            InningManager.Server_AddOut();

            // At the third out InningManager.AdvanceHalfInning → ClearBases benches everyone.
            if (!endsHalf) SendToBench(runnerId);
        }

        // Lineup-exhaustion bailout: short rosters (HCBB-style with only
        // pitcher + 3 OFs) can hit a state where every batter is on base and
        // there's no one left to take the box. BatterManager calls this on
        // the next-in-order runner to drop their base claim so they can
        // re-enter the batter's box. Silent — no chat / no out / no result
        // splash; this is a mechanical cycle, not a play.
        private static void RecycleRunnerAsBatter(ulong runnerId)
        {
            if (!liveRunners.Contains(runnerId)) return;
            Forget(runnerId);
            // Safe no-op if the runner has no tossed-stick state. Skipping it
            // would leave a runner-from-a-fair-hit holding their tossed stick
            // when they step back into the batter's box.
            BatterManager.RestoreStickForPlayerId(runnerId);
            BotAIManager.StopRunnerMovement(runnerId);
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: id:{runnerId} recycled to batter (lineup exhausted)");
        }

        private static void TrackBatterResult(ulong runnerId, int baseIdx)
        {
            if (runnerId != pendingBatterRunnerId) return;

            if (baseIdx == 0)
            {
                pendingBatterScored = true;
                return;
            }

            if (baseIdx > pendingBatterResultBase)
                pendingBatterResultBase = baseIdx;
        }

        private static void FlushPendingBatterResult(float audioDelaySeconds = 0f, bool announce = true)
        {
            if (pendingBatterRunnerId == ulong.MaxValue) return;

            int bases = pendingBatterScored ? 4 : pendingBatterResultBase;
            if (bases >= 1)
            {
                BaseballResultSplash.Broadcast(HitSplashes[bases - 1], audioDelaySeconds);
                SceneServer.Remember(pendingBatterRunnerId, HitSplashes[bases - 1]);
                if (announce) PlayNews.Send(News.Hit, pendingBatterRunnerId, bases);
                InningManager.Server_AddHit();
            }

            ClearPendingBatterResult();
        }

        private static readonly BaseballResultSplashType[] HitSplashes =
        {
            BaseballResultSplashType.Single, BaseballResultSplashType.Double,
            BaseballResultSplashType.Triple, BaseballResultSplashType.HomeRun,
        };

        private static void ClearPendingBatterResult()
        {
            pendingBatterRunnerId = ulong.MaxValue;
            pendingBatterResultBase = -1;
            pendingBatterScored = false;
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);

        private static bool Touches(Vector3 pos, int baseIdx) =>
            Vector3.Distance(pos, Bases[baseIdx]) <= BASE_RADIUS;

        private static bool TryGetPosition(ulong id, out Vector3 pos)
        {
            var body = gaveUp.Contains(id) ? null : PuckPlayers.ByClientId(id)?.PlayerBody;
            pos = body != null ? body.transform.position : Vector3.zero;
            return body != null;
        }

        private static Vector3 GetVelocity(ulong id)
        {
            var rb = PuckPlayers.ByClientId(id)?.PlayerBody?.Rigidbody;
            return rb != null && !rb.isKinematic ? Flat(rb.linearVelocity) : Vector3.zero;
        }

        // A fielder has the ball at this base, or has thrown it there. A hit that comes past, or bounces off
        // somebody, gets nobody out.
        private static bool DefencePlaysBase(int baseIdx) =>
            BallAtBase(baseIdx) && (BallManager.WasThrown || DefenceHasBall());

        private static bool BallAtBase(int baseIdx) =>
            BallManager.CurrentBall != null
            && BallManager.PuckLastTouchedByTeam == InningManager.FieldingTeam
            && Touches(BallManager.GetBallPosition(), baseIdx);

        // Under control: a slow ball with a fielder next to it.
        public static bool DefenceHasBall()
        {
            var ball = BallManager.CurrentBall;
            if (ball?.Rigidbody == null || BallManager.PuckLastTouchedByTeam != InningManager.FieldingTeam) return false;
            if (!ball.Rigidbody.isKinematic && ball.Rigidbody.linearVelocity.magnitude > CONTROL_SPEED) return false;

            return IsFielderNear(ball.transform.position);
        }

        public static bool IsFielderNear(Vector3 pos) =>
            PuckPlayers.All.Any(p => p?.PlayerBody != null
                && p.Team == InningManager.FieldingTeam
                && Vector3.Distance(p.PlayerBody.transform.position, pos) <= FIELDER_REACH);

        private static void PlaceOnBase(ulong id)
        {
            var body = PuckPlayers.ByClientId(id)?.PlayerBody;
            if (body == null || gaveUp.Contains(id)) return;
            BotAIManager.StopRunnerMovement(id);
            offBase.Remove(id);
            int own = runnerLastBase[id];
            Vector3 towardsNext = Flat(Bases[(own + 1) % 4] - Bases[own]);
            body.Server_Teleport(Bases[own], Quaternion.LookRotation(towardsNext));
        }

        private static void SendToBench(ulong id)
        {
            try
            {
                var player = PuckPlayers.ByClientId(id);
                if (player != null) BatterManager.TeleportToBench(player);
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseRunnerTracker: could not bench id:{id}: {ex.Message}");
            }
        }
    }
}

#endif

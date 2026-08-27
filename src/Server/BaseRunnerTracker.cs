#if !CLIENT_BUILD
using System.Collections.Generic;
using System.Linq;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-side base runner tracker.
    // Maintains a set of live runners (players who have left home on a fair hit or walk).
    // Tracks their circuit progress, force obligations, and resolves force/tag outs during InPlay.
    public class BaseRunnerTracker : MonoBehaviour
    {
        // ── Base positions (bag locations, not fielder spawns) ────────────────
        private static readonly Vector3 PosHome = new Vector3( -0.257f, 0.150f,  0.253f);
        private static readonly Vector3 Pos1B   = new Vector3( -0.665f, 0.150f, 26.530f);
        private static readonly Vector3 Pos2B   = new Vector3(-27.081f, 0.150f, 27.071f);
        private static readonly Vector3 Pos3B   = new Vector3(-26.526f, 0.150f,  0.674f);

        private static readonly Vector3[] Bases     = { PosHome, Pos1B, Pos2B, Pos3B };
        private static readonly string[]  BaseNames = { "Home", "1B", "2B", "3B" };

        private const float BASE_RADIUS = 2.5f; // touching a base
        private const float TAG_RADIUS  = 2.0f; // ball-to-runner body for tag out

        // ── Runner state ─────────────────────────────────────────────────────
        // Players explicitly registered as live runners (fair hit or walk batter)
        private static readonly HashSet<ulong>         liveRunners    = new HashSet<ulong>();
        // Last base each runner safely touched (0=just left home, 1=1B, 2=2B, 3=3B)
        private static readonly Dictionary<ulong, int> runnerLastBase = new Dictionary<ulong, int>();
        // Runner → base they are forced to reach (computed when batter is registered)
        private static readonly Dictionary<ulong, int> forcedRunners  = new Dictionary<ulong, int>();
        private static ulong pendingBatterRunnerId = ulong.MaxValue;
        private static int pendingBatterResultBase = -1;
        private static bool pendingBatterScored;

        private static BaseRunnerTracker instance;
        private static bool initialized = false;

        private float checkTimer    = 0f;
        private float settledTimer  = 0f;
        private const float CHECK_INTERVAL   = 0.1f;
        private const float SETTLED_REQUIRED = 1.5f; // seconds all runners must be on bases to end play
        // When a runner-out and a batter-advance fire on the same play, the out
        // announcer hits the serial channel and the hit announcer hits the SFX
        // channel — without an offset they layer and sound terrible. ~1.2s lines
        // up with typical "youreout" clip length so the hit lands cleanly after.
        private const float HIT_AFTER_OUT_DELAY = 1.2f;

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;

            var go = new GameObject("BaseballBaseRunnerTracker");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BaseRunnerTracker>();

            EventManager.AddEventListener(
                "Event_Everyone_OnGameStateChanged", OnPhaseChanged);

            // Wire the Shared/ServerHooks indirection so shared-folder callers
            // (BatterManager, InningManager) can query/clear runners without
            // referencing the server-only BaseRunnerTracker symbol directly.
            ServerHooks.IsLiveRunner          = id => liveRunners.Contains(id);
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
                EventManager.RemoveEventListener(
                    "Event_Everyone_OnGameStateChanged", OnPhaseChanged);
            }
            catch { }

            ServerHooks.IsLiveRunner          = _ => false;
            ServerHooks.ClearBases            = () => { };
            ServerHooks.RecycleRunnerAsBatter = _ => { };

            ClearBases();

            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }

            initialized = false;
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker shutdown");
        }

        private static void OnPhaseChanged(Dictionary<string, object> msg)
        {
            if (!PuckApiCompat.TryGetGamePhaseChange(msg, out _, out var phase)) return;
            if (phase == GamePhase.FaceOff || phase == GamePhase.Warmup)
                ClearBases();
        }

        public static void ClearBases()
        {
            BotAIManager.ClearAllRunnerMovement();
            BatterManager.RestoreAllTossedSticks();

            // Send any remaining live runners back to their bench before clearing.
            var pm = PlayerManager.Instance;
            if (pm != null && liveRunners.Count > 0)
            {
                foreach (ulong id in liveRunners.ToList())
                {
                    try
                    {
                        var player = pm.GetPlayerByClientId(id);
                        if (player == null) continue;
                        var pos   = PositionManager.GetPositionForPlayer(player);
                        var bench = SpawnPointManager.GetBenchPosition(player.Team, SpawnPointManager.GetBenchIndexForPosition(pos));
                        if (bench != Vector3.zero) BatterManager.SendPlayerToBench(player, bench);
                    }
                    catch { }
                }
            }

            liveRunners.Clear();
            runnerLastBase.Clear();
            forcedRunners.Clear();
            ClearPendingBatterResult();
            if (instance != null) instance.settledTimer = 0f;
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: bases cleared");
        }

        // ── Public API ───────────────────────────────────────────────────────

        // Called when a batter earns a fair hit or walk — they become a live base runner.
        // Computes which existing runners are now forced based on current base occupancy.
        public static void RegisterBatterAsRunner(ulong batterId)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            liveRunners.Add(batterId);
            runnerLastBase[batterId] = 0; // just left home plate
            forcedRunners[batterId]  = 1; // batter always forced to 1B
            pendingBatterRunnerId = batterId;
            pendingBatterResultBase = -1;
            pendingBatterScored = false;

            // Find who is currently occupying each base to cascade forced advances
            ulong runner1B = 0, runner2B = 0, runner3B = 0;
            bool  has1B    = false, has2B = false, has3B = false;

            foreach (ulong id in liveRunners)
            {
                if (id == batterId) continue;
                if (!runnerLastBase.TryGetValue(id, out int b)) continue;
                if      (b == 1 && !has1B) { runner1B = id; has1B = true; }
                else if (b == 2 && !has2B) { runner2B = id; has2B = true; }
                else if (b == 3 && !has3B) { runner3B = id; has3B = true; }
            }

            if (has1B)
            {
                forcedRunners[runner1B] = 2;
                if (has2B)
                {
                    forcedRunners[runner2B] = 3;
                    if (has3B)
                        forcedRunners[runner3B] = 0; // forced to score
                }
            }

            string forcedLog = string.Join(", ",
                forcedRunners.Select(kv => $"id:{kv.Key}→{BaseNames[kv.Value]}"));
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: id:{batterId} registered. Forced: [{forcedLog}]");
        }

        public static bool IsLiveRunner(ulong clientId) => liveRunners.Contains(clientId);

        public static List<ulong> GetLiveRunners() => new List<ulong>(liveRunners);

        public static bool TryGetRunnerLastBase(ulong clientId, out int baseIdx) =>
            runnerLastBase.TryGetValue(clientId, out baseIdx);

        public static bool TryGetForcedBase(ulong clientId, out int baseIdx) =>
            forcedRunners.TryGetValue(clientId, out baseIdx);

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

        // Returns a snapshot of forced runner assignments: runner clientId → target base index (0-3)
        public static Dictionary<ulong, int> GetForcedRunners() =>
            new Dictionary<ulong, int>(forcedRunners);

        // Walk handling: teleport every forced runner (the new batter on 1B and any
        // cascading runners) directly to their forced base. Runners forced home score
        // immediately. Clears the forced obligation and updates runnerLastBase so the
        // base-touching pass doesn't re-process them.
        public static void TeleportForcedRunnersToBases()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            var pm = PlayerManager.Instance;
            if (pm == null) return;

            // Vacate the highest-occupied base first so two runners don't briefly share
            // one base during the cascade. Sort: 3B → 2B → 1B → batter (forced→1).
            // Scoring (target=0) maps to the highest sort key so it runs first.
            var snapshot = new List<KeyValuePair<ulong, int>>(forcedRunners);
            snapshot.Sort((a, b) =>
            {
                int aKey = a.Value == 0 ? 100 : a.Value;
                int bKey = b.Value == 0 ? 100 : b.Value;
                return bKey.CompareTo(aKey);
            });

            foreach (var kvp in snapshot)
            {
                ulong runnerId = kvp.Key;
                int targetBase = kvp.Value;

                var player = pm.GetPlayerByClientId(runnerId);
                if (player == null) continue;

                Vector3 basePos = Bases[targetBase];

                BotAIManager.StopRunnerMovement(runnerId, brake: false);

                if (player.PlayerBody != null)
                {
                    Quaternion rot = player.PlayerBody.transform.rotation;
                    player.PlayerBody.Server_Teleport(basePos, rot);
                }

                runnerLastBase[runnerId] = targetBase;
                forcedRunners.Remove(runnerId);

                if (targetBase == 0)
                {
                    string username = player.Username.Value.ToString();
                    Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: id:{runnerId} walked in to score");
                    GameChat.Send($"[RUN] {username} walked in!");
                    InningManager.Server_AddRun();
                    liveRunners.Remove(runnerId);
                    runnerLastBase.Remove(runnerId);

                    var benchPos = PositionManager.GetPositionForPlayer(player);
                    int benchIdx = SpawnPointManager.GetBenchIndexForPosition(benchPos);
                    Vector3 bench = SpawnPointManager.GetBenchPosition(InningManager.BattingTeam, benchIdx);
                    if (bench != Vector3.zero)
                        BatterManager.SendPlayerToBench(player, bench);
                    BatterManager.KeepPlayerSticklessOnBench(runnerId);
                }
                else
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: id:{runnerId} walked to {BaseNames[targetBase]}");
                    GameChat.Send($"[BASE] {player.Username.Value} walked to {BaseNames[targetBase]}");
                }
            }

            // Walks aren't hits — clear the pending batter splash that
            // RegisterBatterAsRunner set up. Otherwise a subsequent play's
            // FlushPendingBatterResult would broadcast a stale "Single" for
            // the walked batter.
            ClearPendingBatterResult();
        }

        // Drop runners whose player or body has disappeared. Runs every tick so stale
        // entries don't pile up outside the InPlay window.
        private static void PruneDisconnectedRunners()
        {
            if (liveRunners.Count == 0) return;
            var pm = PlayerManager.Instance;
            if (pm == null) return;

            List<ulong> stale = null;
            foreach (ulong id in liveRunners)
            {
                var player = pm.GetPlayerByClientId(id);
                if (player?.PlayerBody == null)
                    (stale ?? (stale = new List<ulong>())).Add(id);
            }

            if (stale == null) return;

            foreach (ulong id in stale)
            {
                liveRunners.Remove(id);
                runnerLastBase.Remove(id);
                forcedRunners.Remove(id);
                Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: pruned disconnected runner id:{id}");
            }
        }

        // Returns true when every live runner is standing on the base they last touched.
        private static bool AllRunnersOnBase()
        {
            var pm = PlayerManager.Instance;
            if (pm == null) return false;

            foreach (ulong id in liveRunners)
            {
                var player = pm.GetPlayerByClientId(id);
                if (player?.PlayerBody == null) continue;
                runnerLastBase.TryGetValue(id, out int baseIdx);
                if (Vector3.Distance(player.PlayerBody.transform.position, Bases[baseIdx]) > BASE_RADIUS)
                    return false;
            }

            return true;
        }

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
            }
            return sb.ToString();
        }

        // ── Per-frame checks ─────────────────────────────────────────────────

        private void Update()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            checkTimer += Time.deltaTime;
            if (checkTimer < CHECK_INTERVAL) return;
            checkTimer = 0f;

            PruneDisconnectedRunners();

            bool inPlay = GameStateManager.CurrentState == BaseballState.InPlay;

            // Advancing bases requires a live ball. Outside InPlay (PrePitch /
            // Pitching) a runner who wanders off the bag can't claim the next
            // base — stealing is disallowed. Walks bypass this by teleporting
            // through TeleportForcedRunnersToBases.
            if (liveRunners.Count > 0 && inPlay)
                CheckBaseTouching();

            // Pickoff at base: enforced in any state so a runner who leaves the
            // bag during PrePitch/Pitching is at risk if a fielder brings the
            // ball to that bag.
            if (liveRunners.Count > 0)
                CheckPickoffOuts();

            if (!inPlay)
            {
                settledTimer = 0f;
                return;
            }

            CheckForceOuts();
            CheckTagOuts();

            // All runners scored or put out — play over immediately
            if (liveRunners.Count == 0)
            {
                settledTimer = 0f;
                GameStateManager.TransitionTo(BaseballState.PlayDead);
                FlushPendingBatterResult();
                BallManager.Server_RespawnBall();
                return;
            }

            // All remaining runners are safely standing on bases — end play after settle time
            if (AllRunnersOnBase())
            {
                settledTimer += CHECK_INTERVAL;
                if (settledTimer >= SETTLED_REQUIRED)
                {
                    settledTimer = 0f;
                    SnapNonForcedRunnersToBase();
                    Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: all runners settled, ending play");
                    GameStateManager.TransitionTo(BaseballState.PlayDead);
                    FlushPendingBatterResult();
                    BallManager.Server_RespawnBall();
                }
            }
            else
            {
                settledTimer = 0f;
            }
        }

        private static void CheckBaseTouching()
        {
            var pm = PlayerManager.Instance;
            if (pm == null) return;

            // Wii Baseball has no stealing — advances only count during InPlay.
            // The exception is a forced runner whose force target matches the next
            // base: the walked batter (and any cascade-forced runners) must still be
            // allowed to walk to their forced base during PrePitch so the walk
            // resolves cleanly.
            bool inPlay = GameStateManager.CurrentState == BaseballState.InPlay;

            foreach (ulong id in liveRunners.ToArray())
            {
                var player = pm.GetPlayerByClientId(id);
                if (player?.PlayerBody == null) continue;

                Vector3 pos = player.PlayerBody.transform.position;
                runnerLastBase.TryGetValue(id, out int current);
                int next = (current + 1) % 4;

                if (Vector3.Distance(pos, Bases[next]) > BASE_RADIUS) continue;
                if (IsBaseOccupiedByOtherRunner(id, next, pm)) continue;

                bool forcedHere = forcedRunners.TryGetValue(id, out int forcedTarget)
                                  && forcedTarget == next;
                if (!inPlay && !forcedHere) continue;

                runnerLastBase[id] = next;
                forcedRunners.Remove(id); // arrived safely — force obligation fulfilled
                TrackBatterResult(id, next);

                if (next == 0)
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: id:{id} scores!");
                    GameChat.Send($"[RUN] {player.Username.Value} scores!");
                    InningManager.Server_AddRun();
                    BotAIManager.StopRunnerMovement(id, brake: false);
                    liveRunners.Remove(id);
                    runnerLastBase.Remove(id);
                    // Send runner back to bench so they aren't frozen at home plate
                    var scoredPos = PositionManager.GetPositionForPlayer(player);
                    int benchIdx  = SpawnPointManager.GetBenchIndexForPosition(scoredPos);
                    Vector3 bench = SpawnPointManager.GetBenchPosition(InningManager.BattingTeam, benchIdx);
                    if (bench != Vector3.zero)
                        BatterManager.SendPlayerToBench(player, bench);
                    BatterManager.KeepPlayerSticklessOnBench(id);
                }
                else
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: id:{id} on {BaseNames[next]}");
                    GameChat.Send($"[BASE] {player.Username.Value} on {BaseNames[next]}");
                }
            }
        }

        private static bool IsBaseOccupiedByOtherRunner(ulong runnerId, int baseIdx, PlayerManager pm)
        {
            if (baseIdx == 0) return false; // home is crossed, not held like an occupied base

            Vector3 basePos = Bases[baseIdx];
            foreach (ulong otherId in liveRunners)
            {
                if (otherId == runnerId) continue;
                if (!runnerLastBase.TryGetValue(otherId, out int otherBase)) continue;
                if (otherBase != baseIdx) continue;

                var other = pm.GetPlayerByClientId(otherId);
                if (other?.PlayerBody == null) continue;
                if (Vector3.Distance(other.PlayerBody.transform.position, basePos) <= BASE_RADIUS)
                    return true;
            }

            return false;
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

        private static void FlushPendingBatterResult(float audioDelaySeconds = 0f)
        {
            if (pendingBatterRunnerId == ulong.MaxValue) return;

            if (pendingBatterScored)
            {
                BaseballResultSplash.Broadcast(BaseballResultSplashType.HomeRun, audioDelaySeconds);
            }
            else
            {
                switch (pendingBatterResultBase)
                {
                    case 1:
                        BaseballResultSplash.Broadcast(BaseballResultSplashType.Single, audioDelaySeconds);
                        break;
                    case 2:
                        BaseballResultSplash.Broadcast(BaseballResultSplashType.Double, audioDelaySeconds);
                        break;
                    case 3:
                        BaseballResultSplash.Broadcast(BaseballResultSplashType.Triple, audioDelaySeconds);
                        break;
                }
            }

            ClearPendingBatterResult();
        }

        // Snap any live, non-forced runner whose body is off their last-touched
        // base back onto the bag when a play ends. Prevents mid-run runners from
        // getting frozen between bases by the BotAIManager runner lock.
        private static void SnapNonForcedRunnersToBase()
        {
            var pm = PlayerManager.Instance;
            if (pm == null) return;

            foreach (ulong id in liveRunners)
            {
                if (forcedRunners.ContainsKey(id)) continue;
                var player = pm.GetPlayerByClientId(id);
                if (player?.PlayerBody == null) continue;
                if (!runnerLastBase.TryGetValue(id, out int baseIdx)) continue;

                Vector3 basePos = Bases[baseIdx];
                Vector3 current = player.PlayerBody.transform.position;
                if (Vector3.Distance(current, basePos) <= BASE_RADIUS) continue;

                // Preserve current Y so we don't fling the body through the ground.
                player.PlayerBody.transform.position = new Vector3(basePos.x, current.y, basePos.z);
                var rb = player.PlayerBody.Rigidbody;
                if (rb != null)
                {
                    rb.linearVelocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
            }
        }

        private static void ClearPendingBatterResult()
        {
            pendingBatterRunnerId = ulong.MaxValue;
            pendingBatterResultBase = -1;
            pendingBatterScored = false;
        }

        private static void CheckForceOuts()
        {
            if (forcedRunners.Count == 0) return;

            var ball = BallManager.CurrentBall;
            if (ball == null) return;
            if (BallManager.PuckLastTouchedByTeam != InningManager.FieldingTeam) return;

            Vector3 ballPos = ball.transform.position;

            for (int baseIdx = 0; baseIdx <= 3; baseIdx++)
            {
                if (Vector3.Distance(ballPos, Bases[baseIdx]) > BASE_RADIUS) continue;

                foreach (var kvp in forcedRunners.ToArray())
                {
                    if (kvp.Value != baseIdx) continue;

                    ulong runnerId = kvp.Key;
                    runnerLastBase.TryGetValue(runnerId, out int runnerBase);
                    if (baseIdx != 0 && runnerBase >= baseIdx) continue; // already safe at or past this base

                    var pm   = PlayerManager.Instance;
                    string name = pm?.GetPlayerByClientId(runnerId)?.Username.Value.ToString()
                                  ?? $"id:{runnerId}";
                    RecordOut(runnerId, $"force out at {BaseNames[baseIdx]}: {name}");
                    return; // one out per tick — let the play resolve before checking again
                }
            }
        }

        private static void CheckTagOuts()
        {
            if (liveRunners.Count == 0) return;

            var ball = BallManager.CurrentBall;
            if (ball == null) return;
            if (BallManager.PuckLastTouchedByTeam != InningManager.FieldingTeam) return;

            Vector3 ballPos = ball.transform.position;
            var pm = PlayerManager.Instance;
            if (pm == null) return;

            foreach (ulong id in liveRunners.ToArray())
            {
                if (forcedRunners.ContainsKey(id)) continue; // forced runners use force-out path

                var player = pm.GetPlayerByClientId(id);
                if (player?.PlayerBody == null) continue;

                Vector3 runnerPos = player.PlayerBody.transform.position;
                if (Vector3.Distance(ballPos, runnerPos) > TAG_RADIUS) continue;

                // Runner is safe if standing on their current base
                runnerLastBase.TryGetValue(id, out int currentBase);
                if (Vector3.Distance(runnerPos, Bases[currentBase]) <= BASE_RADIUS) continue;

                RecordOut(id, $"tag out: {player.Username.Value}");
                return; // one out per tick — let the play resolve before checking again
            }
        }

        // Pickoff: a runner who has stepped off their last-touched base is out
        // when a fielding-team player brings the ball to that base. This is the
        // "you have to go back to your bag" rule that makes stealing risky.
        private static void CheckPickoffOuts()
        {
            var ball = BallManager.CurrentBall;
            if (ball == null) return;
            if (BallManager.PuckLastTouchedByTeam != InningManager.FieldingTeam) return;

            Vector3 ballPos = ball.transform.position;
            var pm = PlayerManager.Instance;
            if (pm == null) return;

            foreach (ulong id in liveRunners.ToArray())
            {
                if (forcedRunners.ContainsKey(id)) continue; // forced runners handled by force-out path
                if (!runnerLastBase.TryGetValue(id, out int baseIdx)) continue;
                if (baseIdx == 0) continue; // already scored at home; nothing to pick off

                if (Vector3.Distance(ballPos, Bases[baseIdx]) > BASE_RADIUS) continue;

                var player = pm.GetPlayerByClientId(id);
                if (player?.PlayerBody == null) continue;
                if (Vector3.Distance(player.PlayerBody.transform.position, Bases[baseIdx]) <= BASE_RADIUS) continue;

                RecordOut(id, $"picked off at {BaseNames[baseIdx]}: {player.Username.Value}");
                return; // one out per tick — let the play resolve before checking again
            }
        }

        // Tag-up enforcement: called by AtBatManager on a caught fly. Any live
        // runner who is not standing on their last-touched base is doubled off.
        // Records outs without transitioning state — the caller drives the play
        // back to PrePitch once outs are tallied.
        public static void EnforceTagUp(string reason)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (liveRunners.Count == 0) return;

            var pm = PlayerManager.Instance;
            if (pm == null) return;

            foreach (ulong id in liveRunners.ToArray())
            {
                if (!liveRunners.Contains(id)) continue; // half-inning may have ended mid-loop
                if (!runnerLastBase.TryGetValue(id, out int baseIdx)) continue;

                var player = pm.GetPlayerByClientId(id);
                if (player?.PlayerBody == null) continue;

                if (Vector3.Distance(player.PlayerBody.transform.position, Bases[baseIdx]) <= BASE_RADIUS)
                    continue; // standing on their bag — tagged up

                string name = player.Username.Value.ToString();
                RecordOut(id, $"doubled off at {BaseNames[baseIdx]} ({reason}): {name}", transitionState: false);
            }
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
            liveRunners.Remove(runnerId);
            forcedRunners.Remove(runnerId);
            runnerLastBase.Remove(runnerId);
            // Safe no-op if the runner has no tossed-stick state. Skipping it
            // would leave a runner-from-a-fair-hit holding their tossed stick
            // when they step back into the batter's box.
            BatterManager.RestoreStickForPlayerId(runnerId);
            BotAIManager.StopRunnerMovement(runnerId, brake: false);
            // Recompute the force chain: removing a runner from the bases can
            // un-force the runners behind them (e.g. 1B empties → runner on
            // 2B is no longer forced). Without this, CheckForceOuts could
            // record a phantom force-out against a runner whose forced-target
            // base is now unreachable in the chain.
            RecomputeForcedRunners();
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: id:{runnerId} recycled to batter (lineup exhausted)");
        }

        // A runner on base N is forced iff every base 1..N is occupied — the
        // chain back to home plate (where the next batter stands) must be
        // unbroken. Called after RecycleRunnerAsBatter so the remaining
        // runners' forced state matches reality. RegisterBatterAsRunner does
        // its own rebuild on the next walk/fair-hit, so this only has to
        // bridge the window between recycle and that next event.
        private static void RecomputeForcedRunners()
        {
            ulong? base1Id = null, base2Id = null, base3Id = null;
            foreach (var kvp in runnerLastBase)
            {
                if (!liveRunners.Contains(kvp.Key)) continue;
                switch (kvp.Value)
                {
                    case 1: base1Id = kvp.Key; break;
                    case 2: base2Id = kvp.Key; break;
                    case 3: base3Id = kvp.Key; break;
                }
            }

            forcedRunners.Clear();
            if (base1Id.HasValue)
                forcedRunners[base1Id.Value] = 2;
            if (base1Id.HasValue && base2Id.HasValue)
                forcedRunners[base2Id.Value] = 3;
            if (base1Id.HasValue && base2Id.HasValue && base3Id.HasValue)
                forcedRunners[base3Id.Value] = 0; // home
        }

        private static void RecordOut(ulong runnerId, string reason, bool transitionState = true)
        {
            liveRunners.Remove(runnerId);
            forcedRunners.Remove(runnerId);
            runnerLastBase.Remove(runnerId);
            BatterManager.RestoreStickForPlayerId(runnerId);
            BotAIManager.StopRunnerMovement(runnerId, brake: true);

            GameChat.Send($"[OUT] {reason}");
            BaseballResultSplash.Broadcast(BaseballResultSplashType.Out);
            Debug.Log($"[{Plugin.MOD_NAME}] BaseRunnerTracker: {reason}");
            BaseballAudioManager.PlayOut();

            bool endsHalf = InningManager.Outs + 1 >= 3;
            if (endsHalf)
                FlushPendingBatterResult(HIT_AFTER_OUT_DELAY);
            InningManager.Server_AddOut();

            if (!endsHalf)
            {
                // Send the retired runner to their bench slot.
                try
                {
                    var pm     = PlayerManager.Instance;
                    var player = pm?.GetPlayerByClientId(runnerId);
                    if (player != null)
                    {
                        var pos   = PositionManager.GetPositionForPlayer(player);
                        var bench = SpawnPointManager.GetBenchPosition(player.Team, SpawnPointManager.GetBenchIndexForPosition(pos));
                        if (bench != Vector3.zero) BatterManager.SendPlayerToBench(player, bench);
                    }
                }
                catch { }

                // Caller (EnforceTagUp) tallies several outs in one pass and
                // drives the state change itself. Returning before the snap is
                // required: snapping mid-loop would put runners the tag-up check
                // hasn't reached yet back on their bags, so they'd read as
                // tagged up and escape being doubled off.
                if (!transitionState) return;

                SnapNonForcedRunnersToBase();
                GameStateManager.TransitionTo(BaseballState.PlayDead);
                FlushPendingBatterResult(HIT_AFTER_OUT_DELAY);
                BallManager.Server_RespawnBall();
            }
            // If endsHalf, InningManager.AdvanceHalfInning → ClearBases benches remaining runners
        }
    }
}

#endif

#if !CLIENT_BUILD
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Records the pitcher's full body + stick motion and replays it on the bot pitcher
    // so it looks like a ghost of the human player is pitching.
    // The ball is NOT driven directly — the stick hits it naturally through physics.
    public class PitchRecorder : MonoBehaviour
    {
        private static PitchRecorder instance;
        private static bool initialized = false;

        public static bool IsRecording { get; private set; } = false;
        public static bool IsPlaying   { get; private set; } = false;
        public static bool HasRecordings => sequences.Count > 0;
        public static ulong RecordingPitcherClientId { get; private set; } = ulong.MaxValue;
        public static ulong PlaybackPitcherClientId  { get; private set; } = ulong.MaxValue;

        private static readonly string RecordingsDir =
            Path.Combine(Application.persistentDataPath, "pitch_recordings");

        private const float SAMPLE_INTERVAL = 1f / 20f; // 20 Hz

        private float sampleTimer   = 0f;
        private float recordingTime = 0f;

        // ── Frame format ─────────────────────────────────────────────────────

        private struct RecFrame
        {
            public float      t;
            public Vector3    bodyPos;
            public Quaternion bodyRot;
            public Vector3    stickPos;
            public Quaternion stickRot;
            public Vector3    puckPos; // for detecting the pitch-fire moment
        }

        private readonly List<RecFrame> frames = new List<RecFrame>();
        private static bool ballHit = false;

        // ── Sequence library ─────────────────────────────────────────────────

        private class PitchSequence
        {
            public RecFrame[] frames;
            public Vector3    launchVelocity;
            public float      pitchFireTime; // t offset when ball starts moving (→ OnPitchFired)
        }

        private static readonly List<PitchSequence> sequences = new List<PitchSequence>();
        private static int nextSeqIndex = 0;
        private static Coroutine playbackCoroutine = null;
        private static PlaybackState activePlaybackState = null;
        private static Rigidbody frozenPlaybackBall = null;

        private const float LAUNCH_DIST_XZ  = 0.3f;
        private static readonly Vector3 MoundXZ = new Vector3(-13.576f, 0f, 13.581f);
        // Where a ball rests on the mound. A little lower, and the ground kicks it up as it is pitched.
        private static readonly Vector3 MoundBallPosition = new Vector3(-13.576f, 0.612f, 13.581f);
        private const float LAUNCH_VELOCITY_WINDOW = 0.25f;
        private const float MIN_LAUNCH_ASSIST_SPEED = 5f;

        private struct BehaviourState
        {
            public Behaviour behaviour;
            public bool enabled;
        }

        private struct IgnoredCollisionPair
        {
            public Collider a;
            public Collider b;
        }

        private class PlaybackState
        {
            public Rigidbody bodyRigidbody;
            public Rigidbody stickRigidbody;
            public Rigidbody ballRigidbody;
            public CollisionDetectionMode stickCollisionMode;
            public CollisionDetectionMode ballCollisionMode;
            public readonly List<BehaviourState> behaviours = new List<BehaviourState>();
            private readonly List<IgnoredCollisionPair> ignoredCollisionPairs = new List<IgnoredCollisionPair>();
            private bool restored;

            public PlaybackState(PlayerBody body, Stick stick, Puck ball)
            {
                bodyRigidbody = body?.Rigidbody;
                stickRigidbody = stick?.Rigidbody;
                ballRigidbody = ball?.Rigidbody;
                stickCollisionMode = stickRigidbody != null
                    ? stickRigidbody.collisionDetectionMode
                    : CollisionDetectionMode.Discrete;
                ballCollisionMode = ballRigidbody != null
                    ? ballRigidbody.collisionDetectionMode
                    : CollisionDetectionMode.Discrete;
            }

            public void Restore()
            {
                if (restored) return;
                restored = true;

                if (bodyRigidbody != null)
                {
                    bodyRigidbody.isKinematic = false;
                    bodyRigidbody.linearVelocity = Vector3.zero;
                    bodyRigidbody.angularVelocity = Vector3.zero;
                }

                if (stickRigidbody != null)
                {
                    stickRigidbody.collisionDetectionMode = stickCollisionMode;
                    stickRigidbody.isKinematic = false;
                    stickRigidbody.linearVelocity = Vector3.zero;
                    stickRigidbody.angularVelocity = Vector3.zero;
                }

                if (ballRigidbody != null)
                {
                    ballRigidbody.constraints = RigidbodyConstraints.None;
                    ballRigidbody.collisionDetectionMode = ballCollisionMode;
                    if (ballRigidbody.isKinematic)
                        ballRigidbody.isKinematic = false;
                }

                for (int i = 0; i < ignoredCollisionPairs.Count; i++)
                {
                    var pair = ignoredCollisionPairs[i];
                    if (pair.a != null && pair.b != null)
                        Physics.IgnoreCollision(pair.a, pair.b, false);
                }

                for (int i = 0; i < behaviours.Count; i++)
                {
                    var state = behaviours[i];
                    if (state.behaviour != null)
                        state.behaviour.enabled = state.enabled;
                }
            }

            public void IgnorePitcherBallCollisions()
            {
                if (ballRigidbody == null) return;

                Collider[] ballColliders = ballRigidbody.GetComponentsInChildren<Collider>();
                IgnoreAgainst(ballColliders, bodyRigidbody);
                IgnoreAgainst(ballColliders, stickRigidbody);
            }

            private void IgnoreAgainst(Collider[] ballColliders, Rigidbody otherRigidbody)
            {
                if (otherRigidbody == null || ballColliders == null) return;

                Collider[] otherColliders = otherRigidbody.GetComponentsInChildren<Collider>();
                for (int i = 0; i < ballColliders.Length; i++)
                {
                    Collider ballCollider = ballColliders[i];
                    if (ballCollider == null) continue;

                    for (int j = 0; j < otherColliders.Length; j++)
                    {
                        Collider otherCollider = otherColliders[j];
                        if (otherCollider == null) continue;
                        Physics.IgnoreCollision(ballCollider, otherCollider, true);
                        ignoredCollisionPairs.Add(new IgnoredCollisionPair
                        {
                            a = ballCollider,
                            b = otherCollider,
                        });
                    }
                }
            }
        }

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (initialized) return;
            var go = new GameObject("BaseballPitchRecorder");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<PitchRecorder>();
            initialized = true;
            LoadSequences();

            // Expose CancelPlayback through Shared/ServerHooks so InningManager
            // (Shared) can cancel a queued playback when the half-inning ends
            // without referencing this server-only class directly.
            ServerHooks.CancelPitchPlayback = CancelPlayback;

            Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder initialized. [ to start, ] to stop.");
        }

        public static void Shutdown()
        {
            if (!initialized) return;
            IsRecording = false;
            RecordingPitcherClientId = ulong.MaxValue;
            StopPlayback();
            sequences.Clear();
            ServerHooks.CancelPitchPlayback = _ => { };
            if (instance != null) { BaseballMode.Discard(instance.gameObject); instance = null; }
            initialized = false;
        }

        // ── Recording API ────────────────────────────────────────────────────

        public static void Server_StartRecording(ulong pitcherClientId)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (IsRecording) StopInternal(save: false);

            RecordingPitcherClientId = pitcherClientId;

            // Teleport recording player to pitcher spawn
            var pitcher = PuckPlayers.ByClientId(pitcherClientId);
            if (pitcher != null)
            {
                var pos = SpawnPointManager.GetSpawnPosition(BaseballPosition.Pitcher);
                var rot = SpawnPointManager.GetSpawnRotation(pos);
                if (pitcher.PlayerBody != null)
                {
                    if (pitcher.PlayerBody.Rigidbody != null)
                        pitcher.PlayerBody.Rigidbody.isKinematic = false;
                    if (pitcher.Stick?.Rigidbody != null)
                        pitcher.Stick.Rigidbody.isKinematic = false;
                    pitcher.PlayerBody.Server_Unfreeze();
                    pitcher.Stick?.Server_Unfreeze();
                    pitcher.PlayerBody.Server_Teleport(pos, rot);
                }
                else
                {
                    PuckApiCompat.RespawnCharacter(pitcher, pos, rot, pitcher.Role);
                }
            }

            BallManager.Server_ResetBallToMound();
            ballHit = false;

            instance.frames.Clear();
            instance.sampleTimer   = 0f;
            instance.recordingTime = 0f;
            IsRecording = true;
            Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: started for client {pitcherClientId}");
        }

        public static void Server_StopRecording()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!IsRecording) return;
            StopInternal(save: true);
        }

        // ── Playback API ─────────────────────────────────────────────────────

        // Replays body + stick on the bot pitcher so the ball gets hit naturally by physics.
        // pitcherClientId must be the bot pitcher that should act as the ghost.
        public static bool Server_PlayRecordedPitch(ulong pitcherClientId)
        {
            if (NetworkManager.Singleton?.IsServer != true) return false;
            if (sequences.Count == 0) return false;

            var pitcher = PuckPlayers.ByClientId(pitcherClientId);
            if (pitcher?.PlayerBody == null || pitcher.Stick == null) return false;

            var seq = sequences[nextSeqIndex % sequences.Count];
            nextSeqIndex = (nextSeqIndex + 1) % sequences.Count;

            StopPlayback();
            PitchingServer.LetGo();

            // Snap kinematic for the immediate teleport, then freeze with constraints so
            // the live puck scripts do not write velocity onto a kinematic body during windup.
            var ball = BallManager.CurrentBall;
            if (ball == null) BallManager.Server_ResetBallToMound();
            ball = BallManager.CurrentBall;
            Rigidbody ballRb = ball?.Rigidbody;
            if (ballRb != null)
            {
                if (!ballRb.isKinematic)
                {
                    ballRb.linearVelocity = Vector3.zero;
                    ballRb.angularVelocity = Vector3.zero;
                }
                ballRb.constraints = RigidbodyConstraints.None;
                ballRb.isKinematic = true;
                ballRb.position = MoundBallPosition;
                ballRb.isKinematic = false;
                ballRb.constraints = RigidbodyConstraints.FreezeAll;
                ballRb.linearVelocity = Vector3.zero;
                ballRb.angularVelocity = Vector3.zero;
                frozenPlaybackBall = ballRb;
            }

            IsPlaying = true;
            PlaybackPitcherClientId = pitcherClientId;
            playbackCoroutine = instance.StartCoroutine(PlaySequence(seq, pitcher));
            return true;
        }

        public static void CancelPlayback(string reason = "")
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!IsPlaying && playbackCoroutine == null && activePlaybackState == null && frozenPlaybackBall == null) return;

            string suffix = string.IsNullOrEmpty(reason) ? "" : $" ({reason})";
            Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: cancelling playback{suffix}");
            StopPlayback();
        }

        private static void StopPlayback()
        {
            if (playbackCoroutine != null && instance != null)
                instance.StopCoroutine(playbackCoroutine);
            playbackCoroutine = null;
            RestorePlaybackState();
            IsPlaying = false;
            PlaybackPitcherClientId = ulong.MaxValue;
        }

        private static void FinishPlayback()
        {
            playbackCoroutine = null;
            RestorePlaybackState();
            IsPlaying = false;
            PlaybackPitcherClientId = ulong.MaxValue;
        }

        private static void RestorePlaybackState()
        {
            if (activePlaybackState != null)
            {
                activePlaybackState.Restore();
                activePlaybackState = null;
            }

            if (frozenPlaybackBall != null)
            {
                if (frozenPlaybackBall.isKinematic)
                    frozenPlaybackBall.isKinematic = false;
                frozenPlaybackBall.constraints = RigidbodyConstraints.None;
                frozenPlaybackBall = null;
            }
        }

        private static void DisablePlaybackControllers(PlaybackState state, PlayerBody body, Stick stick)
        {
            RegisterPlaybackBehaviour(state, body);
            RegisterPlaybackBehaviour(state, body?.GetComponent<Movement>());
            RegisterPlaybackBehaviour(state, body?.GetComponent<Hover>());
            RegisterPlaybackBehaviour(state, body?.GetComponent<Skate>());
            RegisterPlaybackBehaviour(state, body?.GetComponent<KeepUpright>());
            RegisterPlaybackBehaviour(state, body?.GetComponent<VelocityLean>());
            RegisterPlaybackBehaviour(state, stick);
        }

        private static void RegisterPlaybackBehaviour(PlaybackState state, Behaviour behaviour)
        {
            if (state == null || behaviour == null) return;
            state.behaviours.Add(new BehaviourState
            {
                behaviour = behaviour,
                enabled = behaviour.enabled,
            });
            behaviour.enabled = false;
        }

        private static IEnumerator PlaySequence(PitchSequence seq, Player pitcher)
        {
            var body  = pitcher.PlayerBody;
            var stick = pitcher.Stick;

            if (body?.Rigidbody == null || stick?.Rigidbody == null)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] PitchRecorder: pitcher missing body/stick, aborting");
                StopPlayback();
                yield break;
            }

            var fs = seq.frames;
            var ballAtStart = BallManager.CurrentBall;

            var playbackState = new PlaybackState(body, stick, ballAtStart);
            activePlaybackState = playbackState;
            DisablePlaybackControllers(playbackState, body, stick);

            // Both body and stick kinematic — MovePosition/MoveRotation drives them smoothly
            // and kinematic rigidbodies still physically push non-kinematic ones (the ball).
            body.Rigidbody.isKinematic  = true;
            stick.Rigidbody.isKinematic = true;
            stick.Rigidbody.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
            if (ballAtStart?.Rigidbody != null)
                ballAtStart.Rigidbody.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;

            // Snap to sequence start
            body.Rigidbody.position  = fs[0].bodyPos;
            body.Rigidbody.rotation  = fs[0].bodyRot;
            stick.Rigidbody.position = fs[0].stickPos;
            stick.Rigidbody.rotation = fs[0].stickRot;

            bool  pitchFired  = false;
            bool  ballReleased = false;
            float elapsed = 0f;
            float duration = fs[fs.Length - 1].t;
            int frameIndex = 0;
            var fixedWait = new WaitForFixedUpdate();
            // Keep the ball fixed until fire time; the recorded launch velocity is applied explicitly.
            float ballReleaseTime = seq.pitchFireTime;

            while (elapsed <= duration)
            {
                while (frameIndex < fs.Length - 2 && elapsed >= fs[frameIndex + 1].t)
                    frameIndex++;

                var a = fs[frameIndex];
                var bFrame = fs[frameIndex + 1];
                float span  = bFrame.t - a.t;
                float alpha = span > 0f ? Mathf.Clamp01((elapsed - a.t) / span) : 1f;

                Vector3 targetBodyPos = Vector3.Lerp(a.bodyPos, bFrame.bodyPos, alpha);
                Quaternion targetBodyRot = Quaternion.Slerp(a.bodyRot, bFrame.bodyRot, alpha);
                Vector3 targetStickPos = Vector3.Lerp(a.stickPos, bFrame.stickPos, alpha);
                Quaternion targetStickRot = Quaternion.Slerp(a.stickRot, bFrame.stickRot, alpha);

                body.Rigidbody.MovePosition(targetBodyPos);
                body.Rigidbody.MoveRotation(targetBodyRot);
                stick.Rigidbody.MovePosition(targetStickPos);
                stick.Rigidbody.MoveRotation(targetStickRot);

                if (!ballReleased && elapsed >= ballReleaseTime)
                {
                    ballReleased = true;
                    var b = BallManager.CurrentBall;
                    if (b?.Rigidbody != null)
                    {
                        b.Rigidbody.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
                        b.Rigidbody.isKinematic = false;
                        b.Rigidbody.constraints = RigidbodyConstraints.None;
                        frozenPlaybackBall = null;
                        b.Rigidbody.linearVelocity = Vector3.zero;
                        b.Rigidbody.angularVelocity = Vector3.zero;
                        Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: ball released at t={elapsed:F3}, stick={stick.Rigidbody.position}, ball={b.transform.position}");
                    }
                }

                if (!pitchFired && elapsed >= seq.pitchFireTime)
                {
                    pitchFired = true;
                    var b = BallManager.CurrentBall;
                    Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: fire — stick={stick.Rigidbody.position}, ball={b?.transform.position}, ballVel={b?.Rigidbody.linearVelocity}");
                    ApplyRecordedLaunchVelocity(seq, b);
                    StrikeZone.OnPitchFired(seq.launchVelocity.magnitude);
                }

                yield return fixedWait;
                elapsed += Time.fixedDeltaTime;
            }

            // Release back to physics
            // If something went wrong and ball is still kinematic, release it
            var leftover = BallManager.CurrentBall;
            if (leftover?.Rigidbody != null)
            {
                if (leftover.Rigidbody.isKinematic)
                    leftover.Rigidbody.isKinematic = false;
                Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: playback ball final vel={leftover.Rigidbody.linearVelocity}, pos={leftover.transform.position}");
            }

            FinishPlayback();
            Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: playback finished");
        }

        private static void ApplyRecordedLaunchVelocity(PitchSequence seq, Puck ball)
        {
            if (ball == null) return;

            float recordedSpeed = seq.launchVelocity.magnitude;
            if (recordedSpeed < MIN_LAUNCH_ASSIST_SPEED) return;

            Rigidbody rb = ball.Rigidbody;
            if (rb == null) return;
            Vector3 currentVelocity = rb.linearVelocity;
            float currentSpeed = currentVelocity.magnitude;

            activePlaybackState?.IgnorePitcherBallCollisions();
            rb.isKinematic = false;
            rb.constraints = RigidbodyConstraints.None;
            rb.isKinematic = true;
            rb.position = MoundBallPosition;
            rb.rotation = Quaternion.identity;
            rb.isKinematic = false;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            rb.linearVelocity = seq.launchVelocity;
            rb.angularVelocity = Vector3.zero;
            Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: applied recorded launch velocity from {currentVelocity} ({currentSpeed:F2}) to {seq.launchVelocity} ({recordedSpeed:F2})");
        }

        // ── Recording capture ─────────────────────────────────────────────────

        private static void StopInternal(bool save)
        {
            IsRecording = false;
            ballHit = false;

            int count = instance.frames.Count;
            Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: stopped — {count} frames");
            if (save && count > 0)
            {
                SaveSequence(instance.frames);
                LoadSequences();
            }
            instance.frames.Clear();
            RecordingPitcherClientId = ulong.MaxValue;
        }

        private void Update()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!IsRecording) return;

            var pitcher = PuckPlayers.ByClientId(RecordingPitcherClientId);
            if (pitcher?.PlayerBody == null || pitcher.Stick == null) return;

            var ball = BallManager.CurrentBall;

            // Keep ball still until stick makes contact
            if (ball?.Rigidbody != null && !ballHit)
            {
                if (ball.Rigidbody.isKinematic)
                {
                    ballHit = true;
                }
                else if (ball.Rigidbody.linearVelocity.magnitude >= 2f)
                {
                    ballHit = true;   // stick just hit it — let physics run
                }
                else
                {
                    ball.Rigidbody.linearVelocity  = Vector3.zero;
                    ball.Rigidbody.angularVelocity = Vector3.zero;
                }
            }

            recordingTime += Time.deltaTime;
            sampleTimer   += Time.deltaTime;

            if (sampleTimer >= SAMPLE_INTERVAL)
            {
                sampleTimer -= SAMPLE_INTERVAL;
                frames.Add(new RecFrame
                {
                    t        = recordingTime,
                    bodyPos  = pitcher.PlayerBody.transform.position,
                    bodyRot  = pitcher.PlayerBody.transform.rotation,
                    stickPos = pitcher.Stick.transform.position,
                    stickRot = pitcher.Stick.transform.rotation,
                    puckPos  = ball != null ? ball.transform.position : Vector3.zero,
                });
            }
        }

        // ── Persistence ───────────────────────────────────────────────────────

        private static string F(float v) => v.ToString("F4", CultureInfo.InvariantCulture);

        private static void SaveSequence(List<RecFrame> frames)
        {
            try
            {
                Directory.CreateDirectory(RecordingsDir);
                int idx = Directory.GetFiles(RecordingsDir, "pitch_*.json").Length;
                string path = Path.Combine(RecordingsDir, $"pitch_{idx:D3}.json");

                var sb = new StringBuilder();
                sb.AppendLine("{\"frames\":[");
                for (int i = 0; i < frames.Count; i++)
                {
                    var f = frames[i];
                    // Build each field explicitly — string.Format with 18+ args is broken in Mono (arg 17+ silently drops)
                    sb.Append("  {")
                      .Append("\"t\":").Append(F(f.t))
                      .Append(",\"bx\":").Append(F(f.bodyPos.x))
                      .Append(",\"by\":").Append(F(f.bodyPos.y))
                      .Append(",\"bz\":").Append(F(f.bodyPos.z))
                      .Append(",\"bqx\":").Append(F(f.bodyRot.x))
                      .Append(",\"bqy\":").Append(F(f.bodyRot.y))
                      .Append(",\"bqz\":").Append(F(f.bodyRot.z))
                      .Append(",\"bqw\":").Append(F(f.bodyRot.w))
                      .Append(",\"sx\":").Append(F(f.stickPos.x))
                      .Append(",\"sy\":").Append(F(f.stickPos.y))
                      .Append(",\"sz\":").Append(F(f.stickPos.z))
                      .Append(",\"sqx\":").Append(F(f.stickRot.x))
                      .Append(",\"sqy\":").Append(F(f.stickRot.y))
                      .Append(",\"sqz\":").Append(F(f.stickRot.z))
                      .Append(",\"sqw\":").Append(F(f.stickRot.w))
                      .Append(",\"px\":").Append(F(f.puckPos.x))
                      .Append(",\"py\":").Append(F(f.puckPos.y))
                      .Append(",\"pz\":").Append(F(f.puckPos.z))
                      .Append("}");
                    if (i < frames.Count - 1) sb.AppendLine(",");
                    else sb.AppendLine();
                }
                sb.AppendLine("]}");
                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
                Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: saved to {path}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] PitchRecorder: save failed: {ex.Message}");
            }
        }

        // ── Loading ───────────────────────────────────────────────────────────

        private static void LoadSequences()
        {
            sequences.Clear();
            Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: recordings dir = {RecordingsDir}");
            if (!Directory.Exists(RecordingsDir))
            {
                Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: recordings dir not found, no sequences loaded");
                return;
            }

            foreach (var file in Directory.GetFiles(RecordingsDir, "pitch_*.json").OrderBy(f => f))
            {
                try
                {
                    string json = File.ReadAllText(file, Encoding.UTF8);
                    var seq = ParseSequence(json);
                    if (seq != null)
                    {
                        sequences.Add(seq);
                        Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: loaded {Path.GetFileName(file)} " +
                                  $"({seq.frames.Length} frames, fire@{seq.pitchFireTime:F2}s, launch={seq.launchVelocity.magnitude:F1}m/s)");
                    }
                    else
                    {
                        Debug.LogWarning($"[{Plugin.MOD_NAME}] PitchRecorder: skipped {Path.GetFileName(file)} (old format or invalid)");
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[{Plugin.MOD_NAME}] PitchRecorder: failed {Path.GetFileName(file)}: {ex.Message}");
                }
            }

            Shuffle(sequences);
            nextSeqIndex = 0;
            Debug.Log($"[{Plugin.MOD_NAME}] PitchRecorder: {sequences.Count} sequences ready");
        }

        private static PitchSequence ParseSequence(string json)
        {
            var list = new List<RecFrame>();

            foreach (var rawLine in json.Split('\n'))
            {
                string line = rawLine.Trim().TrimEnd(',');
                if (!line.StartsWith("{\"t\":")) continue;

                // New format requires body + stick fields
                float t    = ParseField(line, "\"t\":");
                float bx   = ParseField(line, "\"bx\":");
                float by   = ParseField(line, "\"by\":");
                float bz   = ParseField(line, "\"bz\":");
                float bqx  = ParseField(line, "\"bqx\":");
                float bqy  = ParseField(line, "\"bqy\":");
                float bqz  = ParseField(line, "\"bqz\":");
                float bqw  = ParseField(line, "\"bqw\":");
                float sx   = ParseField(line, "\"sx\":");
                float sy   = ParseField(line, "\"sy\":");
                float sz   = ParseField(line, "\"sz\":");
                float sqx  = ParseField(line, "\"sqx\":");
                float sqy  = ParseField(line, "\"sqy\":");
                float sqz  = ParseField(line, "\"sqz\":");
                float sqw  = ParseField(line, "\"sqw\":");
                float px   = ParseField(line, "\"px\":");
                float py   = ParseField(line, "\"py\":");
                float pz   = ParseField(line, "\"pz\":");

                // Skip lines missing the new fields (old puck-only format)
                if (float.IsNaN(t) || float.IsNaN(bx) || float.IsNaN(sx) || float.IsNaN(sqw)) continue;

                list.Add(new RecFrame
                {
                    t        = t,
                    bodyPos  = new Vector3(bx, by, bz),
                    bodyRot  = new Quaternion(bqx, bqy, bqz, bqw),
                    stickPos = new Vector3(sx, sy, sz),
                    stickRot = new Quaternion(sqx, sqy, sqz, sqw),
                    puckPos  = new Vector3(float.IsNaN(px) ? 0 : px,
                                           float.IsNaN(py) ? 0 : py,
                                           float.IsNaN(pz) ? 0 : pz),
                });
            }

            if (list.Count < 3) return null;

            // Ball is frozen during recording so puckPos never moves.
            // Detect the shot from stick velocity peak — highest speed = moment of swing contact.
            int peakIdx = 1;
            float peakSpeed = 0f;
            for (int i = 1; i < list.Count - 1; i++)
            {
                float dt = list[i + 1].t - list[i - 1].t;
                if (dt <= 0f) continue;
                float speed = (list[i + 1].stickPos - list[i - 1].stickPos).magnitude / dt;
                if (speed > peakSpeed) { peakSpeed = speed; peakIdx = i; }
            }

            int launchIdx = FindPuckLaunchIndex(list);
            int fireIdx = launchIdx >= 0 ? launchIdx : peakIdx;
            float fireTime = list[fireIdx].t;
            Vector3 launchVelocity = EstimateLaunchVelocity(list, launchIdx);

            float t0 = list[0].t;
            var trimmed = list.Select(f =>
            {
                f.t -= t0;
                return f;
            }).ToArray();

            return new PitchSequence
            {
                frames        = trimmed,
                pitchFireTime = Mathf.Max(0f, fireTime - t0),
                launchVelocity = launchVelocity,
            };
        }

        private static int FindPuckLaunchIndex(List<RecFrame> list)
        {
            Vector3 start = list[0].puckPos;
            for (int i = 1; i < list.Count; i++)
            {
                Vector3 delta = list[i].puckPos - start;
                delta.y = 0f;
                if (delta.magnitude >= LAUNCH_DIST_XZ)
                    return i;
            }
            return -1;
        }

        private static Vector3 EstimateLaunchVelocity(List<RecFrame> list, int launchIdx)
        {
            if (launchIdx < 1) return Vector3.zero;

            float launchTime = list[launchIdx].t;
            Vector3 bestVelocity = Vector3.zero;
            float bestSpeed = 0f;

            for (int i = launchIdx; i < list.Count; i++)
            {
                if (list[i].t - launchTime > LAUNCH_VELOCITY_WINDOW) break;

                float dt = list[i].t - list[i - 1].t;
                if (dt <= 0f) continue;

                Vector3 velocity = (list[i].puckPos - list[i - 1].puckPos) / dt;
                float speed = velocity.magnitude;
                if (speed > bestSpeed)
                {
                    bestSpeed = speed;
                    bestVelocity = velocity;
                }
            }

            return bestVelocity;
        }

        private static float ParseField(string line, string key)
        {
            int idx = line.IndexOf(key, StringComparison.Ordinal);
            if (idx < 0) return float.NaN;
            idx += key.Length;
            int end = line.IndexOfAny(new[] { ',', '}' }, idx);
            string raw = end > 0 ? line.Substring(idx, end - idx) : line.Substring(idx);
            return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : float.NaN;
        }

        private static void Shuffle<T>(List<T> list)
        {
            var rng = new System.Random();
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
        }
    }
}

#endif

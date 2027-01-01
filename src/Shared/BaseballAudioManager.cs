using System;
using System.Collections.Generic;
using System.IO;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Loads announcer clips and syncs server-side baseball events to all clients.
    public static class BaseballAudioManager
    {
        private const string MSG_PLAY_SOUND = "baseball:Audio:PlaySound";
        private const string MSG_PLAY_SFX = "baseball:Audio:PlaySfx";
        private const string MSG_PLAY_PITCH_SEQUENCE = "baseball:Audio:PlayPitchSequence";
        private const string MSG_PLAY_POINT_SCORED   = "baseball:Audio:PlayPointScored";
        private const string MSG_STOP_PITCH_SEQUENCE = "baseball:Audio:StopPitchSequence";
        private const float LATE_JOIN_PLAYBALL_DELAY = 1f;
        private const float MASTER_VOLUME = 0.35f;
        private const float SFX_VOLUME = 0.7f;

        private const string GROUP_BALL = "ball";
        private const string GROUP_BALL_FOUR = "ball4";
        private const string GROUP_BATTER_OUT = "batterout";
        private const string GROUP_CHANGE_SIDES = "changesides";
        private const string GROUP_FAIR_BALL = "fairball";
        private const string GROUP_FOUL_BALL = "foulball";
        private const string GROUP_OUT = "out";
        private const string GROUP_PLAY_BALL = "playball";
        private const string GROUP_STRIKE = "strike";
        private const string GROUP_YOURE_OUT = "youreout";
        private const string GROUP_CONTACT_FAST = "fast_swing";
        private const string GROUP_CONTACT_SLOW = "slow_swing";
        private const string GROUP_CONTACT_TIP  = "tip";
        private const string GROUP_CONTACT_HIT  = "hit";
        private const string GROUP_BALL_FLY_LINE = "ball_fly1";
        private const string GROUP_BALL_FLY_ARC = "ball_fly2";
        private const string GROUP_PITCH_INTRO          = "pitch_intro";
        private const string GROUP_PITCH_OUTRO          = "pitch_outro";
        private const string GROUP_POINT_SCORED_INTRO   = "point_scored_intro";
        private const string GROUP_POINT_SCORED_FINAL   = "point_scored_final";
        private const string GROUP_CATCHER_CATCH = "catcher_catch";
        private const string GROUP_CROWD = "crowd";
        private const string GROUP_HIT_SINGLE = "single";
        private const string GROUP_HIT_DOUBLE = "double";
        private const string GROUP_HIT_TRIPLE = "triple";
        private const string GROUP_HIT_HOMERUN = "homerun";
        private const string GROUP_JINGLE_SINGLE = "single_jingle";
        private const string GROUP_JINGLE_DOUBLE = "double_jingle";
        private const string GROUP_JINGLE_TRIPLE = "triple_jingle";
        private const string GROUP_JINGLE_HOMERUN = "homerun_jingle";
        private const float HIT_ANNOUNCER_VOLUME = 1f;
        private const float HIT_JINGLE_VOLUME = 0.55f;

        // Angular velocity thresholds (rad/s) for contact sound selection
        private const float CONTACT_FAST_THRESHOLD = 12f;
        private const float CONTACT_SLOW_THRESHOLD =  9f;
        private const float PITCH_SOUND_MIN_SPEED = 5f;
        private const float HIT_SOUND_MIN_SPEED = 10f;
        private const float FLY_SOUND_MIN_SPEED = 18f;
        private const float FLY_BALL_ARC_ANGLE_THRESHOLD = 45f;
        private const float HIT_SFX_VOLUME = 1.3f;
        private const float HIT_VOLUME_AWAY = 0.85f; // for everyone who isn't at the plate or on deck
        private const float FLY_SFX_VOLUME = 0.75f;
        private const float CROWD_VOLUME = 0.8f;
        private const float HELD_VOLUME = 0.6f;

        private static readonly Dictionary<string, AudioClip> clips = new Dictionary<string, AudioClip>();
        private static readonly Dictionary<string, List<string>> clipGroups = new Dictionary<string, List<string>>();
        private static readonly List<QueuedClip> pendingClips = new List<QueuedClip>();
        private static readonly List<DelayedClientClip> delayedClientClips = new List<DelayedClientClip>();
        private static readonly List<DelayedSfxClip> delayedSfxClips = new List<DelayedSfxClip>();
        private static readonly System.Random rng = new System.Random();

        private static GameObject managerObject;
        private static AudioSource audioSource;
        private static AudioSource sfxAudioSource;
        private static AudioSource pitchAudioSource;
        private static AudioSource pointScoredAudioSource;
        private static BaseballAudioDriver driver;
        private static Coroutine pitchSequenceCoroutine;
        private static Coroutine pointScoredCoroutine;
        private static string soundFolder;
        private static bool initialized;
        private static bool messageHandlerRegistered;
        private static bool playBallAnnounced;
        private static float currentQueuedClipVolume = 1f;
        private static float currentPitchVolume = 1f;

        public static void Initialize(string modDirectory)
        {
            if (initialized) return;

            soundFolder = ResolveSoundFolder(modDirectory);

            managerObject = new GameObject("BaseballAudioManager");
            UnityEngine.Object.DontDestroyOnLoad(managerObject);

            audioSource = managerObject.AddComponent<AudioSource>();
            audioSource.playOnAwake = false;
            audioSource.spatialBlend = 0f;
            audioSource.volume = 0f;

            sfxAudioSource = managerObject.AddComponent<AudioSource>();
            sfxAudioSource.playOnAwake = false;
            sfxAudioSource.spatialBlend = 0f;
            sfxAudioSource.volume = GetGameSettingsVolume();

            pitchAudioSource        = managerObject.AddComponent<AudioSource>();
            pointScoredAudioSource  = managerObject.AddComponent<AudioSource>();
            pitchAudioSource.playOnAwake = false;
            pitchAudioSource.spatialBlend = 0f;
            pitchAudioSource.volume = 0f;

            driver = managerObject.AddComponent<BaseballAudioDriver>();

            LoadSounds();

            try
            {
                ModeEvents.Subscribe<GameStateChanged>(OnGamePhaseChanged);
                ModeEvents.Subscribe<ClientSceneSynchronizeComplete>(OnServerSynchronizeComplete);
                ModeEvents.Subscribe<ClientStarted>(OnClientStarted);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: could not subscribe to network events: {ex.Message}");
            }

            initialized = true;
            Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager initialized from '{soundFolder}' ({clips.Count} clips)");
        }

        public static void Shutdown()
        {
            if (!initialized) return;

            try
            {
                ModeEvents.Unsubscribe<GameStateChanged>(OnGamePhaseChanged);
                ModeEvents.Unsubscribe<ClientSceneSynchronizeComplete>(OnServerSynchronizeComplete);
                ModeEvents.Unsubscribe<ClientStarted>(OnClientStarted);
            }
            catch { }

            UnregisterMessageHandler();

            pendingClips.Clear();
            delayedClientClips.Clear();
            delayedSfxClips.Clear();

            if (managerObject != null)
            {
                BaseballMode.Discard(managerObject);
                managerObject = null;
                audioSource = null;
                sfxAudioSource = null;
                pitchAudioSource       = null;
                pointScoredAudioSource = null;
                driver = null;
            }

            foreach (var clip in clips.Values)
            {
                if (clip != null)
                    UnityEngine.Object.Destroy(clip);
            }

            clips.Clear();
            clipGroups.Clear();
            initialized = false;
            playBallAnnounced = false;
            Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager shutdown");
        }

        public static void PlayBall() => PlayGroupForEveryone(GROUP_BALL);
        public static void PlayBallFour() => PlayGroupForEveryone(GROUP_BALL_FOUR);
        public static void PlayChangeSides() => PlayGroupForEveryone(GROUP_CHANGE_SIDES);
        public static void PlayFairBall() => PlayGroupForEveryone(GROUP_FAIR_BALL);
        public static void PlayFoulBall() => PlayGroupForEveryone(GROUP_FOUL_BALL);
        public static void PlayPlayBall() => PlayGroupForEveryone(GROUP_PLAY_BALL);
        public static void PlayStrike() => PlayGroupForEveryone(GROUP_STRIKE);

        // Only for this player, before a game (SceneView)
        public static void PlayCrowd()
        {
            string clip = PickClip(GROUP_CROWD);
            if (clip != null) PlaySfxLocal(clip, CROWD_VOLUME);
        }

        public static void PlayContactSound(float swingVelocity)
        {
            string group = swingVelocity >= CONTACT_FAST_THRESHOLD ? GROUP_CONTACT_FAST
                         : swingVelocity >= CONTACT_SLOW_THRESHOLD ? GROUP_CONTACT_SLOW
                         : GROUP_CONTACT_TIP;
            PlayGroupForEveryone(group);
        }

        public static void PlaySwingWooshForBatterAndOnDeck(float swingVelocity)
        {
            string group = swingVelocity >= CONTACT_FAST_THRESHOLD
                ? GROUP_CONTACT_FAST
                : GROUP_CONTACT_SLOW;
            PlaySfxGroupForBatterAndOnDeck(group);
        }

        // Everyone hears the bat meet the ball: it tells the fielders that it is coming. The batter and who is on deck
        // hear it louder, and the ball flying off.
        public static void PlayBattedBallContact(Vector3 velocity)
        {
            float speed = velocity.magnitude;
            if (speed < HIT_SOUND_MIN_SPEED)
            {
                PlaySfxGroupAtThePlate(GROUP_CONTACT_TIP, 1f, HIT_VOLUME_AWAY);
                return;
            }

            PlaySfxGroupAtThePlate(GROUP_CONTACT_HIT, HIT_SFX_VOLUME, HIT_VOLUME_AWAY);

            if (speed < FLY_SOUND_MIN_SPEED)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: batted contact speed={speed:F1}, too slow to fly");
                return;
            }

            Vector3 horizontal = new Vector3(velocity.x, 0f, velocity.z);
            float angle = horizontal.sqrMagnitude > 0.001f
                ? Mathf.Atan2(velocity.y, horizontal.magnitude) * Mathf.Rad2Deg
                : 90f;
            string flyGroup = angle >= FLY_BALL_ARC_ANGLE_THRESHOLD
                ? GROUP_BALL_FLY_ARC
                : GROUP_BALL_FLY_LINE;
            PlaySfxGroupForBatterAndOnDeck(flyGroup, FLY_SFX_VOLUME);
            Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: batted exit speed={speed:F1}, angle={angle:F1}, fly={flyGroup}");
        }

        public static void PlayPitchForEveryone(float speed)
        {
            if (speed < PITCH_SOUND_MIN_SPEED)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: pitch sequence skipped speed={speed:F1}");
                return;
            }

            Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: pitch sequence start speed={speed:F1}");
            PlayPitchSequenceForEveryone();
        }

        public static void StopPitchForEveryone()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.CustomMessagingManager == null || !nm.IsServer)
            {
                StopPitchSequenceLocal();
                return;
            }

            foreach (ulong clientId in nm.ConnectedClientsIds)
                StopPitchSequenceForClient(clientId);
        }

        public static void PlayCatcherCatchForEveryone()
        {
            PlaySfxGroupForEveryone(GROUP_CATCHER_CATCH);
        }

        // Only this fielder: they don't always look at their stick when the ball gets onto it.
        public static void PlayBallHeld(ulong clientId)
        {
            string clip = PickClip(GROUP_CATCHER_CATCH);
            if (clip != null && IsConnectedClient(clientId)) PlaySfxClipForClient(clip, clientId, HELD_VOLUME);
        }

        // Of the game's sounds, as the player has set it
        public static float GameVolume => GetGameSettingsVolume();

        // Plays a random announcer call for the hit alongside the matching jingle on
        // top of each other. Both ride the sfx pipeline so they layer instead of
        // serializing through the queued announcer channel. The optional delay lets
        // a caller push the whole pair past an in-flight announcer clip (e.g. after
        // a runner-out on the same play).
        public static void PlayHitResult(BaseballResultSplashType type, float delay = 0f)
        {
            string announcerGroup;
            string jingleGroup;
            switch (type)
            {
                case BaseballResultSplashType.Single:
                    announcerGroup = GROUP_HIT_SINGLE;
                    jingleGroup    = GROUP_JINGLE_SINGLE;
                    break;
                case BaseballResultSplashType.Double:
                    announcerGroup = GROUP_HIT_DOUBLE;
                    jingleGroup    = GROUP_JINGLE_DOUBLE;
                    break;
                case BaseballResultSplashType.Triple:
                    announcerGroup = GROUP_HIT_TRIPLE;
                    jingleGroup    = GROUP_JINGLE_TRIPLE;
                    break;
                case BaseballResultSplashType.HomeRun:
                    announcerGroup = GROUP_HIT_HOMERUN;
                    jingleGroup    = GROUP_JINGLE_HOMERUN;
                    break;
                default:
                    return;
            }

            PlaySfxGroupForEveryone(announcerGroup, HIT_ANNOUNCER_VOLUME, delay);
            PlaySfxGroupForEveryone(jingleGroup,    HIT_JINGLE_VOLUME,    delay);
        }

        public static void PlayBatterOut(ulong? batterClientId)
        {
            PlayStrikeout(batterClientId);
        }

        public static void PlayStrikeout(ulong? batterClientId)
        {
            string batterOutClip = PickClipFromFirstAvailable(GROUP_BATTER_OUT, GROUP_OUT);
            if (batterOutClip == null) return;

            PlayClipForEveryone(batterOutClip, 1f);
        }

        public static void PlayOut()
        {
            string outClip = PickClipFromFirstAvailable(GROUP_YOURE_OUT, GROUP_OUT);
            if (outClip == null) return;

            PlayClipForEveryone(outClip, 1f);
        }

        public static string GetSoundsFolder() => soundFolder;

        private static void OnGamePhaseChanged(GameStateChanged message)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!PuckApiCompat.TryGetGamePhaseChange(message, out _, out var newPhase)) return;

            if (newPhase == GamePhase.Warmup)
            {
                StopPitchForEveryone();
                playBallAnnounced = false;
            }
            else if (newPhase == GamePhase.FaceOff && !playBallAnnounced)
            {
                if (!ServerHooks.SaysPlayBall()) PlayPlayBall();
                playBallAnnounced = true;
            }
        }

        private static void OnServerSynchronizeComplete(ClientSceneSynchronizeComplete message)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!playBallAnnounced) return;
            ulong clientId = message.ClientId;
            if (!IsConnectedClient(clientId)) return;

            string clipName = PickClip(GROUP_PLAY_BALL);
            if (clipName == null) return;

            ScheduleClipForClient(clipName, clientId, 1f, LATE_JOIN_PLAYBALL_DELAY);
        }

        private static void OnClientStarted(ClientStarted _)
        {
            EnsureMessageHandler();
        }

        private static string ResolveSoundFolder(string modDirectory)
        {
            string deployedSounds = Path.Combine(modDirectory ?? "", "sounds");
            if (Directory.Exists(deployedSounds))
                return deployedSounds;

            string repoSounds = Path.Combine(modDirectory ?? "", "assets", "sounds");
            if (Directory.Exists(repoSounds))
                return repoSounds;

            return deployedSounds;
        }

        private static void LoadSounds()
        {
            if (!Directory.Exists(soundFolder))
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: sound folder not found: {soundFolder}");
                return;
            }

            LoadNumberedFamily(GROUP_BALL, "ball");
            LoadNumberedFamily(GROUP_BALL_FOUR, "ball4");
            LoadNumberedFamily(GROUP_BATTER_OUT, "batterout");
            LoadNumberedFamily(GROUP_CHANGE_SIDES, "changesides");
            LoadNumberedFamily(GROUP_FAIR_BALL, "fairball");
            LoadNumberedFamily(GROUP_FOUL_BALL, "foulball");
            LoadNumberedFamily(GROUP_OUT, "out");
            LoadNumberedFamily(GROUP_STRIKE, "strike");
            LoadNumberedFamily(GROUP_YOURE_OUT, "youreout");
            LoadExact(GROUP_PLAY_BALL, "playball.wav");
            LoadExact(GROUP_CONTACT_FAST, "fast_swing.wav");
            LoadExact(GROUP_CONTACT_SLOW, "slow_swing.wav");
            LoadExact(GROUP_CONTACT_TIP,  "tip.wav");
            LoadExact(GROUP_CONTACT_HIT,  "hit.wav");
            LoadExact(GROUP_BALL_FLY_LINE, "ball_fly1.wav");
            LoadExact(GROUP_BALL_FLY_ARC, "ball_fly2.wav");
            LoadExact(GROUP_PITCH_INTRO,        "pitch_intro.wav");
            LoadExact(GROUP_PITCH_OUTRO,        "pitch_outro.wav");
            LoadExact(GROUP_POINT_SCORED_INTRO, "point_scored_intro.wav");
            LoadExact(GROUP_POINT_SCORED_FINAL, "point_scored_final.wav");
            LoadExact(GROUP_CATCHER_CATCH, "catcher_catch.wav");
            LoadExact(GROUP_CROWD, "CrowdCheer.wav");
            LoadNumberedFamily(GROUP_HIT_SINGLE, "single");
            LoadNumberedFamily(GROUP_HIT_DOUBLE, "double");
            LoadNumberedFamily(GROUP_HIT_TRIPLE, "triple");
            LoadNumberedFamily(GROUP_HIT_HOMERUN, "homerun");
            LoadExact(GROUP_JINGLE_SINGLE, "single_jingle.wav");
            LoadExact(GROUP_JINGLE_DOUBLE, "double_jingle.wav");
            LoadExact(GROUP_JINGLE_TRIPLE, "triple_jingle.wav");
            LoadExact(GROUP_JINGLE_HOMERUN, "homerun_jingle.wav");
        }

        private static void LoadFamily(string groupName, string pattern)
        {
            string[] files = Directory.GetFiles(soundFolder, pattern);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            foreach (string file in files)
                LoadClipIntoGroup(groupName, file);

            Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: group '{groupName}' loaded {GetGroupCount(groupName)} clips");
        }

        private static void LoadNumberedFamily(string groupName, string baseName)
        {
            string[] files = Directory.GetFiles(soundFolder, baseName + "_*.wav");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            string prefix = baseName + "_";
            foreach (string file in files)
            {
                string clipName = Path.GetFileNameWithoutExtension(file);
                if (!IsNumberedVariant(clipName, prefix)) continue;
                LoadClipIntoGroup(groupName, file);
            }

            Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: group '{groupName}' loaded {GetGroupCount(groupName)} clips");
        }

        private static bool IsNumberedVariant(string clipName, string prefix)
        {
            if (string.IsNullOrEmpty(clipName)) return false;
            if (!clipName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            if (clipName.Length == prefix.Length) return false;

            for (int i = prefix.Length; i < clipName.Length; i++)
            {
                if (!char.IsDigit(clipName[i])) return false;
            }

            return true;
        }

        private static void LoadExact(string groupName, string fileName)
        {
            string file = Path.Combine(soundFolder, fileName);
            if (File.Exists(file))
                LoadClipIntoGroup(groupName, file);

            Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: group '{groupName}' loaded {GetGroupCount(groupName)} clips");
        }

        private static void LoadClipIntoGroup(string groupName, string filePath)
        {
            string clipName = Path.GetFileNameWithoutExtension(filePath);
            if (string.IsNullOrEmpty(clipName)) return;

            if (!clips.TryGetValue(clipName, out var clip))
            {
                clip = LoadWavFile(filePath, clipName);
                if (clip == null) return;
                clips[clipName] = clip;
            }

            if (!clipGroups.TryGetValue(groupName, out var group))
            {
                group = new List<string>();
                clipGroups[groupName] = group;
            }

            if (!group.Contains(clipName))
                group.Add(clipName);
        }

        private static AudioClip LoadWavFile(string filePath, string clipName)
        {
            try
            {
                byte[] data = File.ReadAllBytes(filePath);
                if (data.Length < 44)
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: WAV too small: {filePath}");
                    return null;
                }

                if (ReadAscii(data, 0, 4) != "RIFF" || ReadAscii(data, 8, 4) != "WAVE")
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: invalid WAV header: {filePath}");
                    return null;
                }

                int fmtIndex = FindChunk(data, "fmt ", 12);
                int dataIndex = FindChunk(data, "data", 12);
                if (fmtIndex < 0 || dataIndex < 0)
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: missing WAV chunks: {filePath}");
                    return null;
                }

                short audioFormat = BitConverter.ToInt16(data, fmtIndex + 8);
                int channels = BitConverter.ToInt16(data, fmtIndex + 10);
                int sampleRate = BitConverter.ToInt32(data, fmtIndex + 12);
                int bitsPerSample = BitConverter.ToInt16(data, fmtIndex + 22);

                if (audioFormat != 1 || channels <= 0 || sampleRate <= 0 || bitsPerSample != 16)
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: unsupported WAV format '{clipName}' format={audioFormat} channels={channels} rate={sampleRate} bits={bitsPerSample}");
                    return null;
                }

                int dataSize = BitConverter.ToInt32(data, dataIndex + 4);
                int dataStart = dataIndex + 8;
                int availableBytes = Math.Min(dataSize, data.Length - dataStart);
                int sampleCount = availableBytes / 2;
                int frameCount = sampleCount / channels;
                float[] samples = new float[sampleCount];

                for (int i = 0; i < sampleCount; i++)
                {
                    short sample = BitConverter.ToInt16(data, dataStart + i * 2);
                    samples[i] = sample / 32768f;
                }

                AudioClip clip = AudioClip.Create(clipName, frameCount, channels, sampleRate, false);
                clip.SetData(samples, 0);
                return clip;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] BaseballAudioManager: failed to load '{filePath}': {ex.Message}");
                return null;
            }
        }

        private static string ReadAscii(byte[] data, int index, int count)
        {
            return System.Text.Encoding.ASCII.GetString(data, index, count);
        }

        private static int FindChunk(byte[] data, string chunkId, int startIndex)
        {
            byte[] id = System.Text.Encoding.ASCII.GetBytes(chunkId);

            for (int i = startIndex; i < data.Length - 8; i++)
            {
                bool match = true;
                for (int j = 0; j < 4; j++)
                {
                    if (data[i + j] != id[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match) return i;
            }

            return -1;
        }

        private static bool HasGroup(string groupName)
        {
            return clipGroups.TryGetValue(groupName, out var group) && group.Count > 0;
        }

        private static int GetGroupCount(string groupName)
        {
            return clipGroups.TryGetValue(groupName, out var group) ? group.Count : 0;
        }

        private static string PickClip(string groupName)
        {
            if (!clipGroups.TryGetValue(groupName, out var group) || group.Count == 0)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: no clips loaded for group '{groupName}'");
                return null;
            }

            return group[rng.Next(group.Count)];
        }

        private static string PickClipFromFirstAvailable(params string[] groupNames)
        {
            foreach (string groupName in groupNames)
            {
                if (HasGroup(groupName))
                    return PickClip(groupName);
            }

            Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: no clips loaded for requested fallback groups");
            return null;
        }

        private static void PlayGroupForEveryone(string groupName, float volume = 1f)
        {
            string clipName = PickClip(groupName);
            if (clipName == null) return;

            PlayClipForEveryone(clipName, volume);
        }

        private static void PlayGroupForClient(string groupName, ulong clientId, float volume = 1f)
        {
            string clipName = PickClip(groupName);
            if (clipName == null) return;

            PlayClipForClient(clipName, clientId, volume);
        }

        private static void PlayGroupForEveryoneExcept(string groupName, ulong excludedClientId, float volume = 1f)
        {
            string clipName = PickClip(groupName);
            if (clipName == null) return;

            PlayClipForEveryoneExcept(clipName, excludedClientId, volume);
        }

        private static void PlayClipForEveryone(string clipName, float volume)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.CustomMessagingManager == null || !nm.IsServer)
            {
                EnqueueLocal(clipName, volume);
                return;
            }

            foreach (ulong clientId in nm.ConnectedClientsIds)
                PlayClipForClient(clipName, clientId, volume);
        }

        private static void PlayClipForEveryoneExcept(string clipName, ulong excludedClientId, float volume)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.CustomMessagingManager == null || !nm.IsServer)
            {
                EnqueueLocal(clipName, volume);
                return;
            }

            foreach (ulong clientId in nm.ConnectedClientsIds)
            {
                if (clientId == excludedClientId) continue;
                PlayClipForClient(clipName, clientId, volume);
            }
        }

        private static void PlayClipForClient(string clipName, ulong clientId, float volume)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.CustomMessagingManager == null)
            {
                EnqueueLocal(clipName, volume);
                return;
            }

            if (nm.IsClient && clientId == nm.LocalClientId)
            {
                EnqueueLocal(clipName, volume);
                return;
            }

            if (!nm.IsServer || clientId == nm.LocalClientId)
                return;

            using var writer = new FastBufferWriter(256, Allocator.Temp);
            writer.WriteValueSafe(clipName);
            writer.WriteValueSafe(volume);
            nm.CustomMessagingManager.SendNamedMessage(
                MSG_PLAY_SOUND,
                clientId,
                writer,
                NetworkDelivery.Reliable);
        }

        private static HashSet<ulong> BatterAndOnDeck()
        {
            var ids = new HashSet<ulong>();
            if (BatterManager.CurrentBatterClientId.HasValue)
                ids.Add(BatterManager.CurrentBatterClientId.Value);
            ulong? onDeck = BatterManager.GetOnDeckBatterClientId();
            if (onDeck.HasValue)
                ids.Add(onDeck.Value);
            return ids;
        }

        // Server only. Louder for the batter and who is on deck
        private static void PlaySfxGroupAtThePlate(string groupName, float volume, float volumeAway)
        {
            var nm = NetworkManager.Singleton;
            string clipName = PickClip(groupName);
            if (clipName == null || nm == null || !nm.IsServer) return;

            var near = BatterAndOnDeck();
            foreach (ulong clientId in nm.ConnectedClientsIds)
                PlaySfxClipForClient(clipName, clientId, near.Contains(clientId) ? volume : volumeAway);
        }

        private static void PlaySfxGroupForBatterAndOnDeck(string groupName, float volume = 1f, float delay = 0f)
        {
            string clipName = PickClip(groupName);
            if (clipName == null) return;

            bool playedAny = false;
            foreach (ulong clientId in BatterAndOnDeck())
            {
                if (IsConnectedClient(clientId))
                {
                    PlaySfxClipForClient(clipName, clientId, volume, delay);
                    playedAny = true;
                }
            }

            if (!playedAny)
                PlaySfxClipForEveryone(clipName, volume);
        }

        private static void PlaySfxGroupForEveryone(string groupName, float volume = 1f, float delay = 0f)
        {
            string clipName = PickClip(groupName);
            if (clipName == null) return;
            PlaySfxClipForEveryone(clipName, volume, delay);
        }

        private static void PlaySfxClipForEveryone(string clipName, float volume, float delay = 0f)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.CustomMessagingManager == null || !nm.IsServer)
            {
                ScheduleSfxLocal(clipName, volume, delay);
                return;
            }

            foreach (ulong clientId in nm.ConnectedClientsIds)
                PlaySfxClipForClient(clipName, clientId, volume, delay);
        }

        private static void PlaySfxClipForClient(string clipName, ulong clientId, float volume, float delay = 0f)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.CustomMessagingManager == null)
            {
                ScheduleSfxLocal(clipName, volume, delay);
                return;
            }

            if (nm.IsClient && clientId == nm.LocalClientId)
            {
                ScheduleSfxLocal(clipName, volume, delay);
                return;
            }

            if (!nm.IsServer || clientId == nm.LocalClientId)
                return;

            using var writer = new FastBufferWriter(256, Allocator.Temp);
            writer.WriteValueSafe(clipName);
            writer.WriteValueSafe(volume);
            writer.WriteValueSafe(delay);
            nm.CustomMessagingManager.SendNamedMessage(
                MSG_PLAY_SFX,
                clientId,
                writer,
                NetworkDelivery.Reliable);
        }

        private static void PlayPitchSequenceForEveryone()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.CustomMessagingManager == null || !nm.IsServer)
            {
                StartPitchSequenceLocal();
                return;
            }

            foreach (ulong clientId in nm.ConnectedClientsIds)
                PlayPitchSequenceForClient(clientId);
        }

        private static void PlayPitchSequenceForClient(ulong clientId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.CustomMessagingManager == null)
            {
                StartPitchSequenceLocal();
                return;
            }

            if (nm.IsClient && clientId == nm.LocalClientId)
            {
                StartPitchSequenceLocal();
                return;
            }

            if (!nm.IsServer || clientId == nm.LocalClientId)
                return;

            using var writer = new FastBufferWriter(4, Allocator.Temp);
            nm.CustomMessagingManager.SendNamedMessage(
                MSG_PLAY_PITCH_SEQUENCE,
                clientId,
                writer,
                NetworkDelivery.Reliable);
        }

        private static void StopPitchSequenceForClient(ulong clientId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.CustomMessagingManager == null)
            {
                StopPitchSequenceLocal();
                return;
            }

            if (nm.IsClient && clientId == nm.LocalClientId)
            {
                StopPitchSequenceLocal();
                return;
            }

            if (!nm.IsServer || clientId == nm.LocalClientId)
                return;

            using var writer = new FastBufferWriter(4, Allocator.Temp);
            nm.CustomMessagingManager.SendNamedMessage(
                MSG_STOP_PITCH_SEQUENCE,
                clientId,
                writer,
                NetworkDelivery.Reliable);
        }

        private static void PlaySfxLocal(string clipName, float volume)
        {
            if (sfxAudioSource == null) return;
            if (clips.TryGetValue(clipName, out var clip) && clip != null)
            {
                sfxAudioSource.volume = GetGameSettingsVolume();
                sfxAudioSource.PlayOneShot(clip, Mathf.Clamp01(volume * SFX_VOLUME));
            }
            else
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: sfx clip not loaded: {clipName}");
            }
        }

        private static void ScheduleSfxLocal(string clipName, float volume, float delay)
        {
            if (delay <= 0f)
            {
                PlaySfxLocal(clipName, volume);
                return;
            }

            delayedSfxClips.Add(new DelayedSfxClip
            {
                ClipName = clipName,
                Volume = volume,
                PlayAt = Time.time + delay
            });
        }

        private static void StartPitchSequenceLocal()
        {
            if (driver == null || pitchAudioSource == null) return;
            StopPitchSequenceLocal();
            pitchSequenceCoroutine = driver.StartCoroutine(PlayPitchSequenceLocal());
            Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: pitch sequence local start");
        }

        private static IEnumerator<WaitForSeconds> PlayPitchSequenceLocal()
        {
            if (!clips.TryGetValue(GROUP_PITCH_INTRO, out var intro) || intro == null)
                yield break;

            pitchAudioSource.clip = intro;
            currentPitchVolume = SFX_VOLUME;
            pitchAudioSource.volume = GetScaledGameVolume(currentPitchVolume);
            pitchAudioSource.Play();

            yield return new WaitForSeconds(intro.length);

            if (!clips.TryGetValue(GROUP_PITCH_OUTRO, out var outro) || outro == null)
                yield break;

            pitchAudioSource.clip = outro;
            currentPitchVolume = SFX_VOLUME;
            pitchAudioSource.volume = GetScaledGameVolume(currentPitchVolume);
            pitchAudioSource.Play();
        }

        private static void StopPitchSequenceLocal()
        {
            if (pitchSequenceCoroutine != null && driver != null)
            {
                driver.StopCoroutine(pitchSequenceCoroutine);
                pitchSequenceCoroutine = null;
            }

            if (pitchAudioSource != null)
                pitchAudioSource.Stop();
        }

        public static void PlayPointScoredForEveryone()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            foreach (var clientId in NetworkManager.Singleton.ConnectedClientsIds)
                PlayPointScoredForClient(clientId);
        }

        private static void PlayPointScoredForClient(ulong clientId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.CustomMessagingManager == null) { StartPointScoredLocal(); return; }
            if (nm.IsHost && clientId == nm.LocalClientId) { StartPointScoredLocal(); return; }
            if (nm.IsClient && clientId == nm.LocalClientId) { StartPointScoredLocal(); return; }
            if (!nm.IsServer || clientId == nm.LocalClientId) return;
            using var writer = new FastBufferWriter(4, Allocator.Temp);
            nm.CustomMessagingManager.SendNamedMessage(MSG_PLAY_POINT_SCORED, clientId, writer, NetworkDelivery.Reliable);
        }

        private static void StartPointScoredLocal()
        {
            if (driver == null || pointScoredAudioSource == null) return;
            if (pointScoredCoroutine != null) driver.StopCoroutine(pointScoredCoroutine);
            pointScoredCoroutine = driver.StartCoroutine(PlayPointScoredLocal());
        }

        private static System.Collections.IEnumerator PlayPointScoredLocal()
        {
            if (!clips.TryGetValue(GROUP_POINT_SCORED_INTRO, out var intro) || intro == null) yield break;
            pointScoredAudioSource.clip = intro;
            pointScoredAudioSource.volume = GetScaledGameVolume(SFX_VOLUME);
            pointScoredAudioSource.Play();
            yield return new WaitForSeconds(intro.length * 0.5f);
            if (!clips.TryGetValue(GROUP_POINT_SCORED_FINAL, out var final) || final == null) yield break;
            pointScoredAudioSource.clip = final;
            pointScoredAudioSource.volume = GetScaledGameVolume(SFX_VOLUME);
            pointScoredAudioSource.Play();
            pointScoredCoroutine = null;
        }

        private static void OnPlayPointScoredMessage(ulong senderClientId, FastBufferReader reader)
        {
            StartPointScoredLocal();
        }

        private static bool IsConnectedClient(ulong clientId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null) return false;

            foreach (ulong connectedId in nm.ConnectedClientsIds)
            {
                if (connectedId == clientId)
                    return true;
            }

            return false;
        }

        private static void EnqueueLocal(string clipName, float volume)
        {
            if (string.IsNullOrEmpty(clipName)) return;
            pendingClips.Add(new QueuedClip { ClipName = clipName, Volume = volume });
        }

        private static void ScheduleClipForClient(string clipName, ulong clientId, float volume, float delay)
        {
            if (string.IsNullOrEmpty(clipName)) return;

            delayedClientClips.Add(new DelayedClientClip
            {
                ClipName = clipName,
                ClientId = clientId,
                Volume = volume,
                PlayAt = Time.time + Mathf.Max(0f, delay)
            });
        }

        private static void FlushDelayedClientClips()
        {
            for (int i = delayedClientClips.Count - 1; i >= 0; i--)
            {
                DelayedClientClip delayed = delayedClientClips[i];
                if (Time.time < delayed.PlayAt)
                    continue;

                delayedClientClips.RemoveAt(i);
                if (IsConnectedClient(delayed.ClientId))
                    PlayClipForClient(delayed.ClipName, delayed.ClientId, delayed.Volume);
            }
        }

        private static void FlushDelayedSfxClips()
        {
            for (int i = delayedSfxClips.Count - 1; i >= 0; i--)
            {
                DelayedSfxClip delayed = delayedSfxClips[i];
                if (Time.time < delayed.PlayAt)
                    continue;

                delayedSfxClips.RemoveAt(i);
                PlaySfxLocal(delayed.ClipName, delayed.Volume);
            }
        }

        private static void Tick()
        {
            EnsureMessageHandler();
            FlushDelayedClientClips();
            FlushDelayedSfxClips();
            ApplyLiveVolumeSettings();

            if (audioSource == null || audioSource.isPlaying || pendingClips.Count == 0)
                return;

            QueuedClip next = pendingClips[0];
            pendingClips.RemoveAt(0);
            if (clips.TryGetValue(next.ClipName, out var clip) && clip != null)
            {
                audioSource.clip = clip;
                currentQueuedClipVolume = Mathf.Clamp01(next.Volume * MASTER_VOLUME);
                audioSource.volume = GetScaledGameVolume(currentQueuedClipVolume);
                audioSource.Play();
                Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: playing '{next.ClipName}'");
            }
            else
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: clip not loaded: {next.ClipName}");
            }
        }

        private static void ApplyLiveVolumeSettings()
        {
            if (audioSource != null && audioSource.isPlaying)
                audioSource.volume = GetScaledGameVolume(currentQueuedClipVolume);

            if (sfxAudioSource != null)
                sfxAudioSource.volume = GetGameSettingsVolume();

            if (pitchAudioSource != null && pitchAudioSource.isPlaying)
                pitchAudioSource.volume = GetScaledGameVolume(currentPitchVolume);
        }

        private static float GetScaledGameVolume(float baseVolume)
        {
            return Mathf.Clamp01(baseVolume * GetGameSettingsVolume());
        }

        private static float GetGameSettingsVolume()
        {
            try
            {
                return Mathf.Clamp01(SettingsManager.GlobalVolume) * Mathf.Clamp01(SettingsManager.GameVolume);
            }
            catch { }

            return 1f;
        }

        private static void EnsureMessageHandler()
        {
            var nm = NetworkManager.Singleton;
            bool shouldRegister = nm?.CustomMessagingManager != null && nm.IsClient;

            if (shouldRegister && !messageHandlerRegistered)
            {
                nm.CustomMessagingManager.RegisterNamedMessageHandler(MSG_PLAY_SOUND, OnPlaySoundMessage);
                nm.CustomMessagingManager.RegisterNamedMessageHandler(MSG_PLAY_SFX, OnPlaySfxMessage);
                nm.CustomMessagingManager.RegisterNamedMessageHandler(MSG_PLAY_PITCH_SEQUENCE, OnPlayPitchSequenceMessage);
                nm.CustomMessagingManager.RegisterNamedMessageHandler(MSG_PLAY_POINT_SCORED,   OnPlayPointScoredMessage);
                nm.CustomMessagingManager.RegisterNamedMessageHandler(MSG_STOP_PITCH_SEQUENCE, OnStopPitchSequenceMessage);
                messageHandlerRegistered = true;
                Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: network handler registered");
            }
            else if (!shouldRegister && messageHandlerRegistered)
            {
                UnregisterMessageHandler();
            }
        }

        private static void UnregisterMessageHandler()
        {
            if (!messageHandlerRegistered) return;

            try
            {
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MSG_PLAY_SOUND);
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MSG_PLAY_SFX);
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MSG_PLAY_PITCH_SEQUENCE);
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MSG_STOP_PITCH_SEQUENCE);
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(MSG_PLAY_POINT_SCORED);
            }
            catch { }

            messageHandlerRegistered = false;
        }

        private static void OnPlaySoundMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out string clipName);
                reader.ReadValueSafe(out float volume);
                EnqueueLocal(clipName, volume);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] BaseballAudioManager: failed to read sound message: {ex.Message}");
            }
        }

        private static void OnPlaySfxMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out string clipName);
                reader.ReadValueSafe(out float volume);
                reader.ReadValueSafe(out float delay);
                ScheduleSfxLocal(clipName, volume, delay);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] BaseballAudioManager: failed to read sfx message: {ex.Message}");
            }
        }

        private static void OnPlayPitchSequenceMessage(ulong senderClientId, FastBufferReader reader)
        {
            StartPitchSequenceLocal();
        }

        private static void OnStopPitchSequenceMessage(ulong senderClientId, FastBufferReader reader)
        {
            StopPitchSequenceLocal();
        }

        private struct QueuedClip
        {
            public string ClipName;
            public float Volume;
        }

        private struct DelayedClientClip
        {
            public string ClipName;
            public ulong ClientId;
            public float Volume;
            public float PlayAt;
        }

        private struct DelayedSfxClip
        {
            public string ClipName;
            public float Volume;
            public float PlayAt;
        }

        private sealed class BaseballAudioDriver : MonoBehaviour
        {
            private void Update()
            {
                Tick();
            }
        }
    }
}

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
        private const float LATE_JOIN_PLAYBALL_DELAY = 1f;
        private const float MASTER_VOLUME = 0.35f;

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

        // Angular velocity thresholds (rad/s) for contact sound selection
        private const float CONTACT_FAST_THRESHOLD = 12f;
        private const float CONTACT_SLOW_THRESHOLD =  9f;

        private static readonly Dictionary<string, AudioClip> clips = new Dictionary<string, AudioClip>();
        private static readonly Dictionary<string, List<string>> clipGroups = new Dictionary<string, List<string>>();
        private static readonly List<QueuedClip> pendingClips = new List<QueuedClip>();
        private static readonly List<DelayedClientClip> delayedClientClips = new List<DelayedClientClip>();
        private static readonly System.Random rng = new System.Random();

        private static GameObject managerObject;
        private static AudioSource audioSource;
        private static string soundFolder;
        private static bool initialized;
        private static bool messageHandlerRegistered;
        private static bool playBallAnnounced;

        public static void Initialize(string modDirectory)
        {
            if (initialized) return;

            soundFolder = ResolveSoundFolder(modDirectory);

            managerObject = new GameObject("BaseballAudioManager");
            UnityEngine.Object.DontDestroyOnLoad(managerObject);

            audioSource = managerObject.AddComponent<AudioSource>();
            audioSource.playOnAwake = false;
            audioSource.spatialBlend = 0f;
            audioSource.volume = 1f;

            managerObject.AddComponent<BaseballAudioDriver>();

            LoadSounds();

            try
            {
                MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                    "Event_OnGamePhaseChanged", OnGamePhaseChanged);
                MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                    "Event_Server_OnSynchronizeComplete", OnServerSynchronizeComplete);
                MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                    "Event_Client_OnClientStarted", OnClientStarted);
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
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnGamePhaseChanged", OnGamePhaseChanged);
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_Server_OnSynchronizeComplete", OnServerSynchronizeComplete);
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_Client_OnClientStarted", OnClientStarted);
            }
            catch { }

            UnregisterMessageHandler();

            pendingClips.Clear();
            delayedClientClips.Clear();

            if (managerObject != null)
            {
                UnityEngine.Object.Destroy(managerObject);
                managerObject = null;
                audioSource = null;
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

        public static void PlayContactSound(float swingVelocity)
        {
            string group = swingVelocity >= CONTACT_FAST_THRESHOLD ? GROUP_CONTACT_FAST
                         : swingVelocity >= CONTACT_SLOW_THRESHOLD ? GROUP_CONTACT_SLOW
                         : GROUP_CONTACT_TIP;
            PlayGroupForEveryone(group);
        }

        public static void PlayBatterOut(ulong? batterClientId)
        {
            if (batterClientId.HasValue && IsConnectedClient(batterClientId.Value))
            {
                string batterClip = PickClipFromFirstAvailable(GROUP_YOURE_OUT, GROUP_BATTER_OUT, GROUP_OUT);
                string publicClip = PickPublicOutClip();

                if (batterClip != null)
                    PlayClipForClient(batterClip, batterClientId.Value, 1f);
                if (publicClip != null)
                    PlayClipForEveryoneExcept(publicClip, batterClientId.Value, 1f);
                return;
            }

            string fallbackClip = PickClipFromFirstAvailable(GROUP_BATTER_OUT, GROUP_OUT);
            if (fallbackClip != null)
                PlayClipForEveryone(fallbackClip, 1f);
        }

        public static string GetSoundsFolder() => soundFolder;

        private static void OnGamePhaseChanged(Dictionary<string, object> message)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!message.TryGetValue("newGamePhase", out var newPhaseObj)) return;
            if (!(newPhaseObj is GamePhase newPhase)) return;

            if (newPhase == GamePhase.Warmup)
            {
                playBallAnnounced = false;
            }
            else if (newPhase == GamePhase.FaceOff && !playBallAnnounced)
            {
                PlayPlayBall();
                playBallAnnounced = true;
            }
        }

        private static void OnServerSynchronizeComplete(Dictionary<string, object> message)
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (!playBallAnnounced) return;
            if (message == null) return;
            if (!message.TryGetValue("clientId", out var clientIdObj)) return;
            if (!(clientIdObj is ulong clientId)) return;
            if (!IsConnectedClient(clientId)) return;

            string clipName = PickClip(GROUP_PLAY_BALL);
            if (clipName == null) return;

            ScheduleClipForClient(clipName, clientId, 1f, LATE_JOIN_PLAYBALL_DELAY);
        }

        private static void OnClientStarted(Dictionary<string, object> _)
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

            LoadFamily(GROUP_BALL, "ball_*.wav");
            LoadFamily(GROUP_BALL_FOUR, "ball4_*.wav");
            LoadFamily(GROUP_BATTER_OUT, "batterout_*.wav");
            LoadFamily(GROUP_CHANGE_SIDES, "changesides_*.wav");
            LoadFamily(GROUP_FAIR_BALL, "fairball_*.wav");
            LoadFamily(GROUP_FOUL_BALL, "foulball_*.wav");
            LoadFamily(GROUP_OUT, "out_*.wav");
            LoadFamily(GROUP_STRIKE, "strike_*.wav");
            LoadFamily(GROUP_YOURE_OUT, "youreout_*.wav");
            LoadExact(GROUP_PLAY_BALL, "playball.wav");
            LoadExact(GROUP_CONTACT_FAST, "fast_swing.wav");
            LoadExact(GROUP_CONTACT_SLOW, "slow_swing.wav");
            LoadExact(GROUP_CONTACT_TIP,  "tip.wav");
        }

        private static void LoadFamily(string groupName, string pattern)
        {
            string[] files = Directory.GetFiles(soundFolder, pattern);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            foreach (string file in files)
                LoadClipIntoGroup(groupName, file);

            Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: group '{groupName}' loaded {GetGroupCount(groupName)} clips");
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

        private static string PickPublicOutClip()
        {
            bool hasOut = HasGroup(GROUP_OUT);
            bool hasBatterOut = HasGroup(GROUP_BATTER_OUT);

            if (hasOut && hasBatterOut)
                return PickClip(rng.Next(2) == 0 ? GROUP_OUT : GROUP_BATTER_OUT);
            if (hasOut)
                return PickClip(GROUP_OUT);
            if (hasBatterOut)
                return PickClip(GROUP_BATTER_OUT);

            Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: no public out clips loaded");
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

        private static void Tick()
        {
            EnsureMessageHandler();
            FlushDelayedClientClips();

            if (audioSource == null || audioSource.isPlaying || pendingClips.Count == 0)
                return;

            QueuedClip next = pendingClips[0];
            pendingClips.RemoveAt(0);
            if (clips.TryGetValue(next.ClipName, out var clip) && clip != null)
            {
                audioSource.clip = clip;
                audioSource.volume = Mathf.Clamp01(next.Volume * MASTER_VOLUME);
                audioSource.Play();
                Debug.Log($"[{Plugin.MOD_NAME}] BaseballAudioManager: playing '{next.ClipName}'");
            }
            else
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BaseballAudioManager: clip not loaded: {next.ClipName}");
            }
        }

        private static void EnsureMessageHandler()
        {
            var nm = NetworkManager.Singleton;
            bool shouldRegister = nm?.CustomMessagingManager != null && nm.IsClient;

            if (shouldRegister && !messageHandlerRegistered)
            {
                nm.CustomMessagingManager.RegisterNamedMessageHandler(MSG_PLAY_SOUND, OnPlaySoundMessage);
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

        private sealed class BaseballAudioDriver : MonoBehaviour
        {
            private void Update()
            {
                Tick();
            }
        }
    }
}

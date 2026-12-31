#if !CLIENT_BUILD
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Decides when the clients show a scene (see Shared/Scenes.cs), and keeps the game waiting meanwhile. With
    // nobody on the field who can see them there are none, and the game goes on as fast as without them.
    public sealed class SceneServer : MonoBehaviour
    {
        private const float LINE_UP = 5.6f, RUN_OUT = 4f, CHANGE_SIDES = 5.4f, BATTER = 2.6f; // seconds
        private const float END_OF_PLAY = 0.9f; // stays in view before the next batter comes
        private const float GET_READY = 2.4f;   // from the last scene to the first pitch
        private const int RESULTS = 5;          // on a batter's card

        private static SceneServer instance;
        private static bool messageRegistered;

        private static readonly HashSet<ulong> audience = new HashSet<ulong>(); // clients that show scenes
        private static readonly HashSet<ulong> skipped = new HashSet<ulong>();  // of those, who has seen enough of these
        private static readonly Dictionary<ulong, List<BaseballResultSplashType>> results = new Dictionary<ulong, List<BaseballResultSplashType>>();
        private static readonly Dictionary<ulong, (int atBats, int hits)> tallies = new Dictionary<ulong, (int, int)>();

        private static float endsAt = float.MinValue;            // the scenes that are running
        private static ulong introduced = AtBatManager.NoBatter; // the batter in them
        private static ulong next = AtBatManager.NoBatter;       // one who is still waiting for theirs
        private static bool openingDue, saysPlayBall;
        private static float playBallAt = float.MaxValue;

        public static bool IsRunning => Time.time < endsAt;

        // Nobody can pitch before that.
        public static float ReadyAt => endsAt + GET_READY;

        // ── Lifecycle ────────────────────────────────────────────────────────

        public static void Initialize()
        {
            if (instance != null) return;
            var go = new GameObject("BaseballSceneServer");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<SceneServer>();

            ModeEvents.Subscribe<LevelSpawned>(OnLevelStarted);
            ModeEvents.Subscribe<GameStateChanged>(OnGamePhaseChanged);
            ServerHooks.SaysPlayBall = () => saysPlayBall || openingDue && IsAnyoneWatching();
            RegisterMessageHandler();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            ModeEvents.Unsubscribe<LevelSpawned>(OnLevelStarted);
            ModeEvents.Unsubscribe<GameStateChanged>(OnGamePhaseChanged);
            ServerHooks.SaysPlayBall = () => false;
            if (messageRegistered) NetworkManager.Singleton?.CustomMessagingManager?.UnregisterNamedMessageHandler(SceneProtocol.Audience);
            messageRegistered = false;

            audience.Clear();
            StartOver();
            openingDue = false;
            BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        private static void OnLevelStarted(LevelSpawned _) => RegisterMessageHandler();

        private static void OnGamePhaseChanged(GameStateChanged message)
        {
            if (!PuckApiCompat.TryGetGamePhaseChange(message, out _, out var phase)) return;
            if (phase == GamePhase.Warmup)
            {
                StartOver();
                openingDue = true;
            }
            else if (phase == GamePhase.Play) openingDue = false;
        }

        private static void StartOver()
        {
            endsAt = float.MinValue;
            introduced = next = AtBatManager.NoBatter;
            saysPlayBall = false;
            playBallAt = float.MaxValue;
            skipped.Clear();
            results.Clear();
            tallies.Clear();
        }

        // ── Messages ─────────────────────────────────────────────────────────

        private static void RegisterMessageHandler()
        {
            var nm = NetworkManager.Singleton;
            if (messageRegistered || nm?.CustomMessagingManager == null || !nm.IsServer) return;
            nm.CustomMessagingManager.RegisterNamedMessageHandler(SceneProtocol.Audience, OnAudience);
            messageRegistered = true;
        }

        private static void OnAudience(ulong sender, FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte what);
            if (what == SceneProtocol.Watching) audience.Add(sender);
            if (what != SceneProtocol.Skipped || !IsRunning) return;

            // It goes on as soon as nobody on the field is watching any more.
            skipped.Add(sender);
            if (Watching().Any(id => !skipped.Contains(id))) return;
            Debug.Log($"[{Plugin.MOD_NAME}] SceneServer: skipped");
            endsAt = Time.time;
            playBallAt = Mathf.Min(playBallAt, Time.time);
        }

        // Those on the field. Someone who only looks on has no say in when the game goes on.
        private static IEnumerable<ulong> Watching()
        {
            audience.IntersectWith(NetworkManager.Singleton.ConnectedClientsIds);
            return audience.Where(id => PositionManager.GetPositionForPlayer(PuckPlayers.ByClientId(id)) != BaseballPosition.None);
        }

        private static bool IsAnyoneWatching() => Watching().Any();

        // ── The scenes ───────────────────────────────────────────────────────

        // Called before the first inning, as soon as both teams are complete and in place.
        public static void Opening()
        {
            if (!openingDue) return;
            openingDue = false;
            if (!Play((SceneKind.LineUp, LINE_UP), (SceneKind.RunOut, RUN_OUT), (SceneKind.Batter, BATTER))) return;
            saysPlayBall = true;
            playBallAt = Time.time + LINE_UP + SceneProtocol.PlayBallAt;
        }

        // Called when any other half-inning begins, with its first batter in the box.
        public static void ChangeSides() => Play((SceneKind.ChangeSides, CHANGE_SIDES), (SceneKind.Batter, BATTER));

        // Called when somebody else is at bat than before.
        public static void OnNewBatter(ulong clientId)
        {
            if (!IsRunning || clientId != introduced) next = clientId;
        }

        private static bool Play(params (SceneKind kind, float seconds)[] scenes)
        {
            next = AtBatManager.NoBatter;
            Player batter = BatterManager.GetCurrentBatter();
            if (batter == null || InningManager.GameOver || !IsAnyoneWatching()) return false;

            introduced = batter.OwnerClientId;
            endsAt = Time.time + scenes.Sum(scene => scene.seconds);
            skipped.Clear();
            Debug.Log($"[{Plugin.MOD_NAME}] SceneServer: {string.Join(", ", scenes.Select(scene => scene.kind))} for {batter.Username} to {audience.Count} client(s)");

            results.TryGetValue(introduced, out var before);
            foreach (ulong client in audience)
            {
                using var writer = new FastBufferWriter(64, Allocator.Temp);
                writer.WriteValueSafe((byte)scenes.Length);
                foreach (var (kind, seconds) in scenes)
                {
                    writer.WriteValueSafe((byte)kind);
                    writer.WriteValueSafe((byte)Mathf.RoundToInt(seconds * 10f));
                }
                writer.WriteValueSafe(introduced);
                writer.WriteValueSafe((byte)BatterManager.PlaceInOrder(introduced));
                writer.WriteValueSafe((byte)(before?.Count ?? 0));
                if (before != null)
                    foreach (var result in before) writer.WriteValueSafe((byte)result);
                NetworkManager.Singleton.CustomMessagingManager.SendNamedMessage(SceneProtocol.Play, client, writer);
            }
            return true;
        }

        private void Update()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;
            if (Time.time >= playBallAt)
            {
                playBallAt = float.MaxValue;
                BaseballAudioManager.PlayPlayBall();
            }

            if (next == AtBatManager.NoBatter || openingDue || IsRunning) return;
            if (next == BatterManager.CurrentBatterClientId) Play((SceneKind.Pause, END_OF_PLAY), (SceneKind.Batter, BATTER));
            next = AtBatManager.NoBatter;
        }

        // How a time at bat ended, for the card of the next one.
        public static void Remember(ulong? batter, BaseballResultSplashType result)
        {
            if (!batter.HasValue) return;
            if (!results.TryGetValue(batter.Value, out var before)) results[batter.Value] = before = new List<BaseballResultSplashType>();
            before.Add(result);
            if (before.Count > RESULTS) before.RemoveAt(0);
            if (result != BaseballResultSplashType.Walk) CountAtBat(batter.Value, result >= BaseballResultSplashType.Single && result <= BaseballResultSplashType.HomeRun);
        }

        // Also for a batter who only got to first base because somebody else was out there. A walk is no time at bat.
        public static void CountAtBat(ulong batter, bool hit)
        {
            var (atBats, hits) = Tally(batter);
            tallies[batter] = (atBats + 1, hits + (hit ? 1 : 0));
        }

        public static (int atBats, int hits) Tally(ulong batter) => tallies.TryGetValue(batter, out var tally) ? tally : (0, 0);
    }
}
#endif

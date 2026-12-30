#if !SERVER_BUILD
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace PuckBaseball
{
    // Shows the scenes that the server announces (Shared/Scenes.cs) on this player's screen, with a camera of
    // its own. The game goes on behind them, but this player can't move until they are over or skipped.
    // It comes last in a frame: the game has to have moved everyone by then, and BatView the bat.
    [DefaultExecutionOrder(1000)]
    public sealed class SceneView : MonoBehaviour
    {
        // EndOfPlay and Hold are the first moment of a scene, in which players still see how the play ended.
        private enum Shot { Game, EndOfPlay, White, LineUp, RunOut, Hold, Change, Batter }

        private readonly struct Take
        {
            public readonly Shot Shot;
            public readonly float From, Until;  // seconds

            public Take(Shot shot, float from, float seconds)
            {
                Shot = shot;
                From = from;
                Until = from + seconds;
            }
        }

        private const float FADE = 0.3f;        // seconds, from one shot to the next
        private const float WHITE_UP = 0.25f, WHITE_DOWN = 0.4f;
        private const float HOLD = 1.5f, CHANGE_EARLY = 0.3f; // the word comes when the umpire's call is gone, just before the view changes
        private const float WIDEST = 55f;       // degrees to each side. A very wide screen shows less above and below

        // Metres. The line-up starts in front of the plate, with a row on each side of the way to the mound.
        private const float ROW_ASIDE = 1.6f, ROW_NEAR = 4f, ROW_LENGTH = 10.4f, MIN_GAP = 1.3f, MAX_GAP = 2.2f;
        private const float LAST_PAIR = 0.75f;  // seconds that the last two stay in view
        private const float BENCH_ASIDE = 26f, BENCH_BEHIND = 5.5f;
        private const float WALK = 2.2f, WALK_ASIDE = 3.4f, WALK_BEHIND = 0.6f; // the batter, in m/s and from the box

        private static SceneView instance;
        private static bool handlerRegistered, told;

        private readonly SceneActors actors = new SceneActors();
        private readonly List<Take> takes = new List<Take>();   // empty: no scene
        private int current;            // of those
        private float shown;            // seconds into it, in the last frame
        private float startedAt, cutAt;

        private ulong batterId;
        private int placeInOrder;
        private readonly List<BaseballResultSplashType> results = new List<BaseballResultSplashType>();
        private List<Player>[] rows;    // of the line-up, from the plate

        private Camera film;
        private UniversalAdditionalCameraData filmSettings;
        private Volume steady;          // no motion blur, which smears the first picture after every jump
        private SceneCards cards;
        private BaseCamera copied, dimmed; // the game's cameras: the one ours is like, and the one that is off meanwhile
        private bool filming;
        private bool moved;             // this player was put somewhere else at the end of the play

        // The scene hides the game.
        public static bool IsCovering => instance != null && instance.filming;

        // The count comes with "Play ball".
        public static bool HidesCount => IsCovering && (instance.Now == Shot.LineUp || instance.Now == Shot.RunOut && instance.shown < SceneProtocol.PlayBallAt);

        private Shot Now => takes[current].Shot;

        // ---- lifecycle ----

        public static void Initialize()
        {
            if (instance != null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
            var go = new GameObject("BaseballSceneView");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<SceneView>();
            instance.Build();

            ModeEvents.Subscribe<LevelSpawned>(OnLevelSpawned);
            ModeEvents.Subscribe<LevelDespawned>(OnLevelDespawned);
            ModeEvents.Subscribe<GameStateChanged>(OnGamePhaseChanged);
            RegisterHandler();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            ModeEvents.Unsubscribe<LevelSpawned>(OnLevelSpawned);
            ModeEvents.Unsubscribe<LevelDespawned>(OnLevelDespawned);
            ModeEvents.Unsubscribe<GameStateChanged>(OnGamePhaseChanged);
            if (handlerRegistered) NetworkManager.Singleton?.CustomMessagingManager?.UnregisterNamedMessageHandler(SceneProtocol.Play);
            handlerRegistered = false;

            instance.Stop();
            Destroy(instance.gameObject);
            instance = null;
        }

        private static void OnLevelSpawned(LevelSpawned _) => RegisterHandler();

        private static void OnLevelDespawned(LevelDespawned _) => instance?.Stop();

        private static void OnGamePhaseChanged(GameStateChanged message)
        {
            if (!PuckApiCompat.TryGetGamePhaseChange(message, out _, out var phase)) return;
            if (phase != GamePhase.PreGame && phase != GamePhase.FaceOff && phase != GamePhase.Play) instance?.Stop();
        }

        private static void RegisterHandler()
        {
            var nm = NetworkManager.Singleton;
            if (handlerRegistered || nm?.CustomMessagingManager == null || nm.IsServer) return;
            nm.CustomMessagingManager.RegisterNamedMessageHandler(SceneProtocol.Play, OnPlay);
            handlerRegistered = true;
            told = false;
        }

        private static bool Tell(byte what)
        {
            var nm = NetworkManager.Singleton;
            if (nm?.CustomMessagingManager == null || !nm.IsConnectedClient) return false;
            using var writer = new FastBufferWriter(1, Allocator.Temp);
            writer.WriteValueSafe(what);
            nm.CustomMessagingManager.SendNamedMessage(SceneProtocol.Audience, NetworkManager.ServerClientId, writer);
            return true;
        }

        private void Build()
        {
            cards = SceneCards.Create(transform);
            var go = new GameObject("Camera") { tag = "MainCamera" }; // the game looks for one with that tag
            go.transform.SetParent(transform, false);
            film = go.AddComponent<Camera>();
            film.enabled = false;
            filmSettings = go.AddComponent<UniversalAdditionalCameraData>();

            steady = go.AddComponent<Volume>();
            steady.enabled = false;
            steady.priority = 100f;
            steady.sharedProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            steady.sharedProfile.Add<MotionBlur>().intensity.Override(0f);
        }

        private void OnDestroy()
        {
            foreach (var effect in steady.sharedProfile.components) Destroy(effect);
            Destroy(steady.sharedProfile);
        }

        // ---- the course of a scene ----

        private static void OnPlay(ulong _, FastBufferReader reader)
        {
            if (instance != null) instance.Begin(reader);
        }

        private void Begin(FastBufferReader reader)
        {
            Stop();
            BaseCamera eye = CameraManager.GetActiveCamera();
            if (!IsInGame(eye) || PuckPlayers.Local == null) return;

            reader.ReadValueSafe(out byte count);
            for (int i = 0; i < count; i++)
            {
                reader.ReadValueSafe(out byte kind);
                reader.ReadValueSafe(out byte tenths);
                float seconds = tenths * 0.1f;
                switch ((SceneKind)kind)
                {
                    case SceneKind.LineUp:
                        Add(Shot.White, WHITE_UP);
                        Add(Shot.LineUp, seconds - WHITE_UP);
                        break;
                    case SceneKind.ChangeSides:
                        Add(Shot.Hold, HOLD);
                        Add(Shot.Change, seconds - HOLD);
                        break;
                    case SceneKind.RunOut: Add(Shot.RunOut, seconds); break;
                    case SceneKind.Batter: Add(Shot.Batter, seconds); break;
                    default: Add(Shot.EndOfPlay, seconds); break; // or one that only a newer version knows
                }
            }
            Add(Shot.Game, FADE);

            reader.ReadValueSafe(out batterId);
            reader.ReadValueSafe(out byte place);
            reader.ReadValueSafe(out byte before);
            placeInOrder = place;
            results.Clear();
            for (int i = 0; i < before; i++)
            {
                reader.ReadValueSafe(out byte result);
                results.Add((BaseballResultSplashType)result);
            }

            current = 0;
            shown = 0f;
            moved = false;
            rows = null;
            startedAt = Time.unscaledTime;
            cutAt = float.MinValue;
            actors.Begin();
            if (eye != null) Copy(eye);
        }

        private void Add(Shot shot, float seconds) =>
            takes.Add(new Take(shot, takes.Count > 0 ? takes[takes.Count - 1].Until : 0f, seconds));

        private void Stop()
        {
            if (takes.Count == 0) return;
            takes.Clear();
            filming = false;
            Switch(null);
            actors.Release();
            cards.Blank();
            cards.Forget();
        }

        // Whoever picks a position or a team has other things to do. A character that comes back brings a new
        // camera, and there is none for a few frames.
        private static bool IsInGame(BaseCamera eye) => eye == null || eye.Type == GameCameraType.Player || eye.Type == GameCameraType.Spectator;

        private void LateUpdate()
        {
            if (handlerRegistered && !told) told = Tell(SceneProtocol.Watching);

            BaseCamera eye = CameraManager.GetActiveCamera();
            if (eye != null && eye != copied && IsInGame(eye)) Copy(eye);
            actors.Remember(eye);
            if (takes.Count == 0) return;
            if (!IsInGame(eye) || PitchView.LastPitch > startedAt)
            {
                Stop();
                return;
            }
            if (filming && WantsToSkip())
            {
                startedAt = Time.unscaledTime - takes[takes.Count - 1].From;
                Tell(SceneProtocol.Skipped);
            }

            float now = Time.unscaledTime - startedAt;
            int next = current;
            while (next < takes.Count && now >= takes[next].Until) next++;
            if (next == takes.Count)
            {
                Stop();
                return;
            }

            if (next != current)
            {
                if (Now != Shot.White)
                {
                    // The last picture of this shot again, for the next one to fade in over
                    Show(shown, eye);
                    TakeStill();
                    actors.Release();
                    cutAt = Time.unscaledTime;
                }
                current = next;
            }
            shown = now - takes[current].From;
            Show(shown, eye);
            cards.Still(1f - (Time.unscaledTime - cutAt) / FADE);
            actors.EndFrame();
            Switch(eye);
        }

        private static bool WantsToSkip() => InputManager.JumpAction != null && InputManager.JumpAction.WasPerformedThisFrame() && !GlobalStateManager.UIState.IsGameInputBlocked;

        private void Show(float t, BaseCamera eye)
        {
            Take take = takes[current];
            float length = take.Until - take.From;
            Player batter = PuckPlayers.ByClientId(batterId);
            if (batter != null && batter.PlayerBody == null) batter = null;

            // The server moves the last batter to the bench and the next one to the plate at once. Their own view
            // stays where it was until the next shot.
            if (eye == null || actors.EyeJumped) moved = true;

            cards.Blank();
            filming = true;
            switch (take.Shot)
            {
                case Shot.LineUp: ShowLineUp(t, length); break;
                case Shot.RunOut: ShowRunOut(t, batter); break;
                case Shot.Hold:
                    ShowHold();
                    cards.Change(t - HOLD + CHANGE_EARLY);
                    break;
                case Shot.Change: ShowChange(t, length); break;
                case Shot.Batter when batter != null: ShowBatter(t, length, batter); break;

                case Shot.EndOfPlay when moved: ShowHold(); break;

                default:
                    filming = false;
                    if (eye != null) FilmAsEye(new Pose(eye.transform.position, eye.transform.rotation)); // for TakeStill
                    if (take.Shot == Shot.EndOfPlay && batter != null) actors.Hide(batter);
                    if (take.Shot == Shot.White) cards.White(t / WHITE_UP);
                    break;
            }
            actors.ShowSelf(filming && take.Shot != Shot.Hold && take.Shot != Shot.EndOfPlay);
            if (filming && InputManager.JumpAction != null) cards.Hint($"{InputManager.GetKeyBindDisplayString(InputManager.JumpAction)}: skip");
        }

        // ---- the shots ----

        // Both teams stand in two rows. The camera backs away between them, and everyone it passes turns to it.
        private void ShowLineUp(float t, float length)
        {
            if (rows == null)
            {
                rows = new[] { Row(PlayerTeam.Blue), Row(PlayerTeam.Red) };
                BaseballAudioManager.PlayCrowd();
            }
            int pairs = Mathf.Max(1, rows[0].Count, rows[1].Count);
            float gap = Mathf.Clamp(ROW_LENGTH / Mathf.Max(1, pairs - 1), MIN_GAP, MAX_GAP);

            float at = Mathf.Lerp(ROW_NEAR + (pairs - 1) * gap + 0.5f, ROW_NEAR - 2.1f, SoftStop(t / (length - LAST_PAIR)));
            Vector3 eye = Spot(0f, 1.1f, at);
            Film(eye, Spot(0f, 7.1f, at + 36f), 60f);

            for (int side = 0; side < 2; side++)
            {
                float across = side == 0 ? -1f : 1f;
                Quaternion facing = StrikeZoneShape.Rotation * Quaternion.LookRotation(new Vector3(-across, 0f, -0.7f));
                for (int i = 0; i < rows[side].Count; i++)
                {
                    float along = ROW_NEAR + i * gap;
                    float hop = Mathf.Sin(Mathf.Clamp01((along - at - 0.5f) / 1.3f) * Mathf.PI) * 0.1f;
                    actors.Place(rows[side][i], actors.OnGround(Spot(across * ROW_ASIDE, 0f, along)) + Vector3.up * hop, facing, eye, false);
                }
            }
            cards.White(1f - t / WHITE_DOWN);
        }

        // From the plate: this player, then other people, then bots. The last pair is the one that stays in view.
        private static List<Player> Row(PlayerTeam team) => PuckPlayers.All
            .Where(player => player.Team == team && player.PlayerBody != null)
            .OrderBy(player => player == PuckPlayers.Local ? 0 : BotIdentity.IsFakeClientId(player.OwnerClientId) ? 2 : 1).ToList();

        // Fast at first, and slowing down for the last fifth
        private static float SoftStop(float part)
        {
            const float SLOWS = 0.2f, PACE = 1f / (1f - SLOWS / 2f);
            part = Mathf.Clamp01(part);
            return part < 1f - SLOWS ? part * PACE : 1f - PACE * (1f - part) * (1f - part) / (2f * SLOWS);
        }

        // From above the plate: the fielders run to their places, and the umpire has the word.
        private void ShowRunOut(float t, Player batter)
        {
            float sinks = Mathf.SmoothStep(0f, 1f, t / 2.2f);
            Film(Vector3.Lerp(new Vector3(14f, 16f, -14.5f), new Vector3(8.5f, 9.5f, -8.5f), sinks),
                Vector3.Lerp(new Vector3(-16f, 0f, 16f), new Vector3(-9f, 0f, 9.5f), sinks), 60f);

            foreach (var player in OnField())
            {
                if (player.Team != InningManager.FieldingTeam) continue;
                Pose place = SceneActors.PoseOf(player);
                Vector3 way = Spot(player.Team == PlayerTeam.Blue ? BENCH_ASIDE : -BENCH_ASIDE, place.position.y, -BENCH_BEHIND) - place.position;
                float far = Mathf.Min(way.magnitude, SceneActors.Speed * (2f + player.OwnerClientId % 5 * 0.32f));
                actors.Run(player, new Pose(place.position + way.normalized * far, Quaternion.LookRotation(-way)), place, t + 0.6f);
            }
            if (batter != null) actors.Run(batter, WalkFrom(batter, out Pose box), box, 0f);
            cards.PlayBall(t - SceneProtocol.PlayBallAt);
        }

        // How the play ended, from where this player saw it
        private void ShowHold()
        {
            if (!actors.Eye.HasValue)
            {
                filming = false;
                return;
            }
            FilmAsEye(actors.Eye.Value);
            foreach (var player in OnField()) actors.Freeze(player);
        }

        // From high above right field: those who were in the field run in, and the others out.
        private void ShowChange(float t, float length)
        {
            Film(new Vector3(-3f, 13f, 78f), Vector3.Lerp(new Vector3(-14f, 0f, 12f), new Vector3(-20f, 0f, 14f), t / length), 50f);
            foreach (var player in OnField()) actors.Run(player, actors.Before(player), SceneActors.PoseOf(player), t + 0.4f - player.OwnerClientId % 6 * 0.1f);
            cards.Change(t + CHANGE_EARLY);
        }

        // The next batter walks to the plate, seen from the mound's side of it.
        private void ShowBatter(float t, float length, Player batter)
        {
            float side = SideOf(batter);
            Film(Spot(-0.48f * side, 1.1f, Mathf.Lerp(4.05f, 3.75f, t / length)), Spot(-1.18f * side, 1.35f, -1f), 45f);
            actors.Run(batter, WalkFrom(batter, out Pose box), box, t + 0.3f, WALK);
            cards.Batter(batter, placeInOrder, results, t - 0.25f);
        }

        private static float SideOf(Player batter) => batter.Handedness == PlayerHandedness.Left ? -1f : 1f;

        private static Pose WalkFrom(Player batter, out Pose box)
        {
            box = SceneActors.PoseOf(batter);
            Vector3 spot = Batting.Spot(batter.Handedness);
            if (new Vector2(box.position.x - spot.x, box.position.z - spot.z).magnitude > 1f) box = new Pose(spot, Batting.Facing(batter.Handedness)); // not there yet
            Vector3 way = StrikeZoneShape.Rotation * new Vector3(-WALK_ASIDE * SideOf(batter), 0f, -WALK_BEHIND);
            return new Pose(box.position + way, Quaternion.LookRotation(-way));
        }

        private static IEnumerable<Player> OnField() => PuckPlayers.All.Where(player => player.PlayerBody != null);

        // Metres to the right of a batter who looks at the mound, above the ground, and from the plate towards the mound
        private static Vector3 Spot(float across, float up, float along)
        {
            Vector3 at = StrikeZoneShape.Center + StrikeZoneShape.Rotation * new Vector3(across, 0f, along);
            return new Vector3(at.x, up, at.z);
        }

        // ---- the camera ----

        private void Film(Vector3 from, Vector3 at, float fieldOfView)
        {
            film.transform.SetPositionAndRotation(from, Quaternion.LookRotation(at - from));
            film.fieldOfView = Mathf.Min(fieldOfView, Mathf.Atan(Mathf.Tan(WIDEST * Mathf.Deg2Rad) * Screen.height / Screen.width) * 2f * Mathf.Rad2Deg);
        }

        private void FilmAsEye(Pose eye)
        {
            film.transform.SetPositionAndRotation(eye.position, eye.rotation);
            film.fieldOfView = SettingsManager.Fov;
        }

        // Ours sees what the game's does: layers, distance, effects.
        private void Copy(BaseCamera eye)
        {
            copied = eye;
            film.CopyFrom(eye.UnityCamera);
            film.targetTexture = null;
            if (!eye.TryGetComponent<UniversalAdditionalCameraData>(out var settings)) return;
            JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(settings), filmSettings);
            filmSettings.volumeTrigger = null;
        }

        private void Switch(BaseCamera eye)
        {
            if (dimmed != null && (dimmed != eye || !filming)) dimmed.UnityCamera.enabled = dimmed.IsEnabled;
            dimmed = filming ? eye : null;
            if (dimmed != null) dimmed.UnityCamera.enabled = false;
            film.enabled = steady.enabled = filming;
        }

        private void TakeStill()
        {
            var pipeline = UniversalRenderPipeline.asset;
            film.targetTexture = cards.NewPicture(pipeline != null ? pipeline.msaaSampleCount : 1);
            steady.enabled = true;
            try { film.Render(); }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] SceneView: no fade: {ex.Message}");
                cards.Forget();
            }
            film.targetTexture = null;
        }
    }

    // The game's own overlays. It asks them every frame, so they come back by themselves.
    [HarmonyPatch]
    public static class SceneOverlayPatch
    {
        [HarmonyTargetMethods]
        public static IEnumerable<MethodBase> TargetMethods() =>
            new[] { typeof(UIHUD), typeof(UIUsernames) }.Select(view => AccessTools.PropertyGetter(view, "ShouldBeVisible"));

        [HarmonyPostfix]
        public static void Postfix(ref bool __result) => __result &= !SceneView.IsCovering;
    }

    // Nobody walks around behind a scene.
    [HarmonyPatch(typeof(PlayerInput), "UpdateInputs")]
    public static class SceneStandStillPatch
    {
        [HarmonyPostfix]
        public static void Postfix(PlayerInput __instance)
        {
            if (!SceneView.IsCovering) return;
            __instance.MoveInput.ClientValue = Vector2.zero;
            foreach (var held in new[] { __instance.SprintInput, __instance.SlideInput, __instance.StopInput, __instance.TrackInput, __instance.LookInput, __instance.ExtendLeftInput, __instance.ExtendRightInput })
                held.ClientValue = false;
        }
    }

    [HarmonyPatch(typeof(PlayerInput), "OnJumpActionPerformed")]
    public static class SceneSkipPatch
    {
        [HarmonyPrefix]
        public static bool Prefix() => !SceneView.IsCovering;
    }
}
#endif

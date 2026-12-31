#if !SERVER_BUILD
using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.UI;

namespace PuckBaseball
{
    // The board at the top of the screen, in place of the game's own: inning, runs, who is at bat, and between the
    // runs the pitch clock. The game has a time there that means nothing in baseball. After the game it gets another
    // row, which says who has won.
    public sealed class ScoreBarUI : MonoBehaviour
    {
        // Pixels from the middle of the upper edge. Any higher, and the list of players (Tab) would lie on the runs as
        // soon as there are 13 of them.
        private const float WIDTH = 480f, HEAD = 34f, LINE = 3f, BODY = 62f, HEIGHT = HEAD + LINE + BODY;
        private const float FACE_X = 172f, RUNS_X = 98f, BODY_Y = HEAD + LINE + BODY / 2f;
        private const float FACE_WIDTH = 46f, FACE_HEIGHT = 55f;
        private const float WINNER = 48f;   // the row for that

        private const int HURRY = 5;          // seconds left on the clock
        private const float PULSE = 0.3f;     // seconds, for a number that has changed
        private const float LOOK_EVERY = 0.1f;

        private static readonly Color HurryColor = new Color(1f, 0.55f, 0.2f);

        private static ScoreBarUI instance;
        private static bool handlerRegistered;

        // The pitch clock, as the server said last. In between it goes on by itself.
        private static bool isClockOn;
        private static float clockEndsAt;

        private readonly List<Object> made = new List<Object>();
        private HudLayer layer;
        private Image blueBats, redBats;
        private Number blueRuns, redRuns, clock;
        private Text title, winner;
        private HudPanel board;
        private bool? isOver;
        private string inning, time;          // what it says. No inning: no game is on
        private bool hurry;
        private float nextLook;

        // Instead of the game's own
        public static bool IsThere => instance != null;

        // Seconds until the pitcher has to have pitched, or -1.
        private static int SecondsLeft => isClockOn ? Mathf.Max(0, Mathf.CeilToInt(clockEndsAt - Time.unscaledTime)) : -1;

        // ---- lifecycle ----

        public static void Initialize()
        {
            if (instance != null || SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null) return;
            var go = new GameObject("BaseballScoreBarUI");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<ScoreBarUI>();
            instance.Build();
            ModeEvents.Subscribe<LevelSpawned>(OnLevelSpawned);
            ModeEvents.Subscribe<LevelDespawned>(OnLevelDespawned);
            RegisterHandler();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            ModeEvents.Unsubscribe<LevelSpawned>(OnLevelSpawned);
            ModeEvents.Unsubscribe<LevelDespawned>(OnLevelDespawned);
            UnregisterHandler();
            ScoreboardModBridge.Release();
            foreach (var thing in instance.made) Destroy(thing);
            BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        private static void OnLevelSpawned(LevelSpawned _) => RegisterHandler();
        private static void OnLevelDespawned(LevelDespawned _) => UnregisterHandler();

        private static void RegisterHandler()
        {
            var messaging = NetworkManager.Singleton?.CustomMessagingManager;
            if (handlerRegistered || messaging == null) return;
            messaging.RegisterNamedMessageHandler(PitchClockProtocol.MessageName, OnPitchClock);
            handlerRegistered = true;
        }

        private static void UnregisterHandler()
        {
            if (handlerRegistered) NetworkManager.Singleton?.CustomMessagingManager?.UnregisterNamedMessageHandler(PitchClockProtocol.MessageName);
            handlerRegistered = isClockOn = false;
        }

        private static void OnPitchClock(ulong _, FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte on);
            reader.ReadValueSafe(out byte left);
            isClockOn = on != 0;
            clockEndsAt = Time.unscaledTime + left;
        }

        // ---- every frame ----

        private void LateUpdate()
        {
            if (Time.unscaledTime >= nextLook)
            {
                nextLook = Time.unscaledTime + LOOK_EVERY;
                Look();
            }
            ScoreboardModBridge.Tick(inning, inning != null ? time : null);
            layer.Hidden = SceneView.HidesCount || ScoreboardModBridge.IsOn;
            blueRuns.Tick();
            redRuns.Tick();
            clock.Tick();
        }

        private void Look()
        {
            GameState game = GlobalStateManager.GameState;
            bool playing = game.Phase == GamePhase.FaceOff || game.Phase == GamePhase.Play;
            int left = playing ? SecondsLeft : -1;
            hurry = left >= 0 && left <= HURRY;

            inning = InningManager.GameOver ? "FINAL" : playing ? $"{(InningManager.Half == 0 ? "TOP" : "BOT")} {InningManager.Inning}" : null;
            time = left >= 0 ? $"{left / 60}:{left % 60:00}" : "-";
            // Before a game it is the time until it begins.
            if (game.Phase == GamePhase.Warmup || game.Phase == GamePhase.PreGame) time = TimeUtils.FormatClock(game.Tick);

            title.text = inning ?? GameplayUtils.GetHumanizedGamePhase(game.Phase, game.Period, game.IsOvertime);
            blueBats.enabled = playing && !InningManager.GameOver && InningManager.BattingTeam == PlayerTeam.Blue;
            redBats.enabled = playing && !InningManager.GameOver && InningManager.BattingTeam == PlayerTeam.Red;
            blueRuns.Show(InningManager.HomeRuns.ToString(), Color.white, 0.5f);
            redRuns.Show(InningManager.AwayRuns.ToString(), Color.white, 0.5f);
            clock.Show(time, hurry ? HurryColor : Color.white, hurry ? 0.2f : 0f);
            Resize(InningManager.GameOver);
        }

        private void Resize(bool over)
        {
            if (over == isOver) return;
            isOver = over;
            float height = HEIGHT + (over ? WINNER : 0f);
            board.rectTransform.sizeDelta = new Vector2(WIDTH, height);
            board.Shape(height * Hud.Slant, height * Hud.Slant, (HEAD, Hud.Bar), (LINE, Hud.Line), (BODY, Hud.Panel), (height - HEIGHT, Hud.Bar));
            PlayerTeam won = InningManager.HomeRuns > InningManager.AwayRuns ? PlayerTeam.Blue : PlayerTeam.Red;
            winner.text = over ? $"{won.ToString().ToUpperInvariant()} WINS!" : "";
            winner.color = Hud.Ink(won);
        }

        // One that jumps when it changes
        private sealed class Number
        {
            private readonly Text label;
            private float changedAt = -10f, jump;

            public Number(Text label) => this.label = label;

            public void Show(string text, Color color, float jump)
            {
                if (label.text != text)
                {
                    if (label.text != "") changedAt = Time.unscaledTime;
                    label.text = text;
                }
                label.color = color;
                this.jump = jump;
            }

            public void Tick()
            {
                float over = Mathf.Clamp01((Time.unscaledTime - changedAt) / PULSE);
                label.rectTransform.localScale = Vector3.one * (1f + jump * (1f - over) * (1f - over));
            }
        }

        // ---- building ----

        private void Build()
        {
            layer = HudLayer.Create(transform, "Board", HudLayer.Board);
            var top = new Vector2(0.5f, 1f);
            this.board = Hud.Sheet(layer.transform, "Score", top, Vector2.zero, new Vector2(WIDTH, HEIGHT), 0f, 0f);
            Transform board = this.board.transform;

            title = Label(board, "Title", 0f, HEAD / 2f, 25, Hud.Gold);
            winner = Label(board, "Winner", 0f, HEIGHT + WINNER / 2f, 36, Color.white);
            Sprite arrow = ScoreCountUI.Arrow(made);
            blueBats = Lamp(board, arrow, -FACE_X);
            redBats = Lamp(board, arrow, FACE_X);
            Face(board, "face_blue.png", -FACE_X);
            Face(board, "face_red.png", FACE_X);
            blueRuns = new Number(Label(board, "Blue runs", -RUNS_X, BODY_Y, 50, Color.white));
            redRuns = new Number(Label(board, "Red runs", RUNS_X, BODY_Y, 50, Color.white));
            clock = new Number(Label(board, "Clock", 0f, BODY_Y, 42, Color.white));
            Resize(false);
        }

        // The numbers are placed by their middle, so that they grow out of it.
        private static Text Label(Transform board, string name, float x, float y, int size, Color color)
        {
            Text label = Hud.Label(board, name, new Vector2(0.5f, 1f), new Vector2(x, -y), new Vector2(120f, 60f), size, color, TextAnchor.MiddleCenter);
            label.rectTransform.pivot = new Vector2(0.5f, 0.5f);
            return label;
        }

        private static Image Lamp(Transform board, Sprite sprite, float x)
        {
            var image = new GameObject("At bat").AddComponent<Image>();
            image.sprite = sprite;
            image.color = Hud.Gold;
            image.raycastTarget = false;
            Hud.Place(image.rectTransform, board, new Vector2(0.5f, 1f), new Vector2(x, -3f), new Vector2(30f, 30f));
            return image;
        }

        private void Face(Transform board, string file, float x)
        {
            Texture2D texture = Hud.Load(file);
            if (texture != null) made.Add(texture);
            Hud.Picture(board, "Face", texture, new Vector2(0.5f, 1f), new Vector2(x, -(BODY_Y - FACE_HEIGHT / 2f)), new Vector2(FACE_WIDTH, FACE_HEIGHT));
        }
    }

    // It would show the runs a second time, and count down from an hour.
    [HarmonyPatch(typeof(UIGameState), "ShouldBeVisible", MethodType.Getter)]
    public static class GameBoardPatch
    {
        [HarmonyPostfix]
        public static void Postfix(ref bool __result) => __result &= !ScoreBarUI.IsThere;
    }
}
#endif

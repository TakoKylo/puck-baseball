#if !SERVER_BUILD
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace PuckBaseball
{
    // Balls, strikes, outs and occupied bases on the left, inning, runs and the batting team on the right.
    // The picture is one strip across a 1920x1080 screen with everything switched off; its two ends
    // are placed separately, and lights are laid over it. Positions are pixels in that strip.
    public class ScoreCountUI : MonoBehaviour
    {
        private const string AssetPath = "assets/puckbaseballui/score_count_ui.png";
        private const float STRIP_WIDTH = 1920f, STRIP_HEIGHT = 151f;
        private const float LEFT_WIDTH = 480f, RIGHT_START = 1344f;
        private const float LEFT_TOP = 572f;   // just below the chat
        private const float BESIDE_VOTES = 400f; // the game lists votes right there, that wide, when the chat is long
        private const float RIGHT_TOP = 173f;

        internal static readonly Color BallColor   = new Color(0.36f, 0.86f, 0.38f);
        internal static readonly Color StrikeColor = new Color(1f, 0.82f, 0.2f);
        internal static readonly Color OutColor    = new Color(0.95f, 0.28f, 0.24f);

        private static ScoreCountUI instance;

        private readonly List<UnityEngine.Object> made = new List<UnityEngine.Object>();
        private readonly List<Image> balls = new List<Image>(), strikes = new List<Image>(), outs = new List<Image>(), bases = new List<Image>();
        private Image blueBats, redBats;
        private Text blueRuns, redRuns, inning;
        private GameObject canvasGo;
        private RectTransform count;

        public static void Initialize()
        {
            if (instance != null) return;
            var go = new GameObject("BaseballScoreCountUI");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<ScoreCountUI>();

            ModeEvents.Subscribe<LevelSpawned>(instance.OnLevelSpawned);
            ModeEvents.Subscribe<LevelDespawned>(instance.OnLevelDespawned);
            AtBatManager.OnCountChanged += instance.Refresh;
            InningManager.OnStateChanged += instance.Refresh;
        }

        public static void Shutdown()
        {
            if (instance == null) return;

            AtBatManager.OnCountChanged -= instance.Refresh;
            InningManager.OnStateChanged -= instance.Refresh;
            try
            {
                ModeEvents.Unsubscribe<LevelSpawned>(instance.OnLevelSpawned);
                ModeEvents.Unsubscribe<LevelDespawned>(instance.OnLevelDespawned);
            }
            catch { }

            instance.RemoveCanvas();
            Destroy(instance.gameObject);
            instance = null;
        }

        private void OnLevelSpawned(LevelSpawned _)
        {
            if (canvasGo == null) BuildCanvas();
        }

        private void OnLevelDespawned(LevelDespawned _) => RemoveCanvas();

        private void RemoveCanvas()
        {
            if (canvasGo != null) Destroy(canvasGo);
            canvasGo = null;
            foreach (var thing in made) Destroy(thing);
            made.Clear();
            balls.Clear();
            strikes.Clear();
            outs.Clear();
            bases.Clear();
        }

        // Out of the way of a vote, for as long as this player sees one
        private void Update()
        {
            if (count == null) return;
            Player me = PuckPlayers.Local;
            float x = VoteRegistry.HasTeamVote(me != null ? me.Team : PlayerTeam.None) ? BESIDE_VOTES : 0f;
            if (count.anchoredPosition.x != x) count.anchoredPosition = new Vector2(x, -LEFT_TOP);
        }

        private void Refresh()
        {
            if (canvasGo == null) return;

            Light(balls, AtBatManager.Balls);
            Light(strikes, AtBatManager.Strikes);
            Light(outs, InningManager.Outs);
            for (int i = 0; i < bases.Count; i++) bases[i].enabled = (AtBatManager.Bases & (1 << i)) != 0;

            blueBats.enabled = InningManager.BattingTeam == PlayerTeam.Blue;
            redBats.enabled = !blueBats.enabled;
            blueRuns.text = InningManager.HomeRuns.ToString();
            redRuns.text = InningManager.AwayRuns.ToString();
            inning.text = InningManager.GameOver ? "FINAL" : $"{(InningManager.Half == 0 ? "TOP" : "BOT")} {InningManager.Inning}";
        }

        private static void Light(List<Image> lights, int count)
        {
            for (int i = 0; i < lights.Count; i++) lights[i].enabled = i < count;
        }

        // ---- building ----

        private void BuildCanvas()
        {
            Sprite strip = LoadSprite();
            if (strip == null)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ScoreCountUI: sprite not found at '{AssetPath}'");
                return;
            }

            canvasGo = new GameObject("ScoreCountCanvas");
            canvasGo.transform.SetParent(transform, false);

            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 4500;

            // By height only, so that it isn't stretched on a wide screen.
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(STRIP_WIDTH, 1080f);
            scaler.matchWidthOrHeight = 1f;

            var left = count = Slice(strip, "Count", 0f, LEFT_WIDTH, new Vector2(0f, 1f), LEFT_TOP);
            var right = Slice(strip, "Runs", RIGHT_START, STRIP_WIDTH - RIGHT_START, new Vector2(1f, 1f), RIGHT_TOP);

            Sprite dot = Shape(made, p => 0.94f - p.magnitude);
            foreach (float x in new[] { 154f, 198f, 242f }) balls.Add(Lamp(left, dot, x, 30f, 25f, BallColor));
            foreach (float x in new[] { 154f, 198f }) strikes.Add(Lamp(left, dot, x, 75f, 25f, StrikeColor));
            foreach (float x in new[] { 154f, 198f }) outs.Add(Lamp(left, dot, x, 120f, 25f, OutColor));

            Sprite diamond = Shape(made, p => (0.98f - Mathf.Abs(p.x) - Mathf.Abs(p.y)) * 0.7f);
            bases.Add(Lamp(left, diamond, 395.5f, 76f, 29f, StrikeColor));
            bases.Add(Lamp(left, diamond, 360.5f, 45.5f, 29f, StrikeColor));
            bases.Add(Lamp(left, diamond, 327.5f, 76f, 29f, StrikeColor));

            // Pointing down at the face of the team at bat
            Sprite arrow = Shape(made, p => Mathf.Min(0.76f - p.y, (p.y + 0.76f) * 0.55f - Mathf.Abs(p.x) * 0.84f));
            blueBats = Lamp(right, arrow, 1482.5f - RIGHT_START, 28f, 38f, StrikeColor);
            redBats = Lamp(right, arrow, 1851f - RIGHT_START, 28f, 38f, StrikeColor);
            blueRuns = Number(right, 1585f - RIGHT_START, 104f, 54);
            redRuns = Number(right, 1733f - RIGHT_START, 104f, 54);
            inning = Number(right, 1659f - RIGHT_START, 25f, 32);
            inning.color = StrikeColor;

            Refresh();
            Debug.Log($"[{Plugin.MOD_NAME}] ScoreCountUI: canvas built");
        }

        private RectTransform Slice(Sprite strip, string name, float start, float width, Vector2 corner, float top)
        {
            var go = new GameObject(name);
            go.transform.SetParent(canvasGo.transform, false);

            Rect area = strip.textureRect;
            var image = go.AddComponent<RawImage>();
            image.texture = strip.texture;
            image.raycastTarget = false;
            image.uvRect = new Rect(
                (area.x + area.width * start / STRIP_WIDTH) / strip.texture.width,
                area.y / strip.texture.height,
                area.width * width / STRIP_WIDTH / strip.texture.width,
                area.height / strip.texture.height);

            var rect = image.rectTransform;
            rect.anchorMin = rect.anchorMax = rect.pivot = corner;
            rect.anchoredPosition = new Vector2(0f, -top);
            rect.sizeDelta = new Vector2(width, STRIP_HEIGHT);
            return rect;
        }

        private static Image Lamp(RectTransform parent, Sprite sprite, float x, float y, float size, Color color)
        {
            var image = Place(parent, "Lamp", x, y, new Vector2(size, size)).gameObject.AddComponent<Image>();
            image.sprite = sprite;
            image.color = color;
            image.raycastTarget = false;
            image.enabled = false;
            return image;
        }

        private static Text Number(RectTransform parent, float x, float y, int size)
        {
            var label = Place(parent, "Number", x, y, new Vector2(160f, 80f)).gameObject.AddComponent<Text>();
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            label.fontSize = size;
            label.fontStyle = FontStyle.Bold;
            label.alignment = TextAnchor.MiddleCenter;
            label.color = Color.white;
            label.raycastTarget = false;
            return label;
        }

        private static RectTransform Place(RectTransform parent, string name, float x, float y, Vector2 size)
        {
            var rect = new GameObject(name).AddComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            rect.anchoredPosition = new Vector2(x, -y);
            rect.sizeDelta = size;
            return rect;
        }

        // A white shape with soft edges. inside: distance to the edge, for points from -1 to 1.
        internal static Sprite Shape(List<UnityEngine.Object> made, Func<Vector2, float> inside)
        {
            const int size = 64;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                var point = new Vector2((x + 0.5f) / size * 2f - 1f, (y + 0.5f) / size * 2f - 1f);
                pixels[y * size + x] = new Color(1f, 1f, 1f, Mathf.Clamp01(inside(point) * size * 0.5f));
            }
            texture.SetPixels(pixels);
            texture.Apply();
            var sprite = Sprite.Create(texture, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f));
            made.Add(sprite);
            made.Add(texture);
            return sprite;
        }

        private static Sprite LoadSprite()
        {
            foreach (var b in AssetBundle.GetAllLoadedAssetBundles())
            {
                try
                {
                    var s = b.LoadAsset<Sprite>(AssetPath);
                    if (s != null) return s;

                    var t = b.LoadAsset<Texture2D>(AssetPath);
                    if (t != null)
                        return Sprite.Create(t, new Rect(0, 0, t.width, t.height), new Vector2(0.5f, 0.5f));
                }
                catch { }
            }
            return null;
        }
    }
}
#endif

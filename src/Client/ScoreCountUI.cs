#if !SERVER_BUILD
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace PuckBaseball
{
    // Balls, strikes, outs and occupied bases, on the left. The picture is one strip across a 1920x1080 screen
    // with everything switched off. Only its left end is used, and lights are laid over it. Positions are pixels
    // in that strip. The runs, which are at its other end, are on the board at the top (ScoreBarUI).
    public class ScoreCountUI : MonoBehaviour
    {
        private const string AssetPath = "assets/puckbaseballui/score_count_ui.png";
        private const float STRIP_WIDTH = 1920f, STRIP_HEIGHT = 151f;
        private const float WIDTH = 480f;
        private const float TOP = 572f;          // just below the chat
        private const float BESIDE_VOTES = 400f; // the game lists votes right there, that wide, when the chat is long

        internal static readonly Color BallColor   = new Color(0.36f, 0.86f, 0.38f);
        internal static readonly Color StrikeColor = new Color(1f, 0.82f, 0.2f);
        internal static readonly Color OutColor    = new Color(0.95f, 0.28f, 0.24f);

        private static ScoreCountUI instance;

        private readonly List<UnityEngine.Object> made = new List<UnityEngine.Object>();
        private readonly List<Image> balls = new List<Image>(), strikes = new List<Image>(), outs = new List<Image>(), bases = new List<Image>();
        private HudLayer layer;
        private RectTransform count;

        public static void Initialize()
        {
            if (instance != null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return; // its picture is in the splash's file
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
            BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        private void OnLevelSpawned(LevelSpawned _)
        {
            if (layer == null) BuildCanvas();
        }

        private void OnLevelDespawned(LevelDespawned _) => RemoveCanvas();

        private void RemoveCanvas()
        {
            if (layer != null) Destroy(layer.gameObject);
            layer = null;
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
            layer.Hidden = SceneView.HidesCount;
            Player me = PuckPlayers.Local;
            float x = VoteRegistry.HasTeamVote(me != null ? me.Team : PlayerTeam.None) ? BESIDE_VOTES : 0f;
            if (count.anchoredPosition.x != x) count.anchoredPosition = new Vector2(x, -TOP);
        }

        private void Refresh()
        {
            if (layer == null) return;

            Light(balls, AtBatManager.Balls);
            Light(strikes, AtBatManager.Strikes);
            Light(outs, InningManager.Outs);
            for (int i = 0; i < bases.Count; i++) bases[i].enabled = (AtBatManager.Bases & (1 << i)) != 0;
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

            layer = HudLayer.Create(transform, "Count", HudLayer.Count);
            Rect area = strip.textureRect;
            RawImage picture = Hud.Picture(layer.transform, "Count", strip.texture, new Vector2(0f, 1f), new Vector2(0f, -TOP), new Vector2(WIDTH, STRIP_HEIGHT));
            picture.uvRect = new Rect(area.x / strip.texture.width, area.y / strip.texture.height,
                area.width * WIDTH / STRIP_WIDTH / strip.texture.width, area.height / strip.texture.height);
            count = picture.rectTransform;

            Sprite dot = Shape(made, p => 0.94f - p.magnitude);
            foreach (float x in new[] { 154f, 198f, 242f }) balls.Add(Lamp(count, dot, x, 30f, 25f, BallColor));
            foreach (float x in new[] { 154f, 198f }) strikes.Add(Lamp(count, dot, x, 75f, 25f, StrikeColor));
            foreach (float x in new[] { 154f, 198f }) outs.Add(Lamp(count, dot, x, 120f, 25f, OutColor));

            Sprite diamond = Shape(made, p => (0.98f - Mathf.Abs(p.x) - Mathf.Abs(p.y)) * 0.7f);
            bases.Add(Lamp(count, diamond, 395.5f, 76f, 29f, StrikeColor));
            bases.Add(Lamp(count, diamond, 360.5f, 45.5f, 29f, StrikeColor));
            bases.Add(Lamp(count, diamond, 327.5f, 76f, 29f, StrikeColor));

            Refresh();
            Debug.Log($"[{Plugin.MOD_NAME}] ScoreCountUI: canvas built");
        }

        private static Image Lamp(RectTransform parent, Sprite sprite, float x, float y, float size, Color color)
        {
            var image = new GameObject("Lamp").AddComponent<Image>();
            image.sprite = sprite;
            image.color = color;
            image.raycastTarget = false;
            image.enabled = false;
            Hud.Place(image.rectTransform, parent, new Vector2(0f, 1f), new Vector2(x, -y), new Vector2(size, size)).pivot = new Vector2(0.5f, 0.5f);
            return image;
        }

        // Pointing down
        internal static Sprite Arrow(List<UnityEngine.Object> made) =>
            Shape(made, p => Mathf.Min(0.76f - p.y, (p.y + 0.76f) * 0.55f - Mathf.Abs(p.x) * 0.84f));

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

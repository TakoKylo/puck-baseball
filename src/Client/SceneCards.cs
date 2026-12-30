#if !SERVER_BUILD
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace PuckBaseball
{
    // What is painted over a scene: the fade from one picture to the next, "Play ball", "Change" and the batter's
    // card. Blank starts each frame, and whatever isn't asked for after that is gone.
    internal sealed class SceneCards : MonoBehaviour
    {
        // Pixels of a screen 1080 high
        private const float CARD_WIDTH = 620f, CARD_HEIGHT = 116f, CARD_BOTTOM = 96f, CARD_RISES = 46f;
        private const float WORDS_WIDTH = 760f, WORDS_BOTTOM = 446f;    // the lowest stripe is behind their feet
        private const float CHANGE_WIDTH = 620f, CHANGE_AT = 560f;

        private const float APPEARS = 0.25f, GOES = 0.25f;  // seconds
        public const float ChangeLasts = 1.9f;

        // "Play ball": seconds after the voice
        private const float STRIPES_IN = -0.2f, WORDS_IN = 0.15f, WORDS_GO = 1.65f, STRIPES_OUT = 1.8f;
        private const float WIPE = 0.32f, TUMBLE = 0.3f, GROW = 0.3f;

        private readonly List<Object> made = new List<Object>();
        private RawImage still;
        private Image white, change, tab;
        private SceneStripes stripes;
        private SceneWords words;
        private CanvasGroup card;
        private Text place, who, position, earlier, hint;
        private RenderTexture picture;

        public static SceneCards Create(Transform parent)
        {
            var go = new GameObject("BaseballSceneCards");
            go.transform.SetParent(parent, false);
            var cards = go.AddComponent<SceneCards>();
            cards.Build();
            return cards;
        }

        private void OnDestroy()
        {
            Forget();
            foreach (var thing in made)
                if (thing != null) Destroy(thing);
        }

        // ---- every frame ----

        public void Blank()
        {
            still.enabled = white.enabled = change.enabled = false;
            stripes.enabled = words.enabled = false;
            card.alpha = 0f;
            hint.text = "";
        }

        // The picture that the next one fades in over. SceneView renders into it.
        public RenderTexture NewPicture(int antiAliasing)
        {
            Forget();
            picture = RenderTexture.GetTemporary(Screen.width, Screen.height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB, Mathf.Max(1, antiAliasing));
            still.texture = picture;
            return picture;
        }

        public void Forget()
        {
            if (picture == null) return;
            still.texture = null;
            RenderTexture.ReleaseTemporary(picture);
            picture = null;
        }

        public void Still(float alpha)
        {
            if (picture == null || alpha <= 0f) return;
            still.enabled = true;
            still.color = new Color(1f, 1f, 1f, alpha);
        }

        public void White(float alpha)
        {
            if (alpha <= 0f) return;
            white.enabled = true;
            white.color = new Color(1f, 1f, 1f, alpha);
        }

        public void Hint(string text) => hint.text = text;

        // t: seconds after the umpire's voice
        public void PlayBall(float t)
        {
            float into = Mathf.Clamp01((t - STRIPES_IN) / WIPE), outOf = Mathf.Clamp01((t - STRIPES_OUT) / WIPE);
            stripes.enabled = into > 0f && outOf < 1f;
            if (stripes.enabled) stripes.Draw(into, outOf);

            words.enabled = t > WORDS_IN && t < WORDS_GO + GROW && words.texture != null;
            if (!words.enabled) return;
            float up = Mathf.Sin(Mathf.Clamp01((t - WORDS_IN) / TUMBLE) * Mathf.PI / 2f), off = Mathf.Clamp01((t - WORDS_GO) / GROW);
            words.Draw((1f - up) * 1.1f);
            words.rectTransform.localScale = new Vector3(1f + off * 0.45f, up * (1f + off * 0.45f), 1f);
            words.color = new Color(1f, 1f, 1f, Mathf.Clamp01(up * 1.6f) * (1f - off));
        }

        // t: seconds since it appeared
        public void Change(float t)
        {
            if (t < 0f || t > ChangeLasts) return;
            if (change.sprite == null) change.sprite = ResultSplashUI.PictureOf(BaseballResultSplashType.ChangeSides);
            if (change.sprite == null) return;
            change.enabled = true;
            change.color = new Color(1f, 1f, 1f, Mathf.Clamp01(t / 0.12f) * Mathf.Clamp01((ChangeLasts - t) / GOES));
            change.rectTransform.localScale = Vector3.one * Mathf.Lerp(1.35f, 1f, Mathf.SmoothStep(0f, 1f, t / 0.18f));
        }

        // t: seconds since it appeared
        public void Batter(Player player, int inOrder, List<BaseballResultSplashType> results, float t)
        {
            if (player == null || t <= 0f) return;
            float up = Mathf.SmoothStep(0f, 1f, t / APPEARS);
            card.alpha = up;
            ((RectTransform)card.transform).anchoredPosition = new Vector2(0f, CARD_BOTTOM - (1f - up) * CARD_RISES);

            tab.color = PlayerUtils.GetTeamColor(player.Team);
            place.text = inOrder > 0 ? inOrder.ToString() : "";
            PositionManager.TryGetClientPosition(player.OwnerClientId, player.Team, out var plays);
            bool bot = BotIdentity.IsFakeClientId(player.OwnerClientId);
            string fielding = Hud.NameOf(plays);
            who.text = bot && fielding != "" ? $"{fielding} bot" : PlayerUtils.GetDisplayJerseyName(player);
            position.text = bot ? "" : fielding;

            var said = new List<string>();
            foreach (var result in results) said.Add(NameOf(result));
            earlier.text = said.Count > 0 ? string.Join("    |    ", said) : "First time at bat";
        }

        private static string NameOf(BaseballResultSplashType result) => result == BaseballResultSplashType.HomeRun ? "Home run" : result.ToString();

        // ---- building ----

        private void Build()
        {
            // The fade lies under everything, the rest over the count and under the umpire's calls. Both belong to the
            // scene, which there is with and without the game's display.
            Transform back = HudLayer.Create(transform, "Pictures", HudLayer.Pictures, followsGame: false).transform;
            Transform front = HudLayer.Create(transform, "Words", HudLayer.Cards, followsGame: false).transform;

            still = Fill<RawImage>(back, "Still");
            white = Fill<Image>(back, "White");

            stripes = Fill<SceneStripes>(front, "Stripes");
            words = Fill<SceneWords>(front, "Play ball");
            words.texture = Load("playball.png");
            float tall = words.texture != null ? WORDS_WIDTH * words.texture.height / words.texture.width : 0f;
            Put(words.rectTransform, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(0f, WORDS_BOTTOM), new Vector2(WORDS_WIDTH, tall));

            change = Fill<Image>(front, "Change");
            change.preserveAspect = true;
            Put(change.rectTransform, new Vector2(0.5f, 0f), new Vector2(0.5f, 0.5f), new Vector2(0f, CHANGE_AT), new Vector2(CHANGE_WIDTH, CHANGE_WIDTH * 0.25f));

            BuildCard(front);
            hint = Hud.Label(front, "Skip", new Vector2(1f, 0f), new Vector2(-36f, 34f), new Vector2(500f, 28f), 21, Hud.Soft, TextAnchor.MiddleRight);
            Blank();
        }

        private void BuildCard(Transform front)
        {
            var bar = Fill<RawImage>(front, "Batter");
            bar.texture = Load("batter_card.png");
            if (bar.texture == null) bar.color = new Color(0.06f, 0.05f, 0.04f, 0.9f);
            Put(bar.rectTransform, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(0f, CARD_BOTTOM), new Vector2(CARD_WIDTH, CARD_HEIGHT));
            card = bar.gameObject.AddComponent<CanvasGroup>();
            card.interactable = card.blocksRaycasts = false;

            var topLeft = new Vector2(0f, 1f);
            Texture2D shape = Load("batter_tab.png");
            tab = Fill<Image>(bar.transform, "Tab");
            if (shape != null)
            {
                tab.sprite = Sprite.Create(shape, new Rect(0f, 0f, shape.width, shape.height), topLeft);
                made.Add(tab.sprite);
            }
            Put(tab.rectTransform, topLeft, topLeft, new Vector2(0f, -10f), new Vector2(120f, 53f));

            place = Hud.Label(bar.transform, "Place", topLeft, new Vector2(0f, -10f), new Vector2(100f, 53f), 34, Color.white, TextAnchor.MiddleCenter);
            who = Hud.Label(bar.transform, "Name", topLeft, new Vector2(134f, -10f), new Vector2(306f, 53f), 28, Color.white, TextAnchor.MiddleLeft);
            who.resizeTextForBestFit = true; // names can be long
            who.resizeTextMinSize = 14;
            who.resizeTextMaxSize = 32;
            who.horizontalOverflow = HorizontalWrapMode.Wrap;
            who.verticalOverflow = VerticalWrapMode.Truncate;
            position = Hud.Label(bar.transform, "Position", topLeft, new Vector2(476f, -10f), new Vector2(132f, 53f), 21, Hud.Soft, TextAnchor.MiddleCenter);
            earlier = Hud.Label(bar.transform, "Earlier", topLeft, new Vector2(24f, -72f), new Vector2(CARD_WIDTH - 48f, 34f), 21, Hud.Soft, TextAnchor.MiddleLeft);
        }

        private static T Fill<T>(Transform parent, string name) where T : Graphic
        {
            var graphic = new GameObject(name).AddComponent<T>();
            graphic.raycastTarget = false;
            RectTransform rect = graphic.rectTransform;
            rect.SetParent(parent, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            return graphic;
        }

        private static void Put(RectTransform rect, Vector2 corner, Vector2 pivot, Vector2 at, Vector2 size)
        {
            rect.anchorMin = rect.anchorMax = corner;
            rect.pivot = pivot;
            rect.anchoredPosition = at;
            rect.sizeDelta = size;
        }

        private Texture2D Load(string file)
        {
            Texture2D texture = Hud.Load(file);
            if (texture != null) made.Add(texture);
            return texture;
        }
    }

    // Four white stripes that come in from the right and go out to the left.
    internal sealed class SceneStripes : MaskableGraphic
    {
        // Pixels of a screen 1080 high: middle, thickness
        private static readonly Vector2[] Stripes = { new Vector2(582f, 5f), new Vector2(540f, 12f), new Vector2(495f, 24f), new Vector2(444f, 40f) };
        private const float SLANT = 0.62f, SOFT = 600f;
        private float into, outOf;

        public void Draw(float into, float outOf)
        {
            this.into = into;
            this.outOf = outOf;
            SetVerticesDirty();
        }

        protected override void OnPopulateMesh(VertexHelper helper)
        {
            helper.Clear();
            Rect all = rectTransform.rect;
            float from = Mathf.Lerp(all.xMax + 60f, all.xMin - 120f, into);
            float until = Mathf.Lerp(all.xMax + SOFT, all.xMin, outOf);
            foreach (Vector2 stripe in Stripes)
            {
                float low = all.yMin + stripe.x - stripe.y / 2f, high = low + stripe.y;
                float lean = (stripe.x - Stripes[3].x) * SLANT;
                Quad(helper, from + lean, from + lean + stripe.y * SLANT, Mathf.Max(from, until - SOFT), low, high, 0.95f, 0.95f);
                if (outOf > 0f) Quad(helper, until - SOFT, until - SOFT, until, low, high, 0.95f, 0f);
            }
        }

        private static void Quad(VertexHelper helper, float leftLow, float leftHigh, float right, float low, float high, float alphaLeft, float alphaRight)
        {
            if (right <= leftLow) return;
            int first = helper.currentVertCount;
            Color left = new Color(1f, 1f, 1f, alphaLeft), end = new Color(1f, 1f, 1f, alphaRight);
            helper.AddVert(new Vector3(leftLow, low), left, Vector2.zero);
            helper.AddVert(new Vector3(leftHigh, high), left, Vector2.zero);
            helper.AddVert(new Vector3(right, high), end, Vector2.zero);
            helper.AddVert(new Vector3(right, low), end, Vector2.zero);
            helper.AddTriangle(first, first + 1, first + 2);
            helper.AddTriangle(first, first + 2, first + 3);
        }
    }

    // A picture that leans over while it gets up.
    internal sealed class SceneWords : RawImage
    {
        private float lean;

        public void Draw(float lean)
        {
            this.lean = lean;
            SetVerticesDirty();
        }

        protected override void OnPopulateMesh(VertexHelper helper)
        {
            base.OnPopulateMesh(helper);
            UIVertex vertex = default;
            for (int i = 0; i < helper.currentVertCount; i++)
            {
                helper.PopulateUIVertex(ref vertex, i);
                vertex.position.x += (vertex.position.y - rectTransform.rect.yMin) * lean;
                helper.SetUIVertex(vertex, i);
            }
        }
    }
}
#endif

#if !SERVER_BUILD
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.UI;

namespace PuckBaseball
{
    // What everything that baseball paints over the game has in common. The look is the one of the count, which is
    // from Wii Sports: black, see-through, with slanted ends, and bold white and yellow letters.
    // Positions are pixels of a screen 1080 high.
    internal static class Hud
    {
        public static readonly Color Bar = new Color(0f, 0f, 0f, 0.8f), Panel = new Color(0f, 0f, 0f, 0.6f), Line = new Color(0.46f, 0.28f, 0.06f, 0.9f);
        public static readonly Color Gold = new Color(1f, 0.82f, 0.2f), Soft = new Color(1f, 1f, 1f, 0.78f), Dim = new Color(1f, 1f, 1f, 0.5f);
        public static readonly Color Good = new Color(0.36f, 0.86f, 0.38f), Bad = new Color(1f, 0.6f, 0.2f), Worst = new Color(0.95f, 0.28f, 0.24f);
        public const float Slant = 0.4f; // of all ends: how far in the lower corner is, for each pixel down

        private const int LongestName = 16;
        private static readonly Regex Tags = new Regex("<[^<>]*>"); // the game reads names as rich text, so some have these

        private static Font font;

        // The game's own font, which it has in bold already
        private static Font Letters
        {
            get
            {
                if (font != null) return font;
                foreach (var one in Resources.FindObjectsOfTypeAll<Font>())
                    if (one.name == "NotoSans_Condensed-Bold") font = one;
                return font != null ? font : font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            }
        }

        // ---- players ----

        // The team's colour, but light enough to read it on black
        public static Color Ink(PlayerTeam team) => team == PlayerTeam.Blue ? new Color(0.49f, 0.74f, 1f)
            : team == PlayerTeam.Red ? new Color(1f, 0.52f, 0.48f) : Color.white;

        public static string Inked(string text, Color color) => $"<color=#{ColorUtility.ToHtmlStringRGBA(color)}>{text}</color>";

        // In capitals and not too long. A bot goes by its position, and a player who hides their name by a number.
        public static string NameOf(Player player)
        {
            if (player == null) return "";
            if (BotIdentity.IsFakeClientId(player.OwnerClientId))
            {
                PositionManager.TryGetClientPosition(player.OwnerClientId, player.Team, out var plays);
                return $"{NameOf(plays)} bot".Trim().ToUpperInvariant();
            }
            string name = PlayerUtils.IsIdentityHidden(player.SteamId) ? PlayerUtils.GetDisplayName(player) : player.Username;
            string plain = Tags.Replace(name, "").Replace("<", "").Replace(">", "").Trim();
            name = plain.Length > 0 ? plain : name.Replace("<", "").Replace(">", "").Trim();
            if (name.Length > LongestName) name = name.Substring(0, char.IsHighSurrogate(name[LongestName - 3]) ? LongestName - 4 : LongestName - 2).TrimEnd() + "..";
            return name.ToUpperInvariant();
        }

        public static string NameOf(BaseballPosition plays)
        {
            switch (plays)
            {
                case BaseballPosition.Pitcher: return "Pitcher";
                case BaseballPosition.Catcher: return "Catcher";
                case BaseballPosition.FirstBase: return "First base";
                case BaseballPosition.SecondBase: return "Second base";
                case BaseballPosition.Shortstop: return "Shortstop";
                case BaseballPosition.ThirdBase: return "Third base";
                case BaseballPosition.LeftField: return "Left field";
                case BaseballPosition.CenterField: return "Center field";
                case BaseballPosition.RightField: return "Right field";
                default: return "";
            }
        }

        // ---- building ----

        public static RectTransform Place(RectTransform rect, Transform parent, Vector2 corner, Vector2 at, Vector2 size)
        {
            rect.SetParent(parent, false);
            rect.anchorMin = rect.anchorMax = rect.pivot = corner;
            rect.anchoredPosition = at;
            rect.sizeDelta = size;
            return rect;
        }

        public static RectTransform Group(Transform parent, string name, Vector2 corner, Vector2 at, Vector2 size, out CanvasGroup group)
        {
            var go = new GameObject(name, typeof(RectTransform));
            group = go.AddComponent<CanvasGroup>();
            group.interactable = group.blocksRaycasts = false;
            return Place((RectTransform)go.transform, parent, corner, at, size);
        }

        public static HudPanel Sheet(Transform parent, string name, Vector2 corner, Vector2 at, Vector2 size, float left, float right, params (float height, Color color)[] rows)
        {
            var sheet = new GameObject(name).AddComponent<HudPanel>();
            sheet.raycastTarget = false;
            Place(sheet.rectTransform, parent, corner, at, size);
            sheet.Shape(left, right, rows);
            return sheet;
        }

        public static Text Label(Transform parent, string name, Vector2 corner, Vector2 at, Vector2 size, int fontSize, Color color, TextAnchor anchor)
        {
            var label = new GameObject(name).AddComponent<Text>();
            label.font = Letters;
            label.fontSize = fontSize;
            label.fontStyle = Letters.name == "LegacyRuntime" ? FontStyle.Bold : FontStyle.Normal;
            label.alignment = anchor;
            label.color = color;
            label.raycastTarget = false;
            label.horizontalOverflow = HorizontalWrapMode.Overflow;
            label.verticalOverflow = VerticalWrapMode.Overflow;
            label.text = "";
            var shadow = label.gameObject.AddComponent<Shadow>(); // chalk and dirt are bright
            shadow.effectColor = new Color(0f, 0f, 0f, 0.7f);
            shadow.effectDistance = new Vector2(1.5f, -1.5f);
            Place(label.rectTransform, parent, corner, at, size);
            return label;
        }

        // A picture from the mod's folder. Whoever asks for it has to destroy it.
        public static Texture2D Load(string file)
        {
            string path = Path.Combine(StadiumReplacer.GetModDirectory(), file);
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, true) { name = file, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear };
            if (File.Exists(path) && texture.LoadImage(File.ReadAllBytes(path), true)) return texture;
            Debug.LogWarning($"[{Plugin.MOD_NAME}] Hud: no picture at {path}");
            Object.Destroy(texture);
            return null;
        }

        public static RawImage Picture(Transform parent, string name, Texture2D texture, Vector2 corner, Vector2 at, Vector2 size)
        {
            var picture = new GameObject(name).AddComponent<RawImage>();
            picture.texture = texture;
            picture.enabled = texture != null;
            picture.raycastTarget = false;
            Place(picture.rectTransform, parent, corner, at, size);
            return picture;
        }
    }

    // One layer of it. They lie under the game's own menus and the chat, and disappear with the game's display: when
    // the player turns that off, and outside of a server.
    internal sealed class HudLayer : MonoBehaviour
    {
        public const int Pictures = -20, Count = -15, Board = -14, Cards = -13, Calls = -12;

        private Canvas canvas;
        private bool follows;

        public bool Hidden { get; set; }

        public static HudLayer Create(Transform parent, string name, int order, bool followsGame = true)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var layer = go.AddComponent<HudLayer>();
            layer.follows = followsGame;
            layer.canvas = go.AddComponent<Canvas>();
            layer.canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            layer.canvas.sortingOrder = order;

            // By height only, so that nothing is stretched on a wide screen.
            var scaler = go.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 1f;
            return layer;
        }

        private void LateUpdate()
        {
            bool on = !Hidden && (!follows || GlobalStateManager.UIPhase == UIPhase.Playing && SettingsManager.ShowGameUserInterface);
            if (canvas.enabled != on) canvas.enabled = on;
        }
    }

    // A sheet with slanted ends, in rows of different colours from top to bottom. It is drawn, not a picture, so
    // that it is sharp at any size and on any screen.
    internal sealed class HudPanel : MaskableGraphic
    {
        private (float height, Color color)[] rows = new (float, Color)[0];
        private float left, right;

        // left, right: how far in the lower corners are
        public void Shape(float left, float right, params (float height, Color color)[] rows)
        {
            this.left = left;
            this.right = right;
            this.rows = rows;
            SetVerticesDirty();
        }

        protected override void OnPopulateMesh(VertexHelper helper)
        {
            helper.Clear();
            Rect area = rectTransform.rect;
            float soft = 0.5f / Mathf.Max(0.01f, canvas != null ? canvas.scaleFactor : 1f), y = area.yMax; // the ends fade over one pixel of the screen
            foreach (var (height, tint) in rows)
            {
                float below = y - height, from = (area.yMax - y) / area.height, to = (area.yMax - below) / area.height;
                float topLeft = area.xMin + left * from, lowLeft = area.xMin + left * to;
                float topRight = area.xMax - right * from, lowRight = area.xMax - right * to;
                Color solid = tint * color, clear = new Color(solid.r, solid.g, solid.b, 0f);
                Quad(helper, topLeft - soft, topLeft + soft, lowLeft - soft, lowLeft + soft, y, below, clear, solid);
                Quad(helper, topLeft + soft, topRight - soft, lowLeft + soft, lowRight - soft, y, below, solid, solid);
                Quad(helper, topRight - soft, topRight + soft, lowRight - soft, lowRight + soft, y, below, solid, clear);
                y = below;
            }
        }

        private static void Quad(VertexHelper helper, float topLeft, float topRight, float lowLeft, float lowRight, float top, float low, Color left, Color right)
        {
            int first = helper.currentVertCount;
            helper.AddVert(new Vector3(lowLeft, low), left, Vector2.zero);
            helper.AddVert(new Vector3(topLeft, top), left, Vector2.zero);
            helper.AddVert(new Vector3(topRight, top), right, Vector2.zero);
            helper.AddVert(new Vector3(lowRight, low), right, Vector2.zero);
            helper.AddTriangle(first, first + 1, first + 2);
            helper.AddTriangle(first, first + 2, first + 3);
        }
    }
}
#endif

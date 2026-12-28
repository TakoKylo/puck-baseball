#if !SERVER_BUILD
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace PuckBaseball
{
    // The big scoreboard behind the outfield: runs by inning, hits, the count and who is at bat.
    // StadiumReplacer puts it on the stadium, and it goes away with it. Laid over the board's
    // picture, whose size it uses: positions are in 512 x 256 units from the top left corner.
    internal sealed class StadiumScoreboard : MonoBehaviour
    {
        private const string PictureName = "scoreboard_img";
        private const float Width = 512f, Height = 256f;
        private const float InFront = -4f; // or it would flicker with the picture behind it
        private const int Innings = 9;     // columns; later innings push the first ones out

        private const float NameX = 12f, FirstX = 126f, InningWidth = 31f, RunsX = 411f, HitsX = 459f, TotalWidth = 42f;
        private const float HeadY = 56f, BlueY = 86f, RedY = 128f, RowHeight = 38f;

        private static readonly Color Board = new Color(0.05f, 0.17f, 0.14f), Cell = new Color(0.09f, 0.27f, 0.22f), Edge = new Color(0.72f, 0.78f, 0.70f);
        private static readonly Color Chalk = new Color(0.95f, 0.96f, 0.90f), Dim = new Color(0.62f, 0.72f, 0.66f), Gold = new Color(1f, 0.82f, 0.2f);
        private static readonly Color Blue = new Color(0.47f, 0.75f, 1f), Red = new Color(1f, 0.52f, 0.48f);
        private static readonly Color Off = new Color(0.13f, 0.34f, 0.28f);

        private readonly List<Object> made = new List<Object>();
        private readonly Text[] heads = new Text[Innings], blueCells = new Text[Innings], redCells = new Text[Innings];
        private readonly List<Image> balls = new List<Image>(), strikes = new List<Image>(), outs = new List<Image>();
        private Text half, blueRuns, redRuns, blueHits, redHits, batter;
        private RectTransform picture;

        public static void Attach(GameObject stadium)
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null) return; // dedicated server
            foreach (var image in stadium.GetComponentsInChildren<Image>(true))
            {
                if (image.name != PictureName) continue;
                image.gameObject.AddComponent<StadiumScoreboard>().Build(image);
                return;
            }
            Debug.LogWarning($"[{Plugin.MOD_NAME}] StadiumScoreboard: no '{PictureName}' in the stadium");
        }

        private void OnEnable()
        {
            InningManager.OnStateChanged += Refresh;
            AtBatManager.OnCountChanged += Refresh;
        }

        private void OnDisable()
        {
            InningManager.OnStateChanged -= Refresh;
            AtBatManager.OnCountChanged -= Refresh;
        }

        private void OnDestroy()
        {
            foreach (var thing in made) Destroy(thing);
        }

        // ---- showing ----

        private void Refresh()
        {
            if (batter == null) return;

            half.text = InningManager.GameOver ? "FINAL" : $"{InningManager.HalfName.ToUpperInvariant()} {InningManager.Inning}";
            int first = Mathf.Max(1, InningManager.Inning - Innings + 1);
            int last = Mathf.Max(InningManager.RegulationInnings, InningManager.Inning);
            for (int i = 0; i < Innings; i++)
            {
                int inning = first + i;
                bool now = inning == InningManager.Inning && !InningManager.GameOver;
                heads[i].text = inning <= last ? inning.ToString() : "";
                heads[i].color = now ? Gold : Dim;
                ShowRuns(blueCells[i], PlayerTeam.Blue, inning, now);
                ShowRuns(redCells[i], PlayerTeam.Red, inning, now);
            }
            blueRuns.text = InningManager.HomeRuns.ToString();
            redRuns.text = InningManager.AwayRuns.ToString();
            blueHits.text = InningManager.BlueHits.ToString();
            redHits.text = InningManager.RedHits.ToString();

            Light(balls, AtBatManager.Balls, ScoreCountUI.BallColor);
            Light(strikes, AtBatManager.Strikes, ScoreCountUI.StrikeColor);
            Light(outs, InningManager.Outs, ScoreCountUI.OutColor);

            var player = AtBatManager.BatterId == AtBatManager.NoBatter ? null : PuckPlayers.ByClientId(AtBatManager.BatterId);
            if (InningManager.GameOver)
            {
                bool blueWon = InningManager.HomeRuns > InningManager.AwayRuns;
                batter.text = blueWon ? "BLUE WINS!" : "RED WINS!";
                batter.color = blueWon ? Blue : Red;
            }
            else
            {
                batter.text = player == null ? "" : PlayerUtils.GetDisplayName(player);
                batter.color = InningManager.BattingTeam == PlayerTeam.Blue ? Blue : Red;
            }
        }

        private static void ShowRuns(Text cell, PlayerTeam team, int inning, bool now)
        {
            var line = InningManager.LineOf(team);
            cell.text = inning <= line.Count ? line[inning - 1].ToString() : "";
            cell.color = now && team == InningManager.BattingTeam ? Gold : Chalk;
        }

        private static void Light(List<Image> lights, int count, Color on)
        {
            for (int i = 0; i < lights.Count; i++) lights[i].color = i < count ? on : Off;
        }

        // ---- building ----

        private void Build(Image image)
        {
            picture = image.rectTransform;
            var background = Paint();
            foreach (string slot in new[] { "_BaseMap", "_MainTex" })
                if (image.material.HasProperty(slot)) image.material.SetTexture(slot, background);

            Label("PUCK BASEBALL", NameX, 10f, 300f, 38f, 27, Chalk, TextAnchor.MiddleLeft);
            half = Label("", 330f, 10f, 170f, 38f, 27, Gold, TextAnchor.MiddleRight);

            Label("R", RunsX, HeadY, TotalWidth, 26f, 19, Dim);
            Label("H", HitsX, HeadY, TotalWidth, 26f, 19, Dim);
            Label("BLUE", NameX + 8f, BlueY, 100f, RowHeight, 26, Blue, TextAnchor.MiddleLeft);
            Label("RED", NameX + 8f, RedY, 100f, RowHeight, 26, Red, TextAnchor.MiddleLeft);
            for (int i = 0; i < Innings; i++)
            {
                float x = FirstX + i * InningWidth;
                heads[i] = Label("", x, HeadY, InningWidth, 26f, 19, Dim);
                blueCells[i] = Label("", x, BlueY, InningWidth, RowHeight, 25, Chalk);
                redCells[i] = Label("", x, RedY, InningWidth, RowHeight, 25, Chalk);
            }
            blueRuns = Label("", RunsX, BlueY, TotalWidth, RowHeight, 28, Chalk);
            redRuns = Label("", RunsX, RedY, TotalWidth, RowHeight, 28, Chalk);
            blueHits = Label("", HitsX, BlueY, TotalWidth, RowHeight, 25, Dim);
            redHits = Label("", HitsX, RedY, TotalWidth, RowHeight, 25, Dim);

            Label("AT BAT", NameX + 8f, 176f, 100f, 22f, 15, Dim, TextAnchor.MiddleLeft);
            batter = Label("", NameX + 8f, 198f, 300f, 44f, 28, Chalk, TextAnchor.MiddleLeft);

            var dot = ScoreCountUI.Shape(made, p => 0.94f - p.magnitude);
            Lights("B", 344f, 194f, 3, dot, balls);
            Lights("S", 344f, 228f, 2, dot, strikes);
            Lights("O", 430f, 228f, 2, dot, outs);
            Refresh();
        }

        private void Lights(string letter, float x, float y, int count, Sprite dot, List<Image> lights)
        {
            Label(letter, x - 12f, y - 14f, 24f, 28f, 22, Dim);
            for (int i = 0; i < count; i++)
            {
                var light = Place("Light", x + 24f + i * 24f, y, new Vector2(19f, 19f)).gameObject.AddComponent<Image>();
                light.sprite = dot;
                light.raycastTarget = false;
                lights.Add(light);
            }
        }

        private Text Label(string text, float left, float top, float width, float height, int size, Color color, TextAnchor anchor = TextAnchor.MiddleCenter)
        {
            // Drawn large and scaled down, so that the letters are sharp from up close.
            const int sharpness = 4;
            var rect = Place("Label", left + width / 2f, top + height / 2f, new Vector2(width, height) * sharpness);
            rect.localScale = Vector3.one / sharpness;
            var label = rect.gameObject.AddComponent<Text>();
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            label.fontSize = size * sharpness;
            label.fontStyle = FontStyle.Bold;
            label.alignment = anchor;
            label.color = color;
            label.raycastTarget = false;
            // A long name gets smaller instead of a second line.
            label.resizeTextForBestFit = true;
            label.resizeTextMinSize = 8 * sharpness;
            label.resizeTextMaxSize = size * sharpness;
            label.verticalOverflow = VerticalWrapMode.Truncate;
            label.text = text;
            return label;
        }

        private RectTransform Place(string name, float x, float y, Vector2 size)
        {
            var rect = new GameObject(name) { layer = gameObject.layer }.AddComponent<RectTransform>();
            rect.SetParent(picture, false);
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            // The picture's own size, should the stadium ever get another one
            var scale = new Vector2(picture.rect.width / Width, picture.rect.height / Height);
            rect.anchoredPosition3D = new Vector3(x * scale.x, -y * scale.y, InFront);
            rect.sizeDelta = size;
            return rect;
        }

        // The board itself: a framed panel with a box for every number.
        private Texture2D Paint()
        {
            const int detail = 2;
            int width = (int)Width * detail, height = (int)Height * detail;
            var pixels = new Color32[width * height];

            void Fill(float left, float top, float wide, float high, Color color)
            {
                for (int y = (int)(top * detail); y < (int)((top + high) * detail); y++)
                for (int x = (int)(left * detail); x < (int)((left + wide) * detail); x++)
                    pixels[(height - 1 - y) * width + x] = color;
            }

            Fill(0f, 0f, Width, Height, Edge);
            Fill(4f, 4f, Width - 8f, Height - 8f, Board);
            Fill(12f, 51f, Width - 24f, 2f, Edge);
            Fill(12f, 172f, Width - 24f, 2f, Edge);
            foreach (float y in new[] { BlueY, RedY })
            {
                Fill(NameX, y, 110f, RowHeight, Cell);
                for (int i = 0; i < Innings; i++) Fill(FirstX + i * InningWidth + 1f, y, InningWidth - 2f, RowHeight, Cell);
                Fill(RunsX, y, TotalWidth, RowHeight, Cell);
                Fill(HitsX, y, TotalWidth, RowHeight, Cell);
            }

            var texture = new Texture2D(width, height, TextureFormat.RGBA32, true) { name = "Baseball Scoreboard", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear, anisoLevel = 8 };
            texture.SetPixels32(pixels);
            texture.Apply(true, true);
            made.Add(texture);
            return texture;
        }
    }
}
#endif

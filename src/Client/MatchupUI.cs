#if !SERVER_BUILD
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace PuckBaseball
{
    // Who plays against whom, on the right: who is at bat and how they did in this game, who comes next, and who
    // pitches, with their last pitch. The news come below it (NewsUI).
    public sealed class MatchupUI : MonoBehaviour
    {
        // Pixels from the right upper corner. The ends lean, so there is less room for the lower rows. Long names make
        // it wider than WIDTH.
        private const float WIDTH = 520f, TOP = 173f, HEAD = 48f, LINE = 3f, ROW = 40f;
        private const float LABEL_X = 70f, NAME_X = 166f, MARGIN = 22f, GAP = 16f;
        private const float PITCH_ROOM = 170f;      // for the last pitch, also while there is none: it would jump with each

        private const float LOOK_EVERY = 0.2f;      // seconds
        private const float PITCH_IS_NEW = 3f;      // seconds that the last pitch stands out

        // Darker than the count: the letters are smaller, and behind them are the stands with all their signs.
        private static readonly Color Rows = new Color(0f, 0f, 0f, 0.72f);

        private static MatchupUI instance;

        private HudLayer layer;
        private HudPanel sheet;
        private Row atBat, onDeck, pitching;
        private float nextLook;
        private int rows = -1;

        // Where the news begin, from the top
        public static float Below { get; private set; } = TOP;

        public static void Initialize()
        {
            if (instance != null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
            var go = new GameObject("BaseballMatchupUI");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<MatchupUI>();
            instance.Build();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            BaseballMode.Discard(instance.gameObject);
            instance = null;
            Below = TOP;
        }

        // ---- every frame ----

        private void Update()
        {
            if (Time.unscaledTime < nextLook) return;
            nextLook = Time.unscaledTime + LOOK_EVERY;

            GamePhase phase = GlobalStateManager.GameState.Phase;
            Player batter = PuckPlayers.ByClientId(AtBatManager.BatterId);
            bool playing = batter != null && !InningManager.GameOver && (phase == GamePhase.FaceOff || phase == GamePhase.Play);
            layer.Hidden = !playing || SceneView.HidesCount;
            if (!playing)
            {
                Below = TOP;
                return;
            }

            atBat.Show(batter, AtBatManager.AtBats > 0 ? $"{AtBatManager.Hits} for {AtBatManager.AtBats}" : "", Hud.Soft);

            Player next = PuckPlayers.ByClientId(AtBatManager.OnDeckId);
            onDeck.Show(next, "", Hud.Soft);

            Player pitcher = PositionManager.FindClaimant(InningManager.FieldingTeam, BaseballPosition.Pitcher);
            bool threw = pitcher != null && PitchView.LastPitcher == pitcher.OwnerClientId;
            pitching.Show(pitcher, threw ? PitchView.LastPitchWords : "", Time.unscaledTime - PitchView.LastPitch < PITCH_IS_NEW ? Color.white : Hud.Soft);

            Fit(next != null, pitcher != null, Mathf.Max(atBat.Needs(0f), onDeck.Needs(0f), pitching.Needs(PITCH_ROOM)));
        }

        // As high as there are rows, and as wide as the longest of them
        private void Fit(bool hasNext, bool hasPitcher, float needs)
        {
            int now = (hasNext ? 1 : 0) + (hasPitcher ? 2 : 0);
            float body = ((hasNext ? 1 : 0) + (hasPitcher ? 1 : 0)) * ROW, height = HEAD + LINE + body;
            Below = TOP + height;
            var size = new Vector2(Mathf.Max(WIDTH, Mathf.Ceil(NAME_X + needs + MARGIN)), height);
            if (now == rows && size == sheet.rectTransform.sizeDelta) return;
            rows = now;
            sheet.rectTransform.sizeDelta = size;
            sheet.Shape(height * Hud.Slant, 0f, (HEAD, Hud.Bar), (LINE, Hud.Line), (body, Rows));
            pitching.Move(HEAD + LINE + (hasNext ? ROW : 0f));
        }

        private sealed class Row
        {
            private readonly Text label, name, more;

            public Row(Transform sheet, string label, float top, float height, int size)
            {
                var left = new Vector2(0f, 1f);
                this.label = Hud.Label(sheet, "Label", left, new Vector2(LABEL_X, -top), new Vector2(NAME_X - LABEL_X, height), 17, Hud.Gold, TextAnchor.MiddleLeft);
                this.label.text = label;
                name = Hud.Label(sheet, "Name", left, new Vector2(NAME_X, -top), new Vector2(200f, height), size, Color.white, TextAnchor.MiddleLeft);
                more = Hud.Label(sheet, "More", Vector2.one, new Vector2(-MARGIN, -top), new Vector2(200f, height), 20, Hud.Soft, TextAnchor.MiddleRight);
            }

            public void Show(Player player, string text, Color color)
            {
                label.enabled = name.enabled = more.enabled = player != null;
                if (player == null) return;
                name.text = Hud.NameOf(player);
                name.color = player == PuckPlayers.Local ? Hud.Gold : Hud.Ink(player.Team);
                more.text = text;
                more.color = color;
            }

            // How much room the name takes, with what is behind it. That gets `least` at least.
            public float Needs(float least)
            {
                if (!name.enabled) return 0f;
                float behind = Mathf.Max(least, more.preferredWidth);
                return name.preferredWidth + (behind > 0f ? GAP + behind : 0f);
            }

            public void Move(float top)
            {
                foreach (Text text in new[] { label, name, more })
                    text.rectTransform.anchoredPosition = new Vector2(text.rectTransform.anchoredPosition.x, -top);
            }
        }

        // ---- building ----

        private void Build()
        {
            layer = HudLayer.Create(transform, "Matchup", HudLayer.Board);
            layer.Hidden = true;
            sheet = Hud.Sheet(layer.transform, "Matchup", Vector2.one, new Vector2(0f, -TOP), new Vector2(WIDTH, HEAD + LINE), 0f, 0f);
            atBat = new Row(sheet.transform, "AT BAT", 0f, HEAD, 28);
            onDeck = new Row(sheet.transform, "ON DECK", HEAD + LINE, ROW, 22);
            pitching = new Row(sheet.transform, "PITCHING", HEAD + LINE + ROW, ROW, 22);
        }
    }
}
#endif

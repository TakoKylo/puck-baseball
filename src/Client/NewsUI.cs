#if !SERVER_BUILD
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace PuckBaseball
{
    // What happens in the game (PlayNews), a line each below the matchup: who, what, and in smaller letters how. A
    // new one comes in from the right, below the others, and goes after a few seconds.
    public sealed class NewsUI : MonoBehaviour
    {
        private const float GAP = 10f, HEIGHT = 36f, SPACE = 5f;    // pixels: above the first line, of a line, between two
        private const float STRIPE = 7f, PADDING = 14f, MARGIN = 22f;
        private const int WHAT = 22, HOW = 18;                      // letters

        private const int MOST = 6;
        private const float STAYS = 7f, COMES = 0.25f, GOES = 0.3f; // seconds
        private const float MOVES_UP = 260f;                        // pixels a second, when the first one has gone

        private static NewsUI instance;
        private static bool handlerRegistered;

        private readonly List<Entry> entries = new List<Entry>();
        private HudLayer layer;

        private sealed class Entry
        {
            public RectTransform Place;
            public CanvasGroup Group;
            public float Width, ShownAt, EndsAt, Top;
        }

        // ---- lifecycle ----

        public static void Initialize()
        {
            if (instance != null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
            var go = new GameObject("BaseballNewsUI");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<NewsUI>();
            instance.layer = HudLayer.Create(go.transform, "News", HudLayer.Board);
            ModeEvents.Subscribe<LevelSpawned>(OnLevelSpawned);
            RegisterHandler();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            ModeEvents.Unsubscribe<LevelSpawned>(OnLevelSpawned);
            if (handlerRegistered) NetworkManager.Singleton?.CustomMessagingManager?.UnregisterNamedMessageHandler(PlayNews.MessageName);
            handlerRegistered = false;
            BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        private static void OnLevelSpawned(LevelSpawned _) => RegisterHandler();

        private static void RegisterHandler()
        {
            var messaging = NetworkManager.Singleton?.CustomMessagingManager;
            if (handlerRegistered || messaging == null) return;
            messaging.RegisterNamedMessageHandler(PlayNews.MessageName, OnNews);
            handlerRegistered = true;
        }

        private static void OnNews(ulong _, FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte what);
            reader.ReadValueSafe(out ulong who);
            reader.ReadValueSafe(out ulong other);
            reader.ReadValueSafe(out byte detail);
            if (instance != null) instance.Add((News)what, PuckPlayers.ByClientId(who), PuckPlayers.ByClientId(other), detail);
        }

        // ---- the lines ----

        private void Add(News news, Player who, Player other, int detail)
        {
            var (what, how) = PlayNews.Words(news, detail);
            if (what == "") return; // from a newer server
            if (other != null) how = $"caught by {Colored(other)}";
            string text = $"{(who != null ? Colored(who) + "  " : "")}{what}{(how != "" ? $"  <size={HOW}>{Hud.Inked(how, Hud.Soft)}</size>" : "")}";

            var corner = Vector2.one;
            var entry = new Entry { ShownAt = Time.unscaledTime, EndsAt = Time.unscaledTime + STAYS, Top = entries.Count > 0 ? entries[entries.Count - 1].Top + HEIGHT + SPACE : 0f };
            entry.Place = Hud.Group(layer.transform, news.ToString(), corner, Vector2.zero, new Vector2(0f, HEIGHT), out entry.Group);

            // As wide as the words
            Text label = Hud.Label(entry.Place, "Text", corner, new Vector2(-MARGIN, 0f), new Vector2(0f, HEIGHT), WHAT, news == News.NewHalf ? Hud.Gold : Color.white, TextAnchor.MiddleRight);
            label.text = text;
            float lean = HEIGHT * Hud.Slant;
            entry.Width = label.preferredWidth + MARGIN + PADDING + lean + STRIPE;
            entry.Place.sizeDelta = new Vector2(entry.Width, HEIGHT);
            HudPanel sheet = Hud.Sheet(entry.Place, "Sheet", corner, Vector2.zero, new Vector2(entry.Width - STRIPE, HEIGHT), lean, 0f, (HEIGHT, Hud.Bar));
            sheet.transform.SetAsFirstSibling();
            Hud.Sheet(entry.Place, "Stripe", new Vector2(0f, 1f), Vector2.zero, new Vector2(STRIPE + lean, HEIGHT), lean, -lean, (HEIGHT, ColorOf(news, who)))
                .rectTransform.sizeDelta = new Vector2(STRIPE, HEIGHT);

            entries.Add(entry);
            if (entries.Count > MOST) entries[entries.Count - MOST - 1].EndsAt = Mathf.Min(entries[entries.Count - MOST - 1].EndsAt, Time.unscaledTime);
            Move();
        }

        private static string Colored(Player player) => Hud.Inked(Hud.NameOf(player), player == PuckPlayers.Local ? Hud.Gold : Hud.Ink(player.Team));

        // Green is good for this player's team, orange is bad, and red: they are out themselves.
        private static Color ColorOf(News news, Player who)
        {
            if (news == News.NewHalf) return Hud.Gold;
            Player me = PuckPlayers.Local;
            if (me == null || !PlayerUtils.IsPlayingTeam(me.Team)) return Hud.Soft;
            bool isOut = PlayNews.IsOut(news);
            if (isOut && who == me) return Hud.Worst;
            // The sides may have changed already when it is here. The player who it is about always batted or ran.
            PlayerTeam batted = who != null ? who.Team : InningManager.BattingTeam;
            bool goodForBatters = !isOut && news != News.RunsTakenBack;
            return (me.Team == batted) == goodForBatters ? Hud.Good : Hud.Bad;
        }

        private void LateUpdate()
        {
            layer.Hidden = SceneView.HidesCount;
            if (entries.Count > 0) Move();
        }

        private void Move()
        {
            float now = Time.unscaledTime, top = 0f;
            for (int i = 0; i < entries.Count; i++)
            {
                Entry entry = entries[i];
                float gone = Mathf.Clamp01((now - entry.EndsAt) / GOES);
                if (gone >= 1f)
                {
                    Destroy(entry.Place.gameObject);
                    entries.RemoveAt(i--);
                    continue;
                }
                entry.Top = Mathf.MoveTowards(entry.Top, top, MOVES_UP * Time.unscaledDeltaTime);
                top += HEIGHT + SPACE;

                float away = 1f - Mathf.Clamp01((now - entry.ShownAt) / COMES);
                entry.Place.anchoredPosition = new Vector2(entry.Width * Mathf.Max(away * away, gone * gone), -(MatchupUI.Below + GAP + entry.Top));
                entry.Group.alpha = 1f - gone;
            }
        }
    }
}
#endif

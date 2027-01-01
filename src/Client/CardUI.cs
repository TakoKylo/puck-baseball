#if !SERVER_BUILD
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace PuckBaseball
{
    // A card in the lower middle: what this player has to do now (GameTips).
    public sealed class CardUI : MonoBehaviour
    {
        // Pixels of a screen 1080 high. Above the line of PitchView, and below the umpire's calls
        private const float BOTTOM = 102f, HEAD = 36f, LINE = 3f, BODY = 66f, HEIGHT = HEAD + LINE + BODY;
        private const float PADDING = 22f, RISES = 24f;

        private const float STAYS = 8f, ENOUGH = 4f, FADES = 0.25f; // seconds. ENOUGH: when another is waiting

        private static CardUI instance;
        private static bool handlerRegistered;

        private readonly List<Tip> waiting = new List<Tip>();
        private HudLayer layer;
        private RectTransform card;
        private CanvasGroup group;
        private HudPanel sheet;
        private Text title, text;
        private Tip onCard;
        private float shownFor = float.MaxValue; // seconds, of the tip on the card. The time during a scene doesn't count
        private float seen;                      // 0 to 1

        // ---- lifecycle ----

        public static void Initialize()
        {
            if (instance != null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
            var go = new GameObject("BaseballCardUI");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<CardUI>();
            instance.Build();
            ModeEvents.Subscribe<LevelSpawned>(OnLevelSpawned);
            RegisterHandler();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            ModeEvents.Unsubscribe<LevelSpawned>(OnLevelSpawned);
            if (handlerRegistered) NetworkManager.Singleton?.CustomMessagingManager?.UnregisterNamedMessageHandler(GameTips.MessageName);
            handlerRegistered = false;
            BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        private static void OnLevelSpawned(LevelSpawned _) => RegisterHandler();

        private static void RegisterHandler()
        {
            var messaging = NetworkManager.Singleton?.CustomMessagingManager;
            if (handlerRegistered || messaging == null) return;
            messaging.RegisterNamedMessageHandler(GameTips.MessageName, OnTip);
            handlerRegistered = true;
        }

        private static void OnTip(ulong _, FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte tip);
            if (instance != null && !instance.waiting.Contains((Tip)tip)) instance.Add((Tip)tip);
        }

        private void Add(Tip tip)
        {
            switch (tip)
            {
                // The answer to something the player has just done comes at once. What it interrupts comes again.
                case Tip.LeadEnds:
                case Tip.TooSoon:
                case Tip.NobodyThere:
                    if (shownFor < ENOUGH) waiting.Insert(0, onCard);
                    waiting.Insert(0, tip);
                    shownFor = Mathf.Max(shownFor, STAYS);
                    break;

                case Tip.Batting:
                case Tip.Pitching:
                case Tip.PitchingByShooting:
                    waiting.Insert(0, tip); // there isn't much time until the ball flies
                    break;

                default:
                    waiting.Add(tip);
                    break;
            }
        }

        // Most tips are about what the player is doing. If they are doing something else by now, the tip is of no
        // use, and waits until they do that again: the server sends each only once.
        private static bool Fits(Tip tip)
        {
            Player me = PuckPlayers.Local;
            if (me == null || InningManager.GameOver) return false;
            bool bats = me.OwnerClientId == AtBatManager.BatterId;
            bool pitches = me == PositionManager.FindClaimant(InningManager.FieldingTeam, BaseballPosition.Pitcher);
            switch (tip)
            {
                case Tip.Batting: return bats;
                case Tip.OnBase: return !bats && me.Team == InningManager.BattingTeam && !IsInDugout(me);
                case Tip.Pitching:
                case Tip.PitchingByShooting: return pitches;
                case Tip.Fielding: return !pitches && me.Team == InningManager.FieldingTeam;
                default: return true;
            }
        }

        private static bool IsInDugout(Player me) => me.PlayerBody != null && SpawnPointManager.IsInDugout(me.PlayerBody.transform.position);

        private int Next()
        {
            for (int i = 0; i < waiting.Count; i++)
                if (Fits(waiting[i])) return i;
            return -1;
        }

        // ---- every frame ----

        private void Update()
        {
            if (!SceneView.IsCovering)
            {
                shownFor += Time.unscaledDeltaTime;
                int next = Next();
                if (shownFor < STAYS && (InningManager.GameOver || (shownFor > ENOUGH && (next >= 0 || !Fits(onCard))))) shownFor = STAYS;
                if (next >= 0 && shownFor > STAYS + FADES)
                {
                    onCard = waiting[next];
                    waiting.RemoveAt(next);
                    if (GameTips.TryGetCard(onCard, out string head, out string body))
                    {
                        Write(head.ToUpperInvariant(), body.Replace(GameTips.BUTTON, PitchInput.ButtonName));
                        shownFor = 0f;
                    }
                }
            }

            bool on = !SceneView.IsCovering && shownFor < STAYS;
            seen = SceneView.IsCovering ? 0f : Mathf.MoveTowards(seen, on ? 1f : 0f, Time.unscaledDeltaTime / FADES);
            layer.Hidden = seen <= 0f;
            group.alpha = seen;
            card.anchoredPosition = new Vector2(0f, BOTTOM - (on ? (1f - seen) * RISES : 0f));
        }

        // As wide as the longer of the two
        private void Write(string head, string body)
        {
            title.text = head;
            text.text = body;
            float lean = HEIGHT * Hud.Slant;
            float width = Mathf.Max(title.preferredWidth + 2f * PADDING + HEAD * Hud.Slant * 2f, text.preferredWidth + 2f * (PADDING + lean));
            card.sizeDelta = sheet.rectTransform.sizeDelta = new Vector2(width, HEIGHT);
            sheet.Shape(lean, lean, (HEAD, Hud.Bar), (LINE, Hud.Line), (BODY, Hud.Bar));
        }

        // ---- building ----

        private void Build()
        {
            layer = HudLayer.Create(transform, "Card", HudLayer.Cards);
            layer.Hidden = true;
            card = Hud.Group(layer.transform, "Card", new Vector2(0.5f, 0f), new Vector2(0f, BOTTOM), new Vector2(0f, HEIGHT), out group);
            var top = new Vector2(0.5f, 1f);
            sheet = Hud.Sheet(card, "Sheet", top, Vector2.zero, new Vector2(0f, HEIGHT), 0f, 0f);
            title = Hud.Label(card, "Title", top, Vector2.zero, new Vector2(0f, HEAD), 23, Hud.Gold, TextAnchor.MiddleCenter);
            text = Hud.Label(card, "Text", top, new Vector2(0f, -(HEAD + LINE)), new Vector2(0f, BODY), 20, Color.white, TextAnchor.MiddleCenter);
        }
    }
}
#endif

#if !SERVER_BUILD
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace PuckBaseball
{
    // What the server tells about the pitch, and what players see of it. The pitcher gets the list of
    // pitches and a line on how to throw, and the batter one on how to swing. The pitcher, the batter and the catcher see the strike zone and
    // where the last pitch came past. Everyone sees how fast it was.
    public sealed class PitchView : MonoBehaviour
    {
        // Pixels of a screen 1080 high
        private const float LIST_LEFT = 24f, LIST_TOP = 740f;       // below the count
        private const float LIST_WIDTH = 330f, LIST_HEAD = 40f, ROW_HEIGHT = 34f;
        private const float WORDS_TOP = 334f;                       // below the runs
        private const float HINT_BOTTOM = 61f;

        private const float WORDS_FROM = 0.5f, WORDS_UNTIL = 3f;    // seconds after the pitch
        private const float MARK_DELAY = 0.12f;                     // clients see the ball a little later
        private const float LINE_WIDTH = 0.015f, LINE_PER_METRE = 0.0035f; // so that it can be seen from the mound

        private static readonly Color PanelColor = new Color(0.06f, 0.12f, 0.18f, 0.82f);
        private static readonly Color Gold = new Color(1f, 0.83f, 0.42f);
        private static readonly Color Soft = new Color(1f, 1f, 1f, 0.85f);
        private static readonly Color MarkColor = new Color(1f, 0.72f, 0.2f, 0.9f);

        private static PitchView instance;
        private static bool handlerRegistered;

        // What the server said last
        private static PitchStage stage;
        private static ulong holder = PitchProtocol.Nobody;
        private static float tired;
        private static float readyAt;   // before that nobody can pitch
        private static string words = "";
        private static float thrownAt = -100f, crossedAt = -100f;
        private static Vector2? crossed;

        private GameObject canvasGo, list, zone;
        private readonly List<GameObject> chosenRows = new List<GameObject>();
        private readonly List<Text> rowTexts = new List<Text>();
        private Text armText, hintText, wordsText;
        private LineRenderer frame;
        private Renderer mark;
        private Material frameMaterial, markMaterial;
        private Mesh ballMesh;

        // The server has pitching by hand.
        public static bool Heard { get; private set; }

        public static PitchStage Stage => stage;

        public static bool HaveBall => stage == PitchStage.Ready && holder != PitchProtocol.Nobody
            && NetworkManager.Singleton != null && holder == NetworkManager.Singleton.LocalClientId;

        public static void Initialize()
        {
            if (instance != null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
            var go = new GameObject("BaseballPitchView");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<PitchView>();
            ModeEvents.Subscribe<LevelSpawned>(OnLevelSpawned);
            RegisterHandler();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            ModeEvents.Unsubscribe<LevelSpawned>(OnLevelSpawned);
            if (handlerRegistered) NetworkManager.Singleton?.CustomMessagingManager?.UnregisterNamedMessageHandler(PitchProtocol.View);
            handlerRegistered = false;

            foreach (var thing in new Object[] { instance.frameMaterial, instance.markMaterial, instance.ballMesh })
                if (thing != null) Destroy(thing);
            Destroy(instance.gameObject);
            instance = null;

            Heard = false;
            stage = PitchStage.None;
            holder = PitchProtocol.Nobody;
            tired = readyAt = 0f;
            thrownAt = crossedAt = -100f;
            crossed = null;
        }

        // ---- messages ----

        private static void OnLevelSpawned(LevelSpawned _) => RegisterHandler();

        private static void RegisterHandler()
        {
            var messaging = NetworkManager.Singleton?.CustomMessagingManager;
            if (handlerRegistered || messaging == null) return;
            messaging.RegisterNamedMessageHandler(PitchProtocol.View, OnViewReceived);
            handlerRegistered = true;
        }

        private static void OnViewReceived(ulong _, FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte what);
            switch (what)
            {
                case PitchProtocol.State:
                    reader.ReadValueSafe(out byte newStage);
                    reader.ReadValueSafe(out holder);
                    reader.ReadValueSafe(out byte percent);
                    stage = (PitchStage)newStage;
                    tired = percent / 100f;
                    readyAt = 0f;
                    if (reader.Length > reader.Position) // added later, see InningManager.BroadcastState
                    {
                        reader.ReadValueSafe(out byte tenths);
                        readyAt = Time.unscaledTime + tenths * 0.1f;
                    }
                    Heard = true;
                    break;

                case PitchProtocol.Thrown:
                    reader.ReadValueSafe(out byte sort);
                    reader.ReadValueSafe(out float speed);
                    words = sort < Pitching.Sorts.Length ? $"{SpeedText(speed)}  {Pitching.Sorts[sort].Name}" : SpeedText(speed);
                    thrownAt = Time.unscaledTime;
                    crossed = null;
                    break;

                case PitchProtocol.Crossed:
                    reader.ReadValueSafe(out float across);
                    reader.ReadValueSafe(out float up);
                    crossed = new Vector2(across, up);
                    crossedAt = Time.unscaledTime;
                    break;
            }
        }

        private static string SpeedText(float metresPerSecond) => SettingsManager.Units == Units.Imperial
            ? $"{SettingsUtils.GameUnitsToImperial(metresPerSecond):0} mph"
            : $"{SettingsUtils.GameUnitsToMetric(metresPerSecond):0} km/h";

        // ---- every frame ----

        private void Update()
        {
            if (!Heard) return;
            if (canvasGo == null) Build();

            Player me = PuckPlayers.Local;
            bool mine = HaveBall;
            if (list.activeSelf != mine) list.SetActive(mine);
            if (mine) ShowList();
            hintText.text = Hint(me, mine);

            float since = Time.unscaledTime - thrownAt;
            wordsText.text = since > WORDS_FROM && since < WORDS_UNTIL ? words : "";

            bool matters = ZoneMatters(me);
            if (zone.activeSelf != matters) zone.SetActive(matters);
            if (matters) ShowZone(me);
        }

        private void ShowList()
        {
            for (int i = 0; i < chosenRows.Count; i++)
            {
                bool chosen = i == PitchInput.Chosen;
                if (chosenRows[i].activeSelf != chosen) chosenRows[i].SetActive(chosen);
                rowTexts[i * 2].color = chosen ? Color.white : Soft;
                rowTexts[i * 2 + 1].color = chosen ? Color.white : new Color(1f, 1f, 1f, 0.55f);
            }
            armText.text = tired > 0.7f ? "Your arm is worn out: slow and wild"
                : tired > 0.25f ? "Your arm is getting tired: slower and wilder" : "";
        }

        private static string Hint(Player me, bool mine)
        {
            int wait = Mathf.CeilToInt(readyAt - Time.unscaledTime);
            if (mine && wait > 0) return $"The batter is getting ready. You can pitch in {wait}.";
            if (mine)
                return PitchInput.IsWindingUp
                    ? "Now swing the ball, and let go to throw it!"
                    : "Hold left click, swing the ball, and let go to throw. A faster swing is a faster pitch, and it goes where your hand was.";

            if (stage == PitchStage.Ready && me != null && me.OwnerClientId == AtBatManager.BatterId)
                return wait > 0 ? $"Get ready! The pitcher can throw in {wait}."
                    : $"Hold the bat back, and swing it at the ball when it comes. Scroll wheel: bat closer or further out. Hold {BuntKey()} to bunt.";

            // Off the mound the pitcher loses the ball.
            if (stage != PitchStage.Ready || holder != PitchProtocol.Nobody || me?.PlayerBody == null || !IsFielding(me, BaseballPosition.Pitcher)) return "";
            Vector3 way = me.PlayerBody.transform.position - SpawnPointManager.PitcherSpawnByHand;
            return new Vector2(way.x, way.z).magnitude > Pitching.TakeDistance ? "Go to the mound to get the ball." : "";
        }

        // Whatever the player has the stop key on: the server gets that one from every client.
        private static string BuntKey() => InputManager.StopAction != null ? InputManager.GetKeyBindDisplayString(InputManager.StopAction) : "Stop key";

        private static bool IsFielding(Player player, BaseballPosition position) =>
            player.Team == InningManager.FieldingTeam && PositionManager.GetPositionForPlayer(player) == position;

        private static bool ZoneMatters(Player me) => (stage == PitchStage.Ready || stage == PitchStage.Flying) && me != null
            && (AtBatManager.BatterId == me.OwnerClientId || IsFielding(me, BaseballPosition.Pitcher) || IsFielding(me, BaseballPosition.Catcher));

        private void ShowZone(Player me)
        {
            Camera eye = me.PlayerCamera != null ? me.PlayerCamera.UnityCamera : null;
            float far = eye != null ? Vector3.Distance(eye.transform.position, StrikeZoneShape.Center) : 0f;
            frame.widthMultiplier = Mathf.Max(LINE_WIDTH, far * LINE_PER_METRE);

            bool marked = crossed.HasValue && Time.unscaledTime - crossedAt > MARK_DELAY;
            if (mark.enabled != marked) mark.enabled = marked;
            if (marked) mark.transform.position = StrikeZoneShape.Center + StrikeZoneShape.Rotation * (Vector3)crossed.Value;
        }

        // ---- building ----

        private void Build()
        {
            canvasGo = new GameObject("PitchCanvas");
            canvasGo.transform.SetParent(transform, false);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 4600;

            // By height only, like the count
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 1f;

            BuildList();
            hintText = Label(canvasGo.transform, "Hint", new Vector2(0.5f, 0f), new Vector2(0f, HINT_BOTTOM), new Vector2(1400f, 34f), 21, Soft, TextAnchor.MiddleCenter);
            wordsText = Label(canvasGo.transform, "Speed", new Vector2(1f, 1f), new Vector2(-24f, -WORDS_TOP), new Vector2(420f, 34f), 24, Soft, TextAnchor.MiddleRight);
            BuildZone();
        }

        private void BuildList()
        {
            int count = Pitching.Sorts.Length;
            var topLeft = new Vector2(0f, 1f);
            RectTransform panel = Box(canvasGo.transform, "Pitches", new Vector2(LIST_LEFT, -LIST_TOP), new Vector2(LIST_WIDTH, LIST_HEAD + count * ROW_HEIGHT + 4f), PanelColor);
            list = panel.gameObject;
            Label(panel, "Title", topLeft, new Vector2(14f, -4f), new Vector2(200f, 34f), 18, Gold, TextAnchor.MiddleLeft).text = "Your pitch";
            Label(panel, "Wheel", new Vector2(1f, 1f), new Vector2(-14f, -4f), new Vector2(200f, 34f), 14, Soft, TextAnchor.MiddleRight).text = "scroll wheel";
            for (int i = 0; i < count; i++)
            {
                float top = -LIST_HEAD - i * ROW_HEIGHT;
                RectTransform chosen = Box(panel, "Chosen", new Vector2(0f, top), new Vector2(LIST_WIDTH, 32f), new Color(Gold.r, Gold.g, Gold.b, 0.2f));
                Box(chosen, "Bar", Vector2.zero, new Vector2(6f, 32f), Gold);
                chosenRows.Add(chosen.gameObject);

                Text name = Label(panel, "Name", topLeft, new Vector2(16f, top), new Vector2(100f, 32f), 20, Soft, TextAnchor.MiddleLeft);
                name.text = Pitching.Sorts[i].Name;
                Text does = Label(panel, "Does", topLeft, new Vector2(116f, top), new Vector2(LIST_WIDTH - 120f, 32f), 15, Soft, TextAnchor.MiddleLeft);
                does.text = Pitching.Sorts[i].Does;
                rowTexts.Add(name);
                rowTexts.Add(does);
            }
            armText = Label(panel, "Arm", topLeft, new Vector2(2f, -(LIST_HEAD + count * ROW_HEIGHT + 8f)), new Vector2(LIST_WIDTH, 24f), 15, Gold, TextAnchor.MiddleLeft);
        }

        private void BuildZone()
        {
            zone = new GameObject("BaseballStrikeZone");
            zone.transform.SetParent(transform, false);
            Shader plain = Shader.Find("Sprites/Default");
            frameMaterial = new Material(plain) { name = "Baseball Zone" };
            markMaterial = new Material(plain) { name = "Baseball Pitch Mark", color = MarkColor };

            frame = zone.AddComponent<LineRenderer>();
            frame.sharedMaterial = frameMaterial;
            frame.startColor = frame.endColor = new Color(1f, 1f, 1f, 0.8f);
            frame.startWidth = frame.endWidth = 1f;
            frame.loop = true;
            frame.shadowCastingMode = ShadowCastingMode.Off;
            frame.receiveShadows = false;
            frame.positionCount = 4;
            frame.SetPositions(new[] { StrikeZoneShape.PointAt(-1f, -1f), StrikeZoneShape.PointAt(1f, -1f), StrikeZoneShape.PointAt(1f, 1f), StrikeZoneShape.PointAt(-1f, 1f) });

            // As big as the ball. A strike has at least a quarter of it inside the frame (StrikeZone.EDGE).
            var ball = new GameObject("BaseballPitchMark");
            ball.transform.SetParent(zone.transform, false);
            ballMesh = BallView.MakeSphere(20, 12);
            ball.AddComponent<MeshFilter>().sharedMesh = ballMesh;
            mark = ball.AddComponent<MeshRenderer>();
            mark.sharedMaterial = markMaterial;
            mark.shadowCastingMode = ShadowCastingMode.Off;
            mark.enabled = false;
        }

        private static RectTransform Box(Transform parent, string name, Vector2 at, Vector2 size, Color color)
        {
            var image = new GameObject(name).AddComponent<Image>();
            image.color = color;
            image.raycastTarget = false;
            return Place(image.rectTransform, parent, new Vector2(0f, 1f), at, size);
        }

        private static Text Label(Transform parent, string name, Vector2 corner, Vector2 at, Vector2 size, int fontSize, Color color, TextAnchor anchor)
        {
            var label = new GameObject(name).AddComponent<Text>();
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            label.fontSize = fontSize;
            label.fontStyle = FontStyle.Bold;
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

        private static RectTransform Place(RectTransform rect, Transform parent, Vector2 corner, Vector2 at, Vector2 size)
        {
            rect.SetParent(parent, false);
            rect.anchorMin = rect.anchorMax = rect.pivot = corner;
            rect.anchoredPosition = at;
            rect.sizeDelta = size;
            return rect;
        }
    }
}
#endif

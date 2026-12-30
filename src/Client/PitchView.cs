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
    // where the last pitch came past. Everyone reads next to the pitcher's name how fast it was (MatchupUI).
    public sealed class PitchView : MonoBehaviour
    {
        // Pixels of a screen 1080 high
        private const float LIST_LEFT = 24f, LIST_TOP = 740f;       // below the count
        private const float LIST_WIDTH = 440f, LIST_HEAD = 38f, LIST_LINE = 3f, ROW_HEIGHT = 34f;
        private const float HINT_BOTTOM = 58f, HINT_HEIGHT = 36f;

        private const float WORDS_FROM = 0.5f;                      // seconds after the pitch
        private const float MARK_DELAY = 0.12f;                     // clients see the ball a little later
        private const float LINE_WIDTH = 0.015f, LINE_PER_METRE = 0.0035f; // so that it can be seen from the mound

        private static readonly Color MarkColor = new Color(1f, 0.72f, 0.2f, 0.9f);

        private static PitchView instance;
        private static bool handlerRegistered;

        // What the server said last
        private static PitchStage stage;
        private static ulong holder = PitchProtocol.Nobody;
        private static float tired;
        private static float readyAt;   // before that nobody can pitch
        private static byte flags;
        private static string words = "";
        private static ulong thrownBy = PitchProtocol.Nobody;
        private static float thrownAt = -100f, crossedAt = -100f;
        private static Vector2? crossed;

        private HudLayer layer;
        private GameObject list, zone;
        private HudPanel hintSheet;
        private readonly List<GameObject> chosenRows = new List<GameObject>();
        private readonly List<Text> rowTexts = new List<Text>();
        private Text armText, hintText;
        private LineRenderer frame;
        private Renderer mark;
        private Material frameMaterial, markMaterial;
        private Mesh ballMesh;

        // The server has pitching by hand.
        public static bool Heard { get; private set; }

        // ... and the swing throws the ball there, not the button.
        public static bool BySwing => (flags & PitchProtocol.BySwing) != 0;

        public static PitchStage Stage => stage;

        public static float LastPitch => thrownAt; // Time.unscaledTime
        public static ulong LastPitcher => thrownBy;

        // How fast it was and what sort, once it is there. The batter doesn't need to know before that.
        public static string LastPitchWords => Time.unscaledTime - thrownAt > WORDS_FROM ? words : "";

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
            flags = 0;
            thrownAt = crossedAt = -100f;
            thrownBy = PitchProtocol.Nobody;
            words = "";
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
                    flags = 0;
                    if (reader.Length > reader.Position) // added later, see InningManager.BroadcastState
                    {
                        reader.ReadValueSafe(out byte tenths);
                        readyAt = Time.unscaledTime + tenths * 0.1f;
                    }
                    if (reader.Length > reader.Position) reader.ReadValueSafe(out flags);
                    Heard = true;
                    break;

                case PitchProtocol.Thrown:
                    reader.ReadValueSafe(out byte sort);
                    reader.ReadValueSafe(out float speed);
                    words = sort < Pitching.Sorts.Length ? $"{SpeedText(speed)}  {Pitching.Sorts[sort].Name}" : SpeedText(speed);
                    thrownAt = Time.unscaledTime;
                    Player pitcher = PositionManager.FindClaimant(InningManager.FieldingTeam, BaseballPosition.Pitcher);
                    thrownBy = pitcher != null ? pitcher.OwnerClientId : PitchProtocol.Nobody;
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
            if (layer == null) Build();

            Player me = PuckPlayers.Local;
            bool hidden = SceneView.IsCovering, mine = HaveBall && !hidden;
            if (list.activeSelf != mine) list.SetActive(mine);
            if (mine) ShowList();
            ShowHint(hidden ? "" : Hint(me, mine));

            bool matters = !hidden && ZoneMatters(me);
            if (zone.activeSelf != matters) zone.SetActive(matters);
            if (matters) ShowZone(me);
        }

        private void ShowList()
        {
            for (int i = 0; i < chosenRows.Count; i++)
            {
                bool chosen = i == PitchInput.Chosen;
                if (chosenRows[i].activeSelf != chosen) chosenRows[i].SetActive(chosen);
                rowTexts[i * 2].color = chosen ? Color.white : Hud.Soft;
                rowTexts[i * 2 + 1].color = chosen ? Color.white : Hud.Dim;
            }
            armText.text = tired > 0.7f ? "Your arm is worn out: slow and wild"
                : tired > 0.25f ? "Your arm is getting tired: slower and wilder" : "";
        }

        private void ShowHint(string words)
        {
            if (hintText.text == words) return;
            hintText.text = words;
            hintSheet.enabled = words != "";
            float lean = HINT_HEIGHT * Hud.Slant;
            hintSheet.rectTransform.sizeDelta = new Vector2(hintText.preferredWidth + 2f * (lean + 18f), HINT_HEIGHT);
            hintSheet.Shape(lean, lean, (HINT_HEIGHT, Hud.Bar));
        }

        private static string Hint(Player me, bool mine)
        {
            int wait = Mathf.CeilToInt(readyAt - Time.unscaledTime);
            if (mine && wait > 0) return $"The batter is getting ready. You can pitch in {wait}.";
            if (mine && BySwing)
                return "Pull your stick back, and swing it at home plate to throw the ball. A faster swing is a faster pitch, and a higher one goes higher.";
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
            layer = HudLayer.Create(transform, "Pitch", HudLayer.Count);
            BuildList();
            Vector2 low = new Vector2(0.5f, 0f), at = new Vector2(0f, HINT_BOTTOM);
            hintSheet = Hud.Sheet(layer.transform, "Hint", low, at, new Vector2(0f, HINT_HEIGHT), 0f, 0f);
            hintText = Hud.Label(layer.transform, "Hint", low, at, new Vector2(0f, HINT_HEIGHT), 21, Color.white, TextAnchor.MiddleCenter);
            BuildZone();
        }

        private void BuildList()
        {
            int count = Pitching.Sorts.Length;
            var topLeft = new Vector2(0f, 1f);
            float rows = count * ROW_HEIGHT, height = LIST_HEAD + LIST_LINE + rows;
            Transform panel = Hud.Sheet(layer.transform, "Pitches", topLeft, new Vector2(0f, -LIST_TOP), new Vector2(LIST_WIDTH, height), 0f, height * Hud.Slant,
                (LIST_HEAD, Hud.Bar), (LIST_LINE, Hud.Line), (rows, Hud.Panel)).transform;
            list = panel.gameObject;
            Hud.Label(panel, "Title", topLeft, new Vector2(LIST_LEFT, 0f), new Vector2(200f, LIST_HEAD), 21, Hud.Gold, TextAnchor.MiddleLeft).text = "YOUR PITCH";
            Hud.Label(panel, "Wheel", topLeft, new Vector2(LIST_LEFT + 128f, 0f), new Vector2(200f, LIST_HEAD), 17, Hud.Soft, TextAnchor.MiddleLeft).text = "scroll wheel";
            for (int i = 0; i < count; i++)
            {
                float top = LIST_HEAD + LIST_LINE + i * ROW_HEIGHT;
                HudPanel chosen = Hud.Sheet(panel, "Chosen", topLeft, new Vector2(0f, -top), new Vector2(LIST_WIDTH - top * Hud.Slant, ROW_HEIGHT), 0f, ROW_HEIGHT * Hud.Slant,
                    (ROW_HEIGHT, new Color(Hud.Gold.r, Hud.Gold.g, Hud.Gold.b, 0.24f)));
                Hud.Sheet(chosen.transform, "Bar", topLeft, Vector2.zero, new Vector2(8f, ROW_HEIGHT), 0f, 0f, (ROW_HEIGHT, Hud.Gold));
                chosenRows.Add(chosen.gameObject);

                Text name = Hud.Label(panel, "Name", topLeft, new Vector2(LIST_LEFT, -top), new Vector2(110f, ROW_HEIGHT), 22, Hud.Soft, TextAnchor.MiddleLeft);
                name.text = Pitching.Sorts[i].Name;
                Text does = Hud.Label(panel, "Does", topLeft, new Vector2(LIST_LEFT + 116f, -top), new Vector2(200f, ROW_HEIGHT), 18, Hud.Dim, TextAnchor.MiddleLeft);
                does.text = Pitching.Sorts[i].Does;
                rowTexts.Add(name);
                rowTexts.Add(does);
            }
            armText = Hud.Label(panel, "Arm", topLeft, new Vector2(LIST_LEFT, -(height + 6f)), new Vector2(LIST_WIDTH, 24f), 18, Hud.Gold, TextAnchor.MiddleLeft);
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

    }
}
#endif

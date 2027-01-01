#if !SERVER_BUILD
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace PuckBaseball
{
    // What the server tells about the pitch, and what players see of it. The pitcher gets the list of
    // pitches and a line on how to throw, the batter one on how to swing, and fielders one on how to hold the ball.
    // The pitcher, the batter, the catcher and whoever watches from the dugout (BenchView) see the strike zone and
    // where the last pitch came past. Its frame changes its colour while the pitcher winds up, which everyone sees at
    // the ball (WindupView). Everyone reads next to the pitcher's name how fast the pitch was (MatchupUI).
    public sealed class PitchView : MonoBehaviour
    {
        // Pixels of a screen 1080 high
        private const float LIST_LEFT = 24f, LIST_TOP = 740f;       // below the count
        private const float LIST_WIDTH = 440f, LIST_HEAD = 38f, LIST_LINE = 3f, ROW_HEIGHT = 34f;
        private const float HINT_BOTTOM = 58f, HINT_HEIGHT = 36f;

        private const float WORDS_FROM = 0.5f;                      // seconds after the pitch
        private const float MARK_DELAY = 0.12f;                     // clients see the ball a little later
        private const float LINE_WIDTH = 0.015f, LINE_PER_METRE = 0.0035f; // so that it can be seen from the mound
        private const int MARK_POINTS = 40;
        // The batter has the zone right before their eyes, and looks through it at the pitcher. So for them the
        // mark is gone before the next pitch can come.
        private const float MARK_FADES = 2f, MARK_GONE = 2.8f;      // seconds after the pitch

        private static readonly Color MarkColor = new Color(1f, 0.72f, 0.2f, 0.85f), FrameColor = new Color(1f, 1f, 1f, 0.8f);
        private const float READY_WIDTH = 1.6f;                     // the frame, when the pitch can come any moment

        private const float NEAR_BALL = 6f, SLOW_BALL = 12f;        // metres and m/s, for the line on how to pick it up
        private const int KNOWS_HOW = 3;                            // times that somebody had the ball on their stick

        private static PitchView instance;
        private static bool handlerRegistered;

        // What the server said last
        private static PitchStage stage;
        private static ulong holder = PitchProtocol.Nobody;
        private static float tired;
        private static float readyAt;   // before that nobody can pitch
        private static byte flags;
        private static WindupStage windup;
        private static float windupSince; // Time.unscaledTime
        private static int held;        // how often this player has had the ball in the field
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
        private LineRenderer frame, mark;
        private Material lineMaterial;
        private float drawnWidth;

        // The server has pitching by hand.
        public static bool Heard { get; private set; }

        // ... and the swing throws the ball there, not the button.
        public static bool BySwing => (flags & PitchProtocol.BySwing) != 0;

        // ... and the button holds the ball there, for fielders too, and a pitch needs a windup.
        public static bool ByButton => (flags & PitchProtocol.ByButton) != 0;

        // ... and the wheel moves the bat as far out as it does here.
        public static bool LongReach => (flags & PitchProtocol.LongReach) != 0;

        public static PitchStage Stage => stage;
        public static WindupStage Windup => stage == PitchStage.Ready ? windup : WindupStage.None;
        public static float WindupLasts => Time.unscaledTime - windupSince; // seconds since this stage of it began

        public static float LastPitch => thrownAt; // Time.unscaledTime
        public static ulong LastPitcher => thrownBy;

        // How fast it was and what sort, once it is there. The batter doesn't need to know before that.
        public static string LastPitchWords => Time.unscaledTime - thrownAt > WORDS_FROM ? words : "";

        // To pitch
        public static bool HaveBall => stage == PitchStage.Ready && IsHolder;

        // On the stick in the field
        public static bool HoldsBall => stage != PitchStage.Ready && ByButton && IsHolder;

        private static bool IsHolder => holder != PitchProtocol.Nobody && NetworkManager.Singleton != null && holder == NetworkManager.Singleton.LocalClientId;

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

            if (instance.lineMaterial != null) Destroy(instance.lineMaterial);
            BaseballMode.Discard(instance.gameObject);
            instance = null;

            Heard = false;
            stage = PitchStage.None;
            holder = PitchProtocol.Nobody;
            tired = readyAt = 0f;
            flags = 0;
            windup = WindupStage.None;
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
                    bool had = HoldsBall;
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
                    byte newWindup = 0;
                    if (reader.Length > reader.Position) reader.ReadValueSafe(out newWindup);
                    if ((WindupStage)newWindup != windup) windupSince = Time.unscaledTime;
                    windup = (WindupStage)newWindup;
                    if (HoldsBall && !had) held++;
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
            if (mine) return PitcherHint(wait);

            if (stage == PitchStage.Ready && me != null && me.OwnerClientId == AtBatManager.BatterId)
                return wait > 0 ? $"Get ready! The pitcher can throw in {wait}."
                    : Windup == WindupStage.WindingUp ? "The pitcher winds up. Hold the bat back!"
                    : Windup == WindupStage.Ready ? "The pitch can come any moment now. Swing when it does!"
                    : $"Hold the bat back, and swing it at the ball when it comes. Walk to stand closer or further away, scroll to move the bat. Hold {BuntKey()} to bunt.";

            string button = PitchInput.ButtonName;
            if (HoldsBall) return PitchInput.IsHolding ? $"Swing, and let go of {button} to throw the ball."
                : $"Swing to throw the ball, or hold {button} to keep it on your stick.";
            if (IsAtBall(me)) return $"Hold {button} to pick up the ball with your stick.";

            // Off the mound the pitcher loses the ball.
            if (stage != PitchStage.Ready || holder != PitchProtocol.Nobody || me?.PlayerBody == null || !IsFielding(me, BaseballPosition.Pitcher)) return BenchView.Hint();
            Vector3 way = me.PlayerBody.transform.position - SpawnPointManager.PitcherSpawnByHand;
            return new Vector2(way.x, way.z).magnitude > Pitching.TakeDistance ? "Go to the mound to get the ball." : "";
        }

        private static string PitcherHint(int wait)
        {
            string button = PitchInput.ButtonName;
            if (Windup == WindupStage.FacesBase) return $"To throw to this base, hold {button}, swing, and let go. To pitch, turn to home plate.";
            if (wait > 0) return $"The batter is getting ready. You can pitch in {wait}.";
            if (BySwing) return "Pull your stick back, and swing it at home plate to throw the ball. A faster swing is a faster pitch, and a higher one goes higher.";
            if (!ByButton)
                return PitchInput.IsHolding ? "Now swing the ball, and let go to throw it!"
                    : $"Hold {button}, swing the ball, and let go to throw. A faster swing is a faster pitch, and it goes where your hand was.";
            switch (Windup)
            {
                case WindupStage.WindingUp: return "Pull your stick back, and wait until the ring has closed.";
                case WindupStage.Ready: return $"Now swing the ball at home plate, and let go of {button} in the swing!";
                case WindupStage.Spent: return $"Let go of {button}, and hold it again to wind up.";
                case WindupStage.TooSoon: return $"Too soon! Hold {button} again, and swing when the ring has closed.";
                case WindupStage.NoSwing: return $"The ball only flies off a fast swing. Hold {button} to wind up again, swing, and let go in the swing.";
                default: return $"Hold {button} to wind up. Then swing the ball at home plate, and let go in the swing. A faster swing is a faster pitch.";
            }
        }

        // Somebody who doesn't know yet how to pick up the ball, and is close enough to. In the warmup they can try it.
        private static bool IsAtBall(Player me)
        {
            GamePhase phase = GlobalStateManager.GameState.Phase;
            if (!ByButton || held >= KNOWS_HOW || holder != PitchProtocol.Nobody || stage == PitchStage.Ready || stage == PitchStage.Flying) return false;
            if (me?.PlayerBody == null || phase != GamePhase.Warmup && (phase != GamePhase.Play || me.Team != InningManager.FieldingTeam)) return false;
            Puck ball = PuckRegistry.GetPuck();
            return ball != null && ball.PredictedSpeed <= SLOW_BALL && Vector3.Distance(ball.transform.position, me.PlayerBody.transform.position) <= NEAR_BALL;
        }

        // Whatever the player has the stop key on: the server gets that one from every client.
        private static string BuntKey() => InputManager.StopAction != null ? InputManager.GetKeyBindDisplayString(InputManager.StopAction) : "Stop key";

        private static bool IsFielding(Player player, BaseballPosition position) =>
            player.Team == InningManager.FieldingTeam && PositionManager.GetPositionForPlayer(player) == position;

        private static bool ZoneMatters(Player me) => (stage == PitchStage.Ready || stage == PitchStage.Flying) && me != null
            && (AtBatManager.BatterId == me.OwnerClientId || BenchView.IsWatching || IsFielding(me, BaseballPosition.Pitcher) || IsFielding(me, BaseballPosition.Catcher));

        private void ShowZone(Player me)
        {
            float far = 0f;
            if (BenchView.TryGetView(out CameraView view)) far = view.DistanceTo(StrikeZoneShape.Center);
            else if (me.PlayerCamera != null) far = Vector3.Distance(me.PlayerCamera.transform.position, StrikeZoneShape.Center);
            bool ready = Windup == WindupStage.Ready;
            SetWidth(Mathf.Max(LINE_WIDTH, far * LINE_PER_METRE) * (ready ? READY_WIDTH : 1f));
            Color color = ready ? WindupView.ReadyColor : Windup == WindupStage.WindingUp ? WindupView.WindingColor : FrameColor;
            if (frame.startColor != color) frame.startColor = frame.endColor = color;

            float since = Time.unscaledTime - crossedAt;
            float seen = AtBatManager.BatterId == me.OwnerClientId ? Mathf.InverseLerp(MARK_GONE, MARK_FADES, since) : 1f;
            bool marked = crossed.HasValue && since > MARK_DELAY && seen > 0f;
            if (mark.enabled != marked) mark.enabled = marked;
            if (!marked) return;
            mark.transform.position = StrikeZoneShape.Center + StrikeZoneShape.Rotation * (Vector3)crossed.Value;
            mark.startColor = mark.endColor = new Color(MarkColor.r, MarkColor.g, MarkColor.b, MarkColor.a * seen);
        }

        // Both lines have their outer edge where the zone and the ball end. So a pitch is a strike just when its
        // mark touches the frame (StrikeZoneShape.Touches).
        private void SetWidth(float width)
        {
            if (Mathf.Abs(width - drawnWidth) < drawnWidth * 0.02f) return;
            drawnWidth = frame.widthMultiplier = mark.widthMultiplier = width;
            float across = 1f - 0.5f * width / StrikeZoneShape.Half.x, up = 1f - 0.5f * width / StrikeZoneShape.Half.y;
            frame.SetPosition(0, StrikeZoneShape.PointAt(-across, -up));
            frame.SetPosition(1, StrikeZoneShape.PointAt(across, -up));
            frame.SetPosition(2, StrikeZoneShape.PointAt(across, up));
            frame.SetPosition(3, StrikeZoneShape.PointAt(-across, up));
            for (int i = 0; i < MARK_POINTS; i++)
            {
                float turn = i * Mathf.PI * 2f / MARK_POINTS;
                mark.SetPosition(i, new Vector3(Mathf.Cos(turn), Mathf.Sin(turn), 0f) * (Batting.BallRadius - 0.5f * width));
            }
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
            lineMaterial = new Material(Shader.Find("Sprites/Default")) { name = "Baseball Zone" };
            frame = Outline(zone, 4, FrameColor);

            // Only the outline of the ball, lying in the frame: whoever looks through the zone has to see what is
            // behind it.
            var ball = new GameObject("BaseballPitchMark");
            ball.transform.SetParent(zone.transform, false);
            ball.transform.rotation = StrikeZoneShape.Rotation;
            mark = Outline(ball, MARK_POINTS, MarkColor);
            mark.useWorldSpace = false;
            mark.enabled = false;
        }

        private LineRenderer Outline(GameObject on, int points, Color color)
        {
            var line = on.AddComponent<LineRenderer>();
            line.sharedMaterial = lineMaterial;
            line.startColor = line.endColor = color;
            line.startWidth = line.endWidth = 1f;
            line.loop = true;
            line.shadowCastingMode = ShadowCastingMode.Off;
            line.receiveShadows = false;
            line.positionCount = points;
            return line;
        }
    }
}
#endif

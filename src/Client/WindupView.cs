#if !SERVER_BUILD
using UnityEngine;
using UnityEngine.Rendering;

namespace PuckBaseball
{
    // Everybody sees and hears a pitch coming. While the pitcher winds up a ring closes around the ball, with a sound
    // that rises. Once it has closed the ball can leave at any moment, for as long as the ring is there. The strike
    // zone's frame has the same colours (PitchView).
    // Comes after the cameras, which move in LateUpdate (BenchView).
    [DefaultExecutionOrder(1002)]
    internal sealed class WindupView : MonoBehaviour
    {
        public static readonly Color WindingColor = new Color(1f, 0.82f, 0.2f, 0.9f), ReadyColor = new Color(1f, 0.3f, 0.1f, 1f);

        // Metres, and so much more for each metre that the ball looks away: the batter has to see it as well as the pitcher.
        private const float OPEN = 0.35f, OPEN_PER_METRE = 0.09f, CLOSED = 0.19f, CLOSED_PER_METRE = 0.02f;
        private const float LINE = 0.01f, LINE_PER_METRE = 0.0045f;
        private const float READY_LINE = 1.6f, BEATS = 0.15f, BEATS_A_SECOND = 5f; // the ring that has closed
        private const int POINTS = 48;

        private const float TICK_SECONDS = 0.12f;
        private const int RATE = 44100;
        private const float LOUD = 0.5f, FAINT = 0.22f; // for the batter and the battery, and for everyone else

        private static WindupView instance;

        private LineRenderer ring;
        private Material material;
        private AudioSource source;
        private AudioClip sound;
        private bool wasWinding;

        public static void Initialize()
        {
            if (instance != null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
            var go = new GameObject("BaseballWindupView");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<WindupView>();
            instance.Build();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            if (instance.material != null) Destroy(instance.material);
            if (instance.sound != null) Destroy(instance.sound);
            BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        private void LateUpdate()
        {
            WindupStage stage = SceneView.IsCovering ? WindupStage.None : PitchView.Windup;
            bool winding = stage == WindupStage.WindingUp, ready = stage == WindupStage.Ready;
            if (winding && !wasWinding) Play();
            else if (!winding && !ready && source.isPlaying) source.Stop();
            wasWinding = winding;

            Puck ball = winding || ready ? PuckRegistry.GetPuck() : null;
            bool shown = ball != null && TryGetView(out CameraView view) && Draw(ball.transform.position, view, ready);
            if (ring.enabled != shown) ring.enabled = shown;
        }

        private static bool TryGetView(out CameraView view)
        {
            if (BenchView.TryGetView(out view)) return true;
            BaseCamera camera = CameraManager.GetActiveCamera();
            if (camera != null) view = CameraView.Of(camera);
            return camera != null;
        }

        private bool Draw(Vector3 ball, CameraView view, bool ready)
        {
            float far = view.DistanceTo(ball);
            if (far < 0.1f) return false;

            float open = 1f - Mathf.Clamp01(PitchView.WindupLasts / Pitching.WindupSeconds);
            if (ready) open = 0f;
            float radius = Mathf.Lerp(CLOSED + CLOSED_PER_METRE * far, OPEN + OPEN_PER_METRE * far, open);
            if (ready) radius *= 1f + BEATS * Mathf.Abs(Mathf.Sin(PitchView.WindupLasts * BEATS_A_SECOND * Mathf.PI));

            ring.transform.SetPositionAndRotation(ball, Quaternion.LookRotation(ball - view.From));
            ring.transform.localScale = Vector3.one * radius;
            ring.widthMultiplier = (LINE + LINE_PER_METRE * far) * (ready ? READY_LINE : 1f);
            Color color = ready ? ReadyColor : WindingColor;
            if (ring.startColor != color) ring.startColor = ring.endColor = color;
            return true;
        }

        private void Play()
        {
            Player me = PuckPlayers.Local;
            bool near = me != null && (me.OwnerClientId == AtBatManager.BatterId || me.Team == InningManager.FieldingTeam
                && PositionManager.GetPositionForPlayer(me) is BaseballPosition.Pitcher or BaseballPosition.Catcher);
            source.volume = BaseballAudioManager.GameVolume * (near ? LOUD : FAINT);
            source.Play();
        }

        // ---- building ----

        private void Build()
        {
            // Over everything: the pitcher has the ball behind them when they wind up, and it is close to the ground.
            material = new Material(Canvas.GetDefaultCanvasMaterial()) { name = "Baseball Windup" };
            material.SetInt("unity_GUIZTestMode", (int)CompareFunction.Always);
            var on = new GameObject("BaseballWindupRing");
            on.transform.SetParent(transform, false);
            ring = on.AddComponent<LineRenderer>();
            ring.sharedMaterial = material;
            ring.startWidth = ring.endWidth = 1f;
            ring.useWorldSpace = false;
            ring.loop = true;
            ring.shadowCastingMode = ShadowCastingMode.Off;
            ring.receiveShadows = false;
            ring.positionCount = POINTS;
            for (int i = 0; i < POINTS; i++)
            {
                float turn = i * Mathf.PI * 2f / POINTS;
                ring.SetPosition(i, new Vector3(Mathf.Cos(turn), Mathf.Sin(turn), 0f));
            }
            ring.enabled = false;

            sound = MakeSound();
            source = gameObject.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.spatialBlend = 0f;
            source.clip = sound;
        }

        // Air that rises as long as the windup lasts, and two notes when it is over
        private static AudioClip MakeSound()
        {
            int rising = Mathf.RoundToInt(Pitching.WindupSeconds * RATE), count = rising + Mathf.RoundToInt(TICK_SECONDS * RATE);
            var samples = new float[count];
            var noise = new System.Random(5);
            float low = 0f, band = 0f;
            for (int i = 0; i < count; i++)
            {
                if (i < rising)
                {
                    float done = i / (float)rising;
                    // A filter that lets through what is around one pitch, and that pitch goes up
                    float sharp = 2f * Mathf.Sin(Mathf.PI * Mathf.Lerp(250f, 1500f, done * done) / RATE);
                    low += sharp * band;
                    band += sharp * ((float)noise.NextDouble() * 2f - 1f - low - 0.35f * band);
                    samples[i] = band * 0.5f * done * Mathf.Min(1f, (1f - done) * 20f);
                }
                else
                {
                    float at = (i - rising) / (float)RATE;
                    samples[i] = (Mathf.Sin(at * 1320f * 2f * Mathf.PI) + 0.5f * Mathf.Sin(at * 1980f * 2f * Mathf.PI)) * 0.4f * Mathf.Min(1f, at * 500f) * Mathf.Exp(-at * 35f);
                }
            }
            AudioClip made = AudioClip.Create("Baseball Windup", count, 1, RATE, false);
            made.SetData(samples, 0);
            return made;
        }
    }
}
#endif

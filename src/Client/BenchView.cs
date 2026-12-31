#if !SERVER_BUILD
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

namespace PuckBaseball
{
    // For those who wait in the dugout until they bat. The Use key takes their eyes from the seat to a television
    // camera, which follows the game by itself, then to one that they fly, and back. It is only a picture: they
    // stay on their seat and hear what one hears there. At bat, on base and in the field they see through their
    // own eyes, without doing anything.
    // It comes last in a frame, after the scenes, which cover this too.
    [DefaultExecutionOrder(1001)]
    internal sealed class BenchView : MonoBehaviour
    {
        private enum Place { Seat, Television, Flight }

        private const float SETTLES = 0.3f;         // seconds. The server says in several messages who goes where
        private const float EXPLAINS = 8f;          // seconds, how to fly

        // The television camera. A pitch from behind the pitcher, and the rest from above home plate, with the ball
        // in the middle.
        private static readonly Vector3 PitchFrom = SceneView.Spot(4f, 9f, 60f), PitchAt = SceneView.Spot(0f, 1.2f, 4f);
        private static readonly Vector3 FieldFrom = SceneView.Spot(0f, 13f, -14f), Infield = SceneView.Spot(0f, 0f, 24f);
        private const float PITCH_ANGLE = 11f;      // degrees
        private const float TO_THE_FIELD = 0.2f, TO_THE_PITCH = 1f; // seconds until it cuts there
        private const float AWAY = 2.5f;            // metres in front of the plate. A pitch that isn't hit ends behind it
        private const float AROUND = 13f, NARROW = 20f, WIDE = 50f; // metres above and below the ball, and degrees
        private const float FOLLOWS = 0.2f;         // seconds that it is behind the ball

        // Flying, which goes like the game's own for spectators, only faster: a ball field is larger than a rink
        private const float PACE = 11f, SPRINT = 26f, GLIDES = 0.2f, TURNS = 10f;
        private const float LOWEST = 0.4f, HIGHEST = 40f, FURTHEST = 100f; // metres, the last one from the middle of the field
        private static readonly Vector3 Middle = SceneView.Spot(0f, 0f, 62f);

        private static BenchView instance;
        private static Place chosen;                // kept for the next time they wait

        private FilmCamera film;
        private CameraView view;
        private bool waits, watching;
        private float waitsSince, chosenAt;         // Time.unscaledTime
        private PlayerBody self;                    // this player's own character, while it can be seen

        private bool onField;                       // the television camera is the one above the plate
        private float agreesAt;                     // ... and that was right the last time
        private Vector3 aim, drift;

        private bool hasFlown;
        private Vector3 at, to, speed;
        private Vector2 look, turn;                 // degrees down and to the right, now and soon

        public static bool IsWatching => instance != null && instance.watching;
        public static bool IsFlying => IsWatching && chosen == Place.Flight;

        public static bool TryGetView(out CameraView view)
        {
            view = IsWatching ? instance.view : default;
            return IsWatching;
        }

        public static void Initialize()
        {
            if (instance != null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
            var go = new GameObject("BaseballBenchView");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BenchView>();
            instance.film = new FilmCamera(go.transform);
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            instance.ShowSelf(false);
            instance.film.Destroy();
            BaseballMode.Discard(instance.gameObject);
            instance = null;
            chosen = Place.Seat;
        }

        // ---- who may watch ----

        private bool MayChoose => waits && Time.unscaledTime - waitsSince > SETTLES;

        private static bool IsWaiting(Player me, BaseCamera eye) => eye != null && eye.Type == GameCameraType.Player
            && me != null && me.PlayerBody != null && me.Team == InningManager.BattingTeam && GlobalStateManager.GameState.Phase != GamePhase.Warmup
            && SpawnPointManager.IsInDugout(me.PlayerBody.transform.position);

        // What the line at the bottom says (PitchView)
        public static string Hint()
        {
            if (instance == null || !instance.MayChoose) return "";
            string use = Key(InputManager.UseAction);
            switch (chosen)
            {
                case Place.Television: return $"{use}: fly around";
                case Place.Flight when Time.unscaledTime - instance.chosenAt < EXPLAINS:
                    return $"Fly with the keys you walk with. {Key(InputManager.JumpAction)} goes up and {Key(InputManager.SlideAction)} goes down. {use}: back to your seat";
                case Place.Flight: return $"{use}: back to your seat";
                default: return $"Waiting to bat? {use}: watch the game on TV";
            }
        }

        private static string Key(InputAction action) => action != null ? InputManager.GetKeyBindDisplayString(action) : "";

        private void LateUpdate()
        {
            float now = Time.unscaledTime;
            BaseCamera eye = CameraManager.GetActiveCamera();
            bool did = waits;
            waits = IsWaiting(PuckPlayers.Local, eye);
            if (waits != did) waitsSince = now;

            // Position select and the like have a camera of their own. Otherwise a moment later, and not while a
            // scene shows how the play ended: the view stays what it was.
            if (eye != null && eye.Type != GameCameraType.Player) watching = false;
            else if (now - waitsSince > SETTLES && !SceneView.ShowsOldView) Watch(waits && chosen != Place.Seat);

            if (MayChoose && !SceneView.IsCovering && InputUtils.IsGameplayInputAllowed() && InputManager.UseAction.WasPressedThisFrame())
            {
                chosen = chosen == Place.Flight ? Place.Seat : chosen + 1;
                chosenAt = now;
                Watch(chosen != Place.Seat);
            }

            if (watching)
            {
                film.Copy(eye);
                view = chosen == Place.Flight ? Fly() : Televise();
                film.Look(view);
            }
            film.Switch(watching && !SceneView.IsCovering, eye);
            ShowSelf(SceneView.IsCovering ? SceneView.ShowsSelf : watching);
        }

        private void Watch(bool on)
        {
            if (on && !watching)
            {
                onField = false;
                agreesAt = float.MinValue; // no waiting for the first cut
            }
            watching = on;
        }

        // This player doesn't see their own character, unless it is from another camera.
        private void ShowSelf(bool shown)
        {
            Player me = PuckPlayers.Local;
            PlayerBody mine = shown && me != null ? me.PlayerBody : null;
            if (self != null && self != mine && self.Player != null && self.Player.PlayerCamera != null && self.Player.PlayerCamera.IsEnabled) self.MeshRendererHider.HideMeshRenderers();
            self = mine;
            if (self != null) self.MeshRendererHider.ShowMeshRenderers(); // each time: a new camera hides them again
        }

        // ---- the television camera ----

        private CameraView Televise()
        {
            Puck ball = PuckRegistry.GetPuck();
            bool pitch = PitchView.Stage == PitchStage.Ready || PitchView.Stage == PitchStage.Flying;
            bool field = !pitch && (onField || ball != null && StrikeZoneShape.ToLocal(ball.transform.position).z > AWAY);
            bool cuts = field != onField && Time.unscaledTime - agreesAt > (field ? TO_THE_FIELD : TO_THE_PITCH);
            if (cuts) onField = field;
            if (field == onField) agreesAt = Time.unscaledTime;
            if (!onField) return CameraView.Towards(PitchFrom, PitchAt, PITCH_ANGLE);

            // Not quite to the ball: a bit of the ground below it and of the infield is worth seeing too.
            if (ball != null)
            {
                Vector3 target = Vector3.Lerp(ball.transform.position, Infield, 0.2f);
                target.y *= 0.7f;
                aim = cuts ? target : Vector3.SmoothDamp(aim, target, ref drift, FOLLOWS, Mathf.Infinity, Time.unscaledDeltaTime);
                if (cuts) drift = Vector3.zero;
            }
            float angle = 2f * Mathf.Atan(AROUND / Vector3.Distance(FieldFrom, aim)) * Mathf.Rad2Deg;
            return CameraView.Towards(FieldFrom, aim, Mathf.Clamp(angle, NARROW, WIDE));
        }

        // ---- flying ----

        private CameraView Fly()
        {
            // The first time from where the television camera is, later from where they were
            if (!hasFlown)
            {
                hasFlown = true;
                at = to = view.From;
                Vector3 angles = view.Facing.eulerAngles;
                look = turn = new Vector2(Mathf.DeltaAngle(0f, angles.x), angles.y);
            }

            float passed = Time.unscaledDeltaTime;
            if (!SceneView.IsCovering && InputUtils.IsGameplayInputAllowed())
            {
                if (!GlobalStateManager.UIState.IsMouseRequired)
                {
                    Vector2 mouse = InputManager.StickAction.ReadValue<Vector2>() * SettingsManager.LookSensitivity;
                    if (!float.IsNaN(mouse.x) && !float.IsNaN(mouse.y)) turn = new Vector2(Mathf.Clamp(turn.x - mouse.y, -89f, 89f), turn.y + mouse.x);
                }
                var way = new Vector3(Pressed(InputManager.TurnRightAction) - Pressed(InputManager.TurnLeftAction),
                    Pressed(InputManager.JumpAction) - Pressed(InputManager.SlideAction),
                    Pressed(InputManager.MoveForwardAction) - Pressed(InputManager.MoveBackwardAction));
                to += Quaternion.Euler(look) * way * ((InputManager.SprintAction.IsPressed() ? SPRINT : PACE) * passed);
                Vector3 off = Vector3.ClampMagnitude(new Vector3(to.x - Middle.x, 0f, to.z - Middle.z), FURTHEST);
                to = new Vector3(Middle.x + off.x, Mathf.Clamp(to.y, LOWEST, HIGHEST), Middle.z + off.z);
            }
            at = Vector3.SmoothDamp(at, to, ref speed, GLIDES, Mathf.Infinity, passed);
            look = Vector2.Lerp(look, turn, TURNS * passed);
            return new CameraView(at, Quaternion.Euler(look), SettingsManager.Fov);
        }

        private static float Pressed(InputAction action) => action.IsPressed() ? 1f : 0f;
    }
}
#endif

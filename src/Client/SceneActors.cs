#if !SERVER_BUILD
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace PuckBaseball
{
    // The characters in a scene. Only their pictures move, the mesh of the body and the one of the stick. The
    // body stays where the server has it, and Release puts everything back.
    internal sealed class SceneActors
    {
        public const float Speed = 9f;                  // m/s, running
        private const float SPEED_UP = 0.35f;           // seconds until they are that fast
        private const float SLOW_DOWN = 1.2f;           // metres before they arrive
        private const float STRIDES = 2.6f, HOP = 0.13f, SWAY = 4f, LEAN = 12f; // a second, metres, degrees

        private const float MEMORY = 0.6f;              // seconds
        private const float JUMP = 1.5f;                // metres in one frame: the server has put them somewhere else
        private const ulong EYE = ulong.MaxValue;       // this player's view, among the characters
        private static readonly Vector3 AWAY = Vector3.down * 200f;
        private const string TORSO = "Groin Bone/Torso Bone";

        private sealed class Actor
        {
            public PlayerBody Body;
            public Transform Torso, Head;
            public Pose Mesh;           // as it was, in the space of its parent
            public Stick Stick;
            public Pose StickMesh;
            public int Placed;          // in this frame
        }

        private struct Moment
        {
            public float When;
            public Pose Body;
            public Quaternion Look;     // of torso and head, which the game always turns the same way
            public PlayerBody Character;
            public Stick Stick;
            public bool Bat;
        }

        private readonly Dictionary<PlayerBody, Actor> actors = new Dictionary<PlayerBody, Actor>();
        private readonly List<PlayerBody> gone = new List<PlayerBody>();
        private readonly Dictionary<ulong, List<Moment>> lately = new Dictionary<ulong, List<Moment>>();
        private readonly Dictionary<ulong, Moment> before = new Dictionary<ulong, Moment>();
        private PlayerBody self;        // this player's, while it can be seen
        private int ground;

        // ---- where everyone was ----

        // Every frame, also without a scene.
        public void Remember(BaseCamera eye)
        {
            foreach (var player in PuckPlayers.All)
            {
                if (player.PlayerBody == null) continue;
                Transform torso = Bone(player.PlayerBody, TORSO);
                Remember(player.OwnerClientId, new Moment
                {
                    Body = PoseOf(player), Look = torso != null ? torso.localRotation : Quaternion.identity,
                    Character = player.PlayerBody, Stick = player.Stick, Bat = BatView.Has(player),
                });
            }
            if (eye != null) Remember(EYE, new Moment { Body = new Pose(eye.transform.position, eye.transform.rotation) });
        }

        private void Remember(ulong who, Moment now)
        {
            if (!lately.TryGetValue(who, out var moments)) lately[who] = moments = new List<Moment>();
            now.When = Time.unscaledTime;
            while (moments.Count > 0 && now.When - moments[0].When > MEMORY) moments.RemoveAt(0);
            moments.Add(now);
        }

        // When the sides change the server moves everyone at once, sometimes a few frames before the scene starts.
        // It starts with everyone where they were before that.
        public void Begin()
        {
            before.Clear();
            foreach (var pair in lately.ToArray())
            {
                var moments = pair.Value;
                if (Time.unscaledTime - moments[moments.Count - 1].When > MEMORY)
                {
                    lately.Remove(pair.Key); // has left
                    continue;
                }
                Moment moment = moments[BeforeJump(moments)];
                moment.Character = moments[0].Character; // a new one, or a new stick, comes a little before they are moved
                moment.Stick = moments[0].Stick;
                moment.Bat = moments[0].Bat;
                before[pair.Key] = moment;
            }
        }

        // The last one, or the one before the first jump
        private static int BeforeJump(List<Moment> moments)
        {
            int last = 0;
            while (last + 1 < moments.Count && Vector3.Distance(moments[last].Body.position, moments[last + 1].Body.position) < JUMP) last++;
            return last;
        }

        public Pose Before(Player player) => before.TryGetValue(player.OwnerClientId, out var moment) ? moment.Body : PoseOf(player);

        // Where this player looked from, and whether they have been moved in the last moments
        public Pose? Eye => before.TryGetValue(EYE, out var moment) ? moment.Body : (Pose?)null;
        public bool EyeJumped => lately.TryGetValue(EYE, out var moments) && BeforeJump(moments) < moments.Count - 1;

        public static Pose PoseOf(Player player) => new Pose(player.PlayerBody.transform.position, player.PlayerBody.transform.rotation);

        // ---- placing them ----

        public void Place(Player player, Vector3 at, Quaternion facing, Vector3? lookAt = null, bool withStick = true)
        {
            if (!TryTake(player, out Actor actor)) return;
            actor.Body.PlayerMesh.transform.SetPositionAndRotation(at, facing);
            Quaternion look = Quaternion.identity;
            if (lookAt.HasValue && actor.Head != null)
            {
                Vector3 way = Quaternion.Inverse(facing) * (lookAt.Value - actor.Head.position);
                float across = Mathf.Atan2(way.x, way.z) * Mathf.Rad2Deg, down = -Mathf.Atan2(way.y, new Vector2(way.x, way.z).magnitude) * Mathf.Rad2Deg;
                look = Quaternion.Euler(Mathf.Clamp(down / 2f, -20f, 30f), Mathf.Clamp(across / 2f, -45f, 45f), 0f);
            }
            Turn(actor, look);
            MoveStick(actor, at, facing, withStick);
        }

        // As they stood when the scene began, without what they got for the next half-inning: a stick, or a
        // catcher's pads right before this player's eyes. The last batter still has the bat, in any case.
        public void Freeze(Player player)
        {
            if (!before.TryGetValue(player.OwnerClientId, out var moment) || !TryTake(player, out Actor actor)) return;
            bool mine = player == PuckPlayers.Local;
            if (moment.Bat) BatView.Give(player, true);
            Vector3 at = mine && player.PlayerBody != moment.Character ? AWAY : moment.Body.position;
            actor.Body.PlayerMesh.transform.SetPositionAndRotation(at, moment.Body.rotation);
            Turn(actor, moment.Look);
            MoveStick(actor, at, moment.Body.rotation, !mine && (moment.Bat || player.Stick == moment.Stick));
        }

        public void Hide(Player player) => Place(player, AWAY, Quaternion.identity);

        // Straight from one place to the other, as far as they get in this time.
        public void Run(Player player, Pose from, Pose to, float seconds, float speed = Speed)
        {
            Vector3 way = to.position - from.position;
            way.y = 0f;
            float far = way.magnitude;
            if (far < 0.1f)
            {
                Place(player, to.position, to.rotation);
                return;
            }

            seconds = Mathf.Max(0f, seconds);
            float pace = Mathf.Min(seconds / SPEED_UP, 1f);
            float left = far - speed * (seconds < SPEED_UP ? seconds * pace / 2f : seconds - SPEED_UP / 2f);
            if (left < SLOW_DOWN)
            {
                float soft = Mathf.Exp((left - SLOW_DOWN) / SLOW_DOWN);
                left = Mathf.Min(far, SLOW_DOWN * soft);
                pace *= soft;
            }

            float gone = 1f - left / far;
            Vector3 at = from.position + way * gone;
            at.y = Mathf.Lerp(from.position.y, to.position.y, gone);
            at = OnGround(at);

            float step = Mathf.Sin((seconds * STRIDES * Mathf.Sqrt(speed / Speed) + player.OwnerClientId % 7 * 0.29f) * Mathf.PI);
            float effort = pace * Mathf.Sqrt(speed / Speed);
            at.y += Mathf.Abs(step) * HOP * effort;
            Quaternion facing = Quaternion.Slerp(gone < 0.5f ? from.rotation : to.rotation, Quaternion.LookRotation(way), pace);
            Place(player, at, facing * Quaternion.Euler(LEAN * effort * effort, 0f, step * SWAY * effort));
        }

        // This player doesn't see their own character, except in a scene.
        public void ShowSelf(bool shown)
        {
            Player me = PuckPlayers.Local;
            PlayerBody mine = shown && me != null ? me.PlayerBody : null;
            if (self != null && self != mine && self.Player != null && self.Player.PlayerCamera != null && self.Player.PlayerCamera.IsEnabled) self.MeshRendererHider.HideMeshRenderers();
            self = mine;
            if (self != null) self.MeshRendererHider.ShowMeshRenderers(); // each time: a new camera hides them again
        }

        // At the end of every frame of a scene: whoever isn't in it any more goes back.
        public void EndFrame()
        {
            gone.Clear();
            foreach (var pair in actors)
                if (pair.Key == null || pair.Value.Placed != Time.frameCount) gone.Add(pair.Key);
            foreach (var body in gone)
            {
                PutBack(actors[body]);
                actors.Remove(body);
            }
        }

        public void Release()
        {
            foreach (var actor in actors.Values) PutBack(actor);
            actors.Clear();
            BatView.Refresh();
            ShowSelf(false);
        }

        // ---- the parts ----

        private bool TryTake(Player player, out Actor actor)
        {
            actor = null;
            PlayerBody body = player != null ? player.PlayerBody : null;
            if (body == null || body.PlayerMesh == null) return false;
            if (!actors.TryGetValue(body, out actor))
            {
                Transform mesh = body.PlayerMesh.transform;
                actors[body] = actor = new Actor
                {
                    Body = body, Mesh = new Pose(mesh.localPosition, mesh.localRotation),
                    Torso = Bone(body, TORSO), Head = Bone(body, TORSO + "/Head Bone"),
                };
            }
            actor.Placed = Time.frameCount;
            if (actor.Stick == player.Stick) return true;
            actor.Stick = player.Stick;
            if (actor.Stick != null) actor.StickMesh = new Pose(actor.Stick.StickMesh.transform.localPosition, actor.Stick.StickMesh.transform.localRotation);
            return true;
        }

        private static Transform Bone(PlayerBody body, string path) => body.PlayerMesh != null ? body.PlayerMesh.transform.Find(path) : null;

        private static void Turn(Actor actor, Quaternion look)
        {
            if (actor.Torso != null) actor.Torso.localRotation = look;
            if (actor.Head != null) actor.Head.localRotation = look;
        }

        // The stick is an object of its own, held as the server has it. It goes along with the body.
        private static void MoveStick(Actor actor, Vector3 at, Quaternion facing, bool shown)
        {
            if (actor.Stick == null) return;
            Transform body = actor.Body.transform, mesh = actor.Stick.StickMesh.transform, parent = mesh.parent;
            Quaternion turn = facing * Quaternion.Inverse(body.rotation);
            Vector3 from = body.position, to = shown ? at : AWAY;
            mesh.SetPositionAndRotation(to + turn * (parent.TransformPoint(actor.StickMesh.position) - from), turn * parent.rotation * actor.StickMesh.rotation);
            if (actor.Stick.TryGetComponent<BatView>(out var bat)) bat.Move(from, to, turn);
        }

        private static void PutBack(Actor actor)
        {
            if (actor.Body != null && actor.Body.PlayerMesh != null) actor.Body.PlayerMesh.transform.SetLocalPositionAndRotation(actor.Mesh.position, actor.Mesh.rotation);
            if (actor.Stick == null) return;
            actor.Stick.StickMesh.transform.SetLocalPositionAndRotation(actor.StickMesh.position, actor.StickMesh.rotation);
            if (actor.Stick.TryGetComponent<BatView>(out var bat)) bat.Move(Vector3.zero, Vector3.zero, Quaternion.identity);
        }

        // The mound is higher than the rest.
        public Vector3 OnGround(Vector3 near)
        {
            if (ground == 0) ground = Physics.DefaultRaycastLayers & ~LayerMask.GetMask("Stick", "Puck", "Player", "Player Mesh");
            return Physics.Raycast(near + Vector3.up, Vector3.down, out var hit, 2f, ground, QueryTriggerInteraction.Ignore) ? hit.point : near;
        }
    }
}
#endif

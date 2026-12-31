#if !SERVER_BUILD
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace PuckBaseball
{
    // Puts a baseball bat in the batter's hands in place of the hockey stick. It is held the way the server
    // plays with it (Batting.Hold), so the ball comes off where the bat is.
    // The bat is the one from Wii Sports. Its shape is round, so it is made here from the model's outline.
    internal sealed class BatView : MonoBehaviour
    {
        private const string PICTURE = "bat.png";

        // Along the bat from the knob, radius, height in the picture. In the model's own size.
        private static readonly Vector3[] Rings =
        {
            new Vector3(0.0063f, 0.0208f, 0.000f), new Vector3(0.0149f, 0.0372f, 0.021f),
            new Vector3(0.0242f, 0.0364f, 0.035f), new Vector3(0.0354f, 0.0243f, 0.049f),
            new Vector3(0.0978f, 0.0201f, 0.136f), new Vector3(0.1897f, 0.0232f, 0.273f),
            new Vector3(0.4598f, 0.0447f, 0.676f), new Vector3(0.6476f, 0.0552f, 0.915f),
            new Vector3(0.6652f, 0.0509f, 0.959f), new Vector3(0.6785f, 0.0352f, 1.000f),
        };
        private const float KNOB = 0.0037f, TIP = 0.6860f;
        private static readonly Vector3 KnobPicture = new Vector3(0.813f, 0.118f, 0.027f); // centre and radius
        private static readonly Vector3 TipPicture = new Vector3(0.817f, 0.562f, 0.05f);
        private const float LABEL = 0.255f; // how far around the picture has the middle of the label
        private const int AROUND = 24;

        private const float THICKNESS = 2.45f; // of the model's, see Batting.Length

        private static Mesh mesh;
        private static Texture2D picture;
        private static Material material;

        private Stick stick;
        private Renderer[] hidden;
        private GameObject bat;
        private Pose held;  // the way the server has it
        private float choke;

        public static void Initialize()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return; // dedicated server
            if (!MakeAssets()) return;

            AtBatManager.OnCountChanged += Refresh; // the count comes with who is at bat
            ModeEvents.Subscribe<StickSpawned>(OnStickSpawned);
            Refresh();
        }

        public static void Shutdown()
        {
            AtBatManager.OnCountChanged -= Refresh;
            ModeEvents.Unsubscribe<StickSpawned>(OnStickSpawned);
            foreach (var player in PuckPlayers.All) Give(player, false);

            foreach (var thing in new Object[] { mesh, picture, material })
                if (thing != null) Destroy(thing);
            mesh = null;
            picture = null;
            material = null;
        }

        private static void OnStickSpawned(StickSpawned message) => Refresh();

        // Only the batter has one. A scene gives it back to the last one for a moment (SceneActors).
        public static void Refresh()
        {
            if (mesh == null) return;
            foreach (var player in PuckPlayers.All) Give(player, player.OwnerClientId == AtBatManager.BatterId);
        }

        public static bool Has(Player player) => player.Stick != null && player.Stick.TryGetComponent<BatView>(out _);

        public static void Give(Player player, bool wanted)
        {
            var stick = player.Stick;
            if (stick == null || stick.StickMesh == null) return;
            bool has = stick.TryGetComponent<BatView>(out var view);
            if (wanted && !has) stick.gameObject.AddComponent<BatView>();
            else if (!wanted && has) DestroyImmediate(view);
        }

        private void Awake()
        {
            stick = GetComponent<Stick>();
            hidden = stick.StickMesh.GetComponentsInChildren<Renderer>(true);
            foreach (var part in hidden) part.forceRenderingOff = true;

            // On the stick's layer for the game's outlines
            bat = new GameObject("Baseball Bat") { layer = hidden.Length > 0 ? hidden[0].gameObject.layer : gameObject.layer };
            bat.transform.SetParent(transform, false);
            bat.AddComponent<MeshFilter>().sharedMesh = mesh;
            bat.AddComponent<MeshRenderer>().sharedMaterial = material;
            LateUpdate();
        }

        private void LateUpdate()
        {
            Player player = stick.Player;
            if (player == null || player.StickPositioner == null || player.PlayerInput == null) return;
            choke = Mathf.MoveTowards(choke, Batting.Choke(player.PlayerInput.BladeAngleInput.ServerValue, PitchView.LongReach), Batting.ChokeSpeed * Time.deltaTime);
            Batting.Bat now = Batting.Hold(player.StickPositioner.RaycastOriginPosition, stick.BladeHandlePosition, choke);
            held = new Pose(now.Knob, Quaternion.LookRotation(now.End - now.Knob, transform.up));
            bat.transform.SetPositionAndRotation(held.position, held.rotation);
        }

        // For the rest of this frame, along with a batter who is drawn somewhere else (SceneActors).
        public void Move(Vector3 from, Vector3 to, Quaternion turn) =>
            bat.transform.SetPositionAndRotation(to + turn * (held.position - from), turn * held.rotation);

        private void OnDestroy()
        {
            foreach (var part in hidden)
                if (part != null) part.forceRenderingOff = false;
            if (bat != null) Destroy(bat);
        }

        // ---- making the bat ----

        private static bool MakeAssets()
        {
            try
            {
                var lit = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Universal Render Pipeline/Simple Lit");
                if (lit == null) throw new InvalidOperationException("no lit shader");

                picture = new Texture2D(2, 2, TextureFormat.RGBA32, true) { name = "Baseball Bat", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear, anisoLevel = 4 };
                if (!picture.LoadImage(File.ReadAllBytes(Path.Combine(StadiumReplacer.GetModDirectory(), PICTURE)), true))
                    throw new InvalidDataException($"{PICTURE} is not a picture");

                material = new Material(lit) { name = "Baseball Bat", mainTexture = picture };
                material.SetFloat("_Smoothness", 0.45f);
                material.SetFloat("_Metallic", 0f);
                mesh = MakeBat(Batting.Length, THICKNESS);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] BatView: the batter keeps the hockey stick: {ex.Message}");
                return false;
            }
        }

        // Lies along z with the knob at 0, and the label up.
        internal static Mesh MakeBat(float length, float thickness)
        {
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var triangles = new List<int>();
            float scale = length / TIP;

            for (int ring = 0; ring < Rings.Length; ring++)
            {
                Vector3 before = Rings[Mathf.Max(ring - 1, 0)], after = Rings[Mathf.Min(ring + 1, Rings.Length - 1)];
                float along = (after.x - before.x) * scale, wider = (after.y - before.y) * thickness;
                for (int step = 0; step <= AROUND; step++)
                {
                    float u = step / (float)AROUND;
                    Vector3 outward = Outward(u);
                    vertices.Add(outward * (Rings[ring].y * thickness) + Vector3.forward * (Rings[ring].x * scale));
                    normals.Add((outward * along - Vector3.forward * wider).normalized);
                    uvs.Add(new Vector2(u, Rings[ring].z));
                    if (step == AROUND || ring == Rings.Length - 1) continue;
                    int a = ring * (AROUND + 1) + step, b = a + AROUND + 1;
                    triangles.AddRange(new[] { a, b, a + 1, a + 1, b, b + 1 });
                }
            }

            Close(0, KNOB * scale, KnobPicture, Vector3.back);
            Close((Rings.Length - 1) * (AROUND + 1), TIP * scale, TipPicture, Vector3.forward);

            var made = new Mesh { name = "Baseball Bat" };
            made.SetVertices(vertices);
            made.SetNormals(normals);
            made.SetUVs(0, uvs);
            made.SetTriangles(triangles, 0);
            made.RecalculateTangents();
            made.RecalculateBounds();
            return made;

            void Close(int ring, float along, Vector3 where, Vector3 facing)
            {
                int centre = vertices.Count;
                vertices.Add(Vector3.forward * along);
                normals.Add(facing);
                uvs.Add(where);
                for (int step = 0; step <= AROUND; step++)
                {
                    float turn = step * Mathf.PI * 2f / AROUND;
                    vertices.Add(vertices[ring + step]);
                    normals.Add(facing);
                    uvs.Add(new Vector2(where.x + Mathf.Cos(turn) * where.z, where.y + Mathf.Sin(turn) * where.z));
                    if (step == AROUND) continue;
                    int a = centre + 1 + step, b = a + 1;
                    triangles.AddRange(facing.z > 0f ? new[] { centre, b, a } : new[] { centre, a, b });
                }
            }
        }

        private static Vector3 Outward(float u)
        {
            float turn = (u - LABEL) * Mathf.PI * 2f;
            return new Vector3(Mathf.Sin(turn), Mathf.Cos(turn), 0f);
        }
    }
}
#endif

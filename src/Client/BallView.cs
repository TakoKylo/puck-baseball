#if !SERVER_BUILD
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace PuckBaseball
{
    // Makes the puck look like a baseball, with a trail while it flies.
    internal sealed class BallView : MonoBehaviour
    {
        private const float RADIUS = 0.15f;       // BallBody.Radius, which clients don't have
        private const float TRAIL_SPEED = 9f;

        private static Mesh mesh;
        private static Texture2D skin;
        private static Material ballMaterial, trailMaterial;

        private Puck puck;
        private Renderer original;
        private GameObject ball;
        private TrailRenderer trail; // on its own object, as it would be outlined with the ball

        public static void Initialize()
        {
            ModeEvents.Subscribe<PuckSpawned>(OnPuckSpawned);
            foreach (var puck in PuckPucks.All) Dress(puck);
        }

        public static void Shutdown()
        {
            ModeEvents.Unsubscribe<PuckSpawned>(OnPuckSpawned);
            foreach (var puck in PuckPucks.All)
                if (puck.TryGetComponent<BallView>(out var view)) DestroyImmediate(view);

            foreach (var thing in new Object[] { mesh, skin, ballMaterial, trailMaterial })
                if (thing != null) Destroy(thing);
            mesh = null;
            skin = null;
            ballMaterial = trailMaterial = null;
        }

        private static void OnPuckSpawned(PuckSpawned message) => Dress(message.Puck);

        private static void Dress(Puck puck)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return; // dedicated server
            if (puck == null || puck.GetComponent<BallView>() != null) return;
            if (mesh == null) MakeAssets();
            if (ballMaterial != null) puck.gameObject.AddComponent<BallView>();
        }

        private void Awake()
        {
            puck = GetComponent<Puck>();
            var model = transform.Find("puck");
            if (model != null && model.TryGetComponent(out original)) original.forceRenderingOff = true;

            // On the puck's own layer, which is what the game's outline and silhouette options look for.
            ball = new GameObject("Baseball") { layer = original != null ? original.gameObject.layer : gameObject.layer };
            ball.transform.SetParent(transform, false);
            ball.AddComponent<MeshFilter>().sharedMesh = mesh;
            ball.AddComponent<MeshRenderer>().sharedMaterial = ballMaterial;

            if (trailMaterial == null) return;
            trail = new GameObject("Baseball Trail").AddComponent<TrailRenderer>();
            trail.transform.SetParent(transform, false);
            trail.sharedMaterial = trailMaterial;
            trail.time = 0.25f;
            trail.startWidth = RADIUS * 1.4f;
            trail.endWidth = 0f;
            trail.minVertexDistance = 0.1f;
            trail.startColor = new Color(1f, 1f, 1f, 0.45f);
            trail.endColor = new Color(1f, 1f, 1f, 0f);
            trail.shadowCastingMode = ShadowCastingMode.Off;
            trail.emitting = false;
        }

        private void Update()
        {
            bool hidden = SceneView.IsCovering;
            if (ball.activeSelf == hidden) ball.SetActive(!hidden);
            if (trail == null) return;
            trail.emitting = !hidden && puck.PredictedSpeed >= TRAIL_SPEED;
            if (hidden) trail.Clear();
        }

        private void OnDestroy()
        {
            if (original != null) original.forceRenderingOff = false;
            if (ball != null) Destroy(ball);
            if (trail != null) Destroy(trail.gameObject);
        }

        // ---- making the ball ----

        private static void MakeAssets()
        {
            mesh = MakeSphere(32, 20);
            skin = MakeSkin(512, 256);

            var lit = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Universal Render Pipeline/Simple Lit");
            if (lit != null)
            {
                ballMaterial = new Material(lit) { name = "Baseball", mainTexture = skin };
                ballMaterial.SetFloat("_Smoothness", 0.25f);
                ballMaterial.SetFloat("_Metallic", 0f);
            }
            else Debug.LogWarning($"[{Plugin.MOD_NAME}] BallView: no lit shader, the puck keeps its own look");

            var plain = Shader.Find("Sprites/Default");
            if (plain != null) trailMaterial = new Material(plain) { name = "Baseball Trail" };
        }

        private static Vector3 Direction(float u, float v)
        {
            float around = u * Mathf.PI * 2f, down = (1f - v) * Mathf.PI;
            return new Vector3(Mathf.Sin(down) * Mathf.Cos(around), Mathf.Cos(down), Mathf.Sin(down) * Mathf.Sin(around));
        }

        internal static Mesh MakeSphere(int around, int up)
        {
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var triangles = new List<int>();
            for (int y = 0; y <= up; y++)
            for (int x = 0; x <= around; x++)
            {
                var uv = new Vector2(x / (float)around, y / (float)up);
                var direction = Direction(uv.x, uv.y);
                vertices.Add(direction * RADIUS);
                normals.Add(direction);
                uvs.Add(uv);
                if (x == around || y == up) continue;
                int a = y * (around + 1) + x, b = a + around + 1;
                triangles.AddRange(new[] { a, b, b + 1, a, b + 1, a + 1 });
            }

            var made = new Mesh { name = "Baseball" };
            made.SetVertices(vertices);
            made.SetNormals(normals);
            made.SetUVs(0, uvs);
            made.SetTriangles(triangles, 0);
            made.RecalculateBounds();
            return made;
        }

        // White leather with one red seam that winds around the ball, and stitches across it.
        private static Texture2D MakeSkin(int width, int height)
        {
            const int steps = 1400;
            const int stitches = 108;
            const float reach = 0.085f;      // half the length of a stitch, in radians
            const float line = 0.016f;       // half the width of the seam

            var nearest = new float[width * height];
            var side = new float[width * height];
            for (int i = 0; i < nearest.Length; i++) nearest[i] = float.MaxValue;

            for (int step = 0; step < steps; step++)
            {
                Vector3 at = Seam(step / (float)steps);
                float v = 1f - Mathf.Acos(Mathf.Clamp(at.y, -1f, 1f)) / Mathf.PI;
                float u = Mathf.Repeat(Mathf.Atan2(at.z, at.x) / (Mathf.PI * 2f), 1f);
                int centreX = (int)(u * width), centreY = (int)(v * height);
                int spanY = Mathf.CeilToInt(reach / Mathf.PI * height) + 1;
                int spanX = Mathf.CeilToInt(reach / (Mathf.PI * 2f) * width / Mathf.Max(0.2f, Mathf.Sqrt(1f - at.y * at.y))) + 1;
                for (int y = Mathf.Max(0, centreY - spanY); y <= Mathf.Min(height - 1, centreY + spanY); y++)
                for (int dx = -spanX; dx <= spanX; dx++)
                {
                    int x = (centreX + dx + width) % width;
                    float distance = Vector3.Distance(Direction((x + 0.5f) / width, (y + 0.5f) / height), at);
                    int pixel = y * width + x;
                    if (distance >= nearest[pixel]) continue;
                    nearest[pixel] = distance;
                    side[pixel] = step / (float)steps;
                }
            }

            var leather = new Color(0.97f, 0.96f, 0.93f);
            var thread = new Color(0.78f, 0.10f, 0.12f);
            var pixels = new Color[width * height];
            for (int i = 0; i < pixels.Length; i++)
            {
                float seam = Mathf.Clamp01((line - nearest[i]) / 0.012f + 0.5f);
                // Slanted, so that they point along the ball like the real ones
                float phase = Mathf.Repeat(side[i] * stitches + nearest[i] * 5f, 1f);
                float stitch = nearest[i] < reach * 0.8f ? Mathf.Clamp01((0.24f - Mathf.Abs(phase - 0.5f)) / 0.12f) : 0f;
                pixels[i] = Color.Lerp(leather, thread, Mathf.Max(seam * 0.75f, stitch));
            }

            var made = new Texture2D(width, height, TextureFormat.RGBA32, true) { name = "Baseball", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, anisoLevel = 4 };
            made.SetPixels(pixels);
            made.Apply(true, true);
            return made;
        }

        // The usual curve for a baseball's seam, for t from 0 to 1.
        private static Vector3 Seam(float t)
        {
            const float gap = 0.44f; // how far it stays from the poles
            float turn = t * Mathf.PI * 4f;
            float down = Mathf.PI / 2f - (Mathf.PI / 2f - gap) * Mathf.Cos(turn);
            float around = turn / 2f + gap * Mathf.Sin(2f * turn);
            return new Vector3(Mathf.Sin(down) * Mathf.Cos(around), Mathf.Cos(down), Mathf.Sin(down) * Mathf.Sin(around));
        }
    }
}
#endif

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;

namespace PuckBaseball
{
    internal sealed class StadiumReplacer
    {
        private const string BundleFileName = "stadium.bundle";
        private const string PrefabName = "stadium";

        private AssetBundle bundle;
        private GameObject stadiumPrefab;
        private GameObject stadiumInstance;
        private string modDir;
        private UnityEngine.SceneManagement.Scene appliedScene;

        // The hockey arena while the stadium stands in its place, and what of it has to come back.
        private const float LOOK_EVERY = 1f;
        private readonly List<GameObject> arena = new List<GameObject>();
        private readonly List<Renderer> hiddenRenderers = new List<Renderer>();
        private readonly HashSet<Collider> disabledColliders = new HashSet<Collider>();
        private float nextLook;

        // The game has joined many parts of the arena into one mesh, which nobody can move or resize. So when
        // CompetitiveAdjustments makes the goals or the glass larger, this object of it draws them, hidden or not.
        private const string OTHER_DRAWER = "CompAdjustProxyDrawer";
        private GameObject otherDrawer;

        private PhysicsMaterial icePhysicsMaterial;
        private PhysicsMaterial boardsPhysicsMaterial;

        public void Enable()
        {
            modDir = GetModDirectory();
            TryLoadBundleAndPrefab();

            ModeEvents.Subscribe<LevelSpawned>(Event_Everyone_OnLevelSpawned);

            ModeEvents.Subscribe<LevelDespawned>(Event_Everyone_OnLevelDespawned);

            ModeEvents.Subscribe<SceneLoaded>(Event_OnSceneLoaded);
            ModeRunner.Ticked += Tick;

            TryApplyExistingLevel("enable");

            Debug.Log($"[{Plugin.MOD_NAME}] StadiumReplacer enabled. Bundle loaded: {bundle != null}");
        }

        public void Disable()
        {
            ModeEvents.Unsubscribe<LevelSpawned>(Event_Everyone_OnLevelSpawned);

            ModeEvents.Unsubscribe<LevelDespawned>(Event_Everyone_OnLevelDespawned);

            ModeEvents.Unsubscribe<SceneLoaded>(Event_OnSceneLoaded);
            ModeRunner.Ticked -= Tick;

            RestoreOriginalArena();
            SkyDriver.Remove();

            // Also the loaded assets: nothing uses them once the stadium is gone, and they would pile
            // up with every switch to baseball.
            try { bundle?.Unload(true); } catch { }

            bundle = null;
            stadiumPrefab = null;

            Debug.Log($"[{Plugin.MOD_NAME}] StadiumReplacer disabled.");
        }

        private void Event_Everyone_OnLevelSpawned(LevelSpawned message)
        {
            if (stadiumPrefab == null)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] Stadium prefab not loaded, skipping replacement.");
                return;
            }

            // Already there when the mode starts in a running session.
            if (stadiumInstance != null && message.Level != null && appliedScene == message.Level.gameObject.scene)
                return;

            ApplyCustomStadium(message.Level);
        }

        private void Event_Everyone_OnLevelDespawned(LevelDespawned message)
        {
#if !CLIENT_BUILD
            ZoneDetector.Reset();
#endif
            RestoreOriginalArena();
        }

        private void Event_OnSceneLoaded(SceneLoaded message)
        {
            TryApplyExistingLevel("sceneLoaded");
        }

        private bool TryApplyExistingLevel(string reason)
        {
            if (stadiumPrefab == null)
                return false;

            Level selectedLevel = null;
            var activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();

            foreach (var level in UnityEngine.Object.FindObjectsByType<Level>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (level == null)
                    continue;

                var scene = level.gameObject.scene;
                if (!scene.IsValid() || !scene.isLoaded)
                    continue;

                selectedLevel = level;
                if (scene == activeScene)
                    break;
            }

            if (selectedLevel == null)
                return false;

            var selectedScene = selectedLevel.gameObject.scene;
            if (stadiumInstance != null && appliedScene == selectedScene)
                return false;

            Debug.Log($"[{Plugin.MOD_NAME}] StadiumReplacer: applying to existing level from {reason}.");
            ApplyCustomStadium(selectedLevel);
            return true;
        }

        private void ApplyCustomStadium(Level level)
        {
            Debug.Log($"[{Plugin.MOD_NAME}] Applying baseball stadium...");

            RestoreOriginalArena();

            int iceLayer    = LayerMask.NameToLayer("Ice");
            int boardsLayer = LayerMask.NameToLayer("Boards");
            int goalPostLayer = LayerMask.NameToLayer("Goal Post");
            int goalNetLayer  = LayerMask.NameToLayer("Goal Net");

            Debug.Log($"[{Plugin.MOD_NAME}] Layers - Ice:{iceLayer}, Boards:{boardsLayer}, GoalPost:{goalPostLayer}, GoalNet:{goalNetLayer}");

            UnityEngine.SceneManagement.Scene levelScene = level != null
                ? level.gameObject.scene
                : UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (!levelScene.IsValid() || !levelScene.isLoaded)
                levelScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();

            GameObject[] rootObjects = levelScene.GetRootGameObjects();
            appliedScene = levelScene;
            Debug.Log($"[{Plugin.MOD_NAME}] StadiumReplacer: targeting scene '{levelScene.name}' with {rootObjects.Length} root objects");

            string[] keepKeywords = new string[]
            {
                "Manager", "Canvas", "UI", "Camera", "Player", "Puck",
                "Network", "Event", "System", "Audio", "Sound"
            };

            string[] hideKeywords = new string[]
            {
                "Arena", "Rink", "Ice", "Boards", "Level", "Environment",
                "Ground", "Floor", "Goal", "Net", "Glass", "Barrier",
                "Scoreboard", "Crowd", "Stadium", "Bench", "Penalty",
                "Spectator", "Fans"
            };

            foreach (var root in rootObjects)
            {
                // Never hide a previously spawned stadium instance — it is about to be
                // destroyed by RestoreOriginalArena's deferred Destroy, but it is still
                // present in GetRootGameObjects. Hiding it would disable the shared
                // material renderers that the new instance also uses.
                if (root.name == $"{PrefabName}_Instance")
                    continue;

                // Players, their sticks and the ball are there already if the mode starts in a running session.
                if (root.GetComponent<Unity.Netcode.NetworkObject>() != null && root.GetComponent<Level>() == null)
                    continue;

                bool shouldKeep = false;
                foreach (var keyword in keepKeywords)
                {
                    if (root.name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        shouldKeep = true;
                        break;
                    }
                }

                if (shouldKeep)
                {
                    HideGoalComponents(root);
                    continue;
                }

                bool isArenaRelated = false;
                foreach (var keyword in hideKeywords)
                {
                    if (root.name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        isArenaRelated = true;
                        break;
                    }
                }

                if (root.GetComponentsInChildren<Renderer>(true).Length > 3)
                    isArenaRelated = true;

                if (isArenaRelated)
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] Hiding object: {root.name}");
                    arena.Add(root);
                }
            }
            HideArena();

            CaptureOriginalPhysicsMaterials(iceLayer, boardsLayer);

            stadiumInstance = UnityEngine.Object.Instantiate(stadiumPrefab);
            stadiumInstance.name = $"{PrefabName}_Instance";
            if (levelScene.IsValid() && levelScene.isLoaded)
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(stadiumInstance, levelScene);

            Debug.Log($"[{Plugin.MOD_NAME}] Stadium spawned at origin.");

            FixMaterials();
            SetupStadiumColliders(iceLayer);
            SetupWorldSpaceCanvases(iceLayer);

            DisableCollidersByLayer(iceLayer, "Ice");
            DisableCollidersByLayer(boardsLayer, "Boards");
            DisableCollidersByLayer(goalPostLayer, "Goal Post");
            DisableCollidersByLayer(goalNetLayer, "Goal Net");

            SetupZoneDetectors();
#if !SERVER_BUILD
            StadiumScoreboard.Attach(stadiumInstance);
#endif

            Debug.Log($"[{Plugin.MOD_NAME}] Stadium position: {stadiumInstance.transform.position}");
            Debug.Log($"[{Plugin.MOD_NAME}] Hidden {hiddenRenderers.Count} renderers, disabled {disabledColliders.Count} colliders.");
        }

        // Others work on the arena too, at any time: CompetitiveAdjustments takes parts over and hands them back,
        // and a mode that ends shows what it had hidden.
        private void Tick()
        {
            if (stadiumInstance == null || Time.unscaledTime < nextLook) return;
            HideArena();
        }

        private void HideArena()
        {
            nextLook = Time.unscaledTime + LOOK_EVERY;
            foreach (var root in arena)
            {
                if (root == null) continue;
                foreach (var renderer in root.GetComponentsInChildren<Renderer>(true)) Hide(renderer);
                foreach (var collider in root.GetComponentsInChildren<Collider>(true)) Disable(collider);
            }

            var drawer = GameObject.Find(OTHER_DRAWER);
            if (drawer == null) return;
            drawer.SetActive(false);
            otherDrawer = drawer;
        }

        // Not with Renderer.enabled: other mods switch that, on as well as off.
        private void Hide(Renderer renderer)
        {
            if (renderer.forceRenderingOff) return;
            renderer.forceRenderingOff = true;
            hiddenRenderers.Add(renderer);
        }

        private void Disable(Collider collider)
        {
            if (!collider.enabled) return;
            collider.enabled = false;
            disabledColliders.Add(collider);
        }

        private static bool IsSkyRenderer(Renderer renderer, GameObject go)
        {
            if (go != null && go.name.IndexOf("sky", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (renderer == null) return false;
            foreach (var mat in renderer.sharedMaterials)
            {
                if (mat != null && mat.name.IndexOf("sky", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private void SetupZoneDetectors()
        {
            if (stadiumInstance == null) return;

            // Goal Net is the layer Puck reserves for trigger interactions with the puck.
            // Putting our zones there guarantees OnTriggerEnter fires when the ball crosses.
            int goalNetLayer = LayerMask.NameToLayer("Goal Net");
            if (goalNetLayer < 0)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ZoneSetup: 'Goal Net' layer not found, falling back to Default");
                goalNetLayer = 0;
            }

            int attached = 0;

            foreach (var col in stadiumInstance.GetComponentsInChildren<Collider>(true))
            {
                string objName = col.gameObject.name;

                ZoneType? zone = null;
                if (objName.IndexOf("HomeRun", System.StringComparison.OrdinalIgnoreCase) >= 0
                    || objName.IndexOf("Homerun", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    zone = ZoneType.HomeRun;
                else if (objName.IndexOf("OOB", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    zone = ZoneType.FoulOOB;

                if (zone == null) continue;

                // Solid wall (non-trigger) on Goal Net layer — puck physically collides
                // with it and OnCollisionEnter fires on the zone's MonoBehaviour.
                col.gameObject.layer = goalNetLayer;
                col.isTrigger = false;

#if !CLIENT_BUILD
                if (col.gameObject.GetComponent<ZoneDetector>() == null)
                {
                    var det = col.gameObject.AddComponent<ZoneDetector>();
                    det.Zone = zone.Value;
                    attached++;
#else
                {
#endif
                    Debug.Log($"[{Plugin.MOD_NAME}] ZoneSetup: {zone.Value} '{objName}'");
                    Debug.Log($"[{Plugin.MOD_NAME}]   transform.position = {col.transform.position}");
                    Debug.Log($"[{Plugin.MOD_NAME}]   transform.lossyScale = {col.transform.lossyScale}");
                    Debug.Log($"[{Plugin.MOD_NAME}]   bounds.center = {col.bounds.center}, bounds.size = {col.bounds.size}");
                    if (col is MeshCollider mc && mc.sharedMesh != null)
                    {
                        Debug.Log($"[{Plugin.MOD_NAME}]   mesh '{mc.sharedMesh.name}': verts={mc.sharedMesh.vertexCount}, tris={mc.sharedMesh.triangles.Length / 3}");
                    }
                }
            }

#if !CLIENT_BUILD
            ZoneDetector.Reset();
#endif
            Debug.Log($"[{Plugin.MOD_NAME}] SetupZoneDetectors: {attached} detector(s) attached.");
        }

        /// <summary>
        /// Remaps glTF bundled shader materials to a URP-compatible shader available in the game.
        /// The bundled 'Shader Graphs/glTF-pbrMetallicRoughness' reports isSupported=True but
        /// renders as green/red garbage in Puck's URP environment. We force-replace by name.
        /// </summary>
        private void FixMaterials()
        {
            // A dedicated server has no shaders, and nothing to show.
            if (stadiumInstance == null || SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null) return;

            // Puck uses URP — Standard/Unlit are not available. Try URP shaders in priority order.
            Shader urpLit       = Shader.Find("Universal Render Pipeline/Lit");
            Shader urpSimpleLit = Shader.Find("Universal Render Pipeline/Simple Lit");
            Shader urpUnlit     = Shader.Find("Universal Render Pipeline/Unlit");
            Shader legacyDiff   = Shader.Find("Legacy Shaders/Diffuse");

            Shader replacement = urpUnlit ?? urpSimpleLit ?? urpLit ?? legacyDiff;

            Debug.Log($"[{Plugin.MOD_NAME}] FixMaterials: URP/Lit={urpLit != null}, URP/SimpleLit={urpSimpleLit != null}, URP/Unlit={urpUnlit != null}, Legacy/Diffuse={legacyDiff != null}");
            Debug.Log($"[{Plugin.MOD_NAME}] FixMaterials: using replacement shader '{(replacement != null ? replacement.name : "NONE")}'");

            if (replacement == null)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] FixMaterials: no usable replacement shader found — textures will remain broken.");
                return;
            }

            var renderers = stadiumInstance.GetComponentsInChildren<Renderer>(true);
            int remapped = 0;

            foreach (var renderer in renderers)
            {
                Material[] mats = renderer.sharedMaterials;
                bool changed = false;

                for (int i = 0; i < mats.Length; i++)
                {
                    Material mat = mats[i];
                    if (mat == null || mat.shader == null) continue;

                    string shaderName = mat.shader.name;

                    // Remap glTF / Shader Graph materials AND any that are already on the
                    // replacement shader (subsequent apply calls must re-transfer textures
                    // because the previous instance was destroyed without restoring them).
                    bool needsRemap = shaderName.IndexOf("glTF", StringComparison.OrdinalIgnoreCase) >= 0
                                   || shaderName.IndexOf("Shader Graphs", StringComparison.OrdinalIgnoreCase) >= 0
                                   || (replacement != null && shaderName == replacement.name);

                    if (needsRemap)
                    {
                        // Enumerate every texture property on the original shader to find the actual texture.
                        // We can't guess the name — glTF importers vary wildly in property naming.
                        Texture mainTex = null;
                        string foundProp = null;
                        string[] texProps = mat.GetTexturePropertyNames();
                        var texLog = new System.Text.StringBuilder();
                        foreach (string prop in texProps)
                        {
                            Texture t = mat.GetTexture(prop);
                            texLog.Append($" {prop}={(t != null ? t.name : "null")}");
                            bool isBaseColor = prop.IndexOf("baseColor", StringComparison.OrdinalIgnoreCase) >= 0
                                            || prop.IndexOf("BaseMap", StringComparison.OrdinalIgnoreCase) >= 0
                                            || prop.IndexOf("MainTex", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (t != null && (mainTex == null || isBaseColor))
                            {
                                mainTex = t;
                                foundProp = prop;
                                if (isBaseColor)
                                    break;
                            }
                        }
                        Debug.Log($"[{Plugin.MOD_NAME}] '{mat.name}' tex props:{texLog}");

                        Color color = mat.HasProperty("_baseColorFactor") ? mat.GetColor("_baseColorFactor")
                                    : mat.HasProperty("_BaseColor")       ? mat.GetColor("_BaseColor")
                                    : Color.white;

                        mat.shader = replacement;

                        if (mainTex != null)
                        {
                            if (mat.HasProperty("_BaseMap"))  mat.SetTexture("_BaseMap", mainTex);
                            if (mat.HasProperty("_MainTex"))  mat.SetTexture("_MainTex", mainTex);
                        }
                        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);

                        ConfigureImportedMaterial(mat, mainTex);

                        mats[i] = mat;
                        changed = true;
                        remapped++;

                        Debug.Log($"[{Plugin.MOD_NAME}] Remapped '{mat.name}' -> '{replacement.name}' (foundProp='{foundProp}', tex={mainTex != null})");
                    }
                }

                if (changed)
                    renderer.sharedMaterials = mats;
            }

            Debug.Log($"[{Plugin.MOD_NAME}] FixMaterials complete: {remapped} materials remapped across {renderers.Length} renderers.");

            FixSkyDome(renderers);
            LogSkyDiagnostics(renderers);
        }

        // Foolproof sky dome fix: flip triangle winding so the *inside* of the dome becomes the
        // front face, then attach the dome to the main camera so it follows the player. After
        // this, the dome renders correctly under default backface culling — no shader-property
        // gymnastics required. Also bumps the camera's far clip plane and sets clearFlags to
        // Skybox in case the dome is being clipped or overwritten by a solid-colour clear.
        private void FixSkyDome(Renderer[] renderers)
        {
            foreach (var renderer in renderers)
            {
                if (renderer == null) continue;
                if (!IsSkyRenderer(renderer, renderer.gameObject)) continue;

                var mf = renderer.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null)
                {
                    var src = mf.sharedMesh;
                    var flipped = UnityEngine.Object.Instantiate(src);
                    flipped.name = src.name + "_inverted";
                    for (int sub = 0; sub < flipped.subMeshCount; sub++)
                    {
                        int[] tris = flipped.GetTriangles(sub);
                        for (int i = 0; i + 2 < tris.Length; i += 3)
                        {
                            int swap = tris[i];
                            tris[i] = tris[i + 2];
                            tris[i + 2] = swap;
                        }
                        flipped.SetTriangles(tris, sub);
                    }
                    var norms = flipped.normals;
                    if (norms != null && norms.Length > 0)
                    {
                        for (int i = 0; i < norms.Length; i++) norms[i] = -norms[i];
                        flipped.normals = norms;
                    }
                    flipped.RecalculateBounds();
                    mf.sharedMesh = flipped;
                    Debug.Log($"[{Plugin.MOD_NAME}] [sky-diag] flipped triangle winding on '{renderer.gameObject.name}'");
                }

                foreach (var mat in renderer.sharedMaterials)
                {
                    if (mat == null) continue;
                    if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 2f); // default Back; new front = previous back
                    mat.renderQueue = -1;
                }

                // Defer parenting to Camera.main until it exists.
                SkyDriver.Follow(renderer.transform);
            }
        }

        private sealed class SkyDriver : MonoBehaviour
        {
            private static SkyDriver instance;

            private readonly Dictionary<Camera, (float Far, CameraClearFlags Clear)> changedCameras
                = new Dictionary<Camera, (float Far, CameraClearFlags Clear)>();
            private Transform sky;
            private Camera attachedCamera;

            public static void Follow(Transform skyTransform)
            {
                if (instance == null)
                {
                    var go = new GameObject("BaseballSkyDriver");
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    instance = go.AddComponent<SkyDriver>();
                }
                instance.sky = skyTransform;
                instance.attachedCamera = null;
            }

            public static void Remove()
            {
                if (instance == null) return;
                foreach (var camera in instance.changedCameras)
                {
                    if (camera.Key == null) continue;
                    camera.Key.farClipPlane = camera.Value.Far;
                    camera.Key.clearFlags = camera.Value.Clear;
                }
                BaseballMode.Discard(instance.gameObject);
                instance = null;
            }

            private void LateUpdate()
            {
                if (sky == null) return;

                var cam = Camera.main;
                if (cam == null) return;

                if (cam != attachedCamera)
                {
                    attachedCamera = cam;
                    if (!changedCameras.ContainsKey(cam)) changedCameras[cam] = (cam.farClipPlane, cam.clearFlags);
                    cam.farClipPlane = Mathf.Max(cam.farClipPlane, 5000f);
                    if (cam.clearFlags == CameraClearFlags.SolidColor)
                        cam.clearFlags = CameraClearFlags.Skybox;
                    Debug.Log($"[{Plugin.MOD_NAME}] [sky-diag] attached sky to Camera.main far={cam.farClipPlane} clear={cam.clearFlags}");
                }

                // Keep the dome centered on the camera so it never clips and the player
                // can't walk out of it. World rotation stays fixed.
                sky.position = cam.transform.position;
            }
        }

        private static readonly string[] DiagnosticObjectKeywords = { "sky", "cloud", "tree", "background" };

        private static void LogSkyDiagnostics(Renderer[] renderers)
        {
            int found = 0;
            foreach (var renderer in renderers)
            {
                if (renderer == null) continue;
                string nameLower = renderer.gameObject.name.ToLowerInvariant();
                bool relevant = false;
                foreach (var kw in DiagnosticObjectKeywords)
                    if (nameLower.Contains(kw)) { relevant = true; break; }
                if (!relevant) continue;

                found++;
                var go  = renderer.gameObject;
                var b   = renderer.bounds;
                var mat = renderer.sharedMaterial;
                float cull   = mat != null && mat.HasProperty("_Cull")   ? mat.GetFloat("_Cull")   : -1f;
                float zwrite = mat != null && mat.HasProperty("_ZWrite") ? mat.GetFloat("_ZWrite") : -1f;
                string texName = "null";
                if (mat != null)
                {
                    if (mat.HasProperty("_BaseMap") && mat.GetTexture("_BaseMap") != null)
                        texName = mat.GetTexture("_BaseMap").name;
                    else if (mat.HasProperty("_MainTex") && mat.GetTexture("_MainTex") != null)
                        texName = mat.GetTexture("_MainTex").name;
                }
                Debug.Log($"[{Plugin.MOD_NAME}] [env-diag] '{go.name}' active={go.activeInHierarchy} enabled={renderer.enabled} "
                        + $"layer={LayerMask.LayerToName(go.layer)}({go.layer}) pos={go.transform.position} "
                        + $"bounds={b.center} extents={b.extents} "
                        + $"shader='{(mat != null ? mat.shader.name : "null")}' tex={texName} "
                        + $"_Cull={cull} _ZWrite={zwrite} queue={(mat != null ? mat.renderQueue : -2)}");
            }

            var cam = Camera.main;
            if (cam != null)
                Debug.Log($"[{Plugin.MOD_NAME}] [env-diag] Camera.main clearFlags={cam.clearFlags} far={cam.farClipPlane} cullingMask=0x{cam.cullingMask:X8}");
            else
                Debug.Log($"[{Plugin.MOD_NAME}] [env-diag] Camera.main is null");

            Debug.Log($"[{Plugin.MOD_NAME}] [env-diag] env renderer count={found}");
        }

        private static void ConfigureImportedMaterial(Material mat, Texture mainTex)
        {
            if (mat == null) return;

            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0f);
            if (mat.HasProperty("_SpecularHighlights")) mat.SetFloat("_SpecularHighlights", 0f);
            if (mat.HasProperty("_EnvironmentReflections")) mat.SetFloat("_EnvironmentReflections", 0f);

            string materialName = mat.name ?? string.Empty;
            string textureName = mainTex != null ? mainTex.name ?? string.Empty : string.Empty;

            // Sky dome treatment. The exported dome has outward-facing normals, so URP/Unlit's
            // default back-face cull makes it invisible from inside. Disable culling. Keep
            // it as opaque geometry (default queue / ZWrite) — URP's Background queue (1000)
            // expects a skybox pass that URP/Unlit doesn't provide, which can hide the mesh
            // entirely.
            bool isSky = materialName.IndexOf("sky", StringComparison.OrdinalIgnoreCase) >= 0
                      || textureName.IndexOf("sky", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isSky)
            {
                if (mat.HasProperty("_Cull"))   mat.SetFloat("_Cull",   0f);
                if (mat.HasProperty("_ZWrite"))  mat.SetFloat("_ZWrite", 1f);
                mat.renderQueue = -1;
                return;
            }

            // Ads use alpha cutout with ZWrite=1 (committed state — user accepts depth artefacts).
            bool needsAlphaCutout =
                materialName.IndexOf("ads", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("ads", StringComparison.OrdinalIgnoreCase) >= 0;

            if (needsAlphaCutout)
            {
                if (mat.HasProperty("_ZWrite"))    mat.SetFloat("_ZWrite",    1f);
                if (mat.HasProperty("_AlphaClip")) mat.SetFloat("_AlphaClip", 1f);
                if (mat.HasProperty("_Cutoff"))    mat.SetFloat("_Cutoff",    0.4f);
                mat.EnableKeyword("_ALPHATEST_ON");
                mat.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.AlphaTest;
                return;
            }

            bool needsTransparency =
                materialName.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0
                || materialName.IndexOf("window", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("window", StringComparison.OrdinalIgnoreCase) >= 0
                || materialName.IndexOf("net", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("net", StringComparison.OrdinalIgnoreCase) >= 0
                || materialName.IndexOf("cloud", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("cloud", StringComparison.OrdinalIgnoreCase) >= 0
                || materialName.IndexOf("tree", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("tree", StringComparison.OrdinalIgnoreCase) >= 0
                || materialName.IndexOf("batting", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("batting", StringComparison.OrdinalIgnoreCase) >= 0;

            bool isBackground =
                materialName.IndexOf("background", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("bgview", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("bg_view", StringComparison.OrdinalIgnoreCase) >= 0;

            if (!needsTransparency)
            {
                // URP opaque pass requires ZWrite=1 — glTF alpha-blend/mask materials
                // carry _ZWrite=0 from the importer which makes them invisible in URP.
                if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 1f);
                // Background panel renders at queue 1999 so the sky dome (2000) draws on
                // top of it in regions where both overlap.
                mat.renderQueue = isBackground ? 1999 : -1;
                return;
            }

            if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f);
            if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f);
            if (mat.HasProperty("_AlphaClip")) mat.SetFloat("_AlphaClip", 0f);
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);

            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.DisableKeyword("_ALPHATEST_ON");
            mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
        }

        private void SetupWorldSpaceCanvases(int iceLayer)
        {
            if (stadiumInstance == null) return;

            var canvases = stadiumInstance.GetComponentsInChildren<Canvas>(true);
            if (canvases.Length == 0)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] SetupWorldSpaceCanvases: no Canvas components found in stadium.");
                return;
            }

            int renderLayer = iceLayer >= 0 ? iceLayer : 0;
            Camera worldCam = Camera.main;
            Shader urpUnlit = Shader.Find("Universal Render Pipeline/Unlit");

            foreach (var canvas in canvases)
            {
                canvas.renderMode = RenderMode.WorldSpace;
                if (worldCam != null)
                    canvas.worldCamera = worldCam;

                SetLayerRecursive(canvas.gameObject, renderLayer);
                canvas.gameObject.SetActive(true);

                // Replace UI/Default (transparent, no ZWrite) with URP/Unlit at Geometry queue
                // so the scoreboard depth-tests against scene geometry instead of bleeding through trees.
                if (urpUnlit != null)
                {
                    foreach (var image in canvas.GetComponentsInChildren<Image>(true))
                    {
                        Texture tex = image.sprite != null ? (Texture)image.sprite.texture : null;
                        var mat = new Material(urpUnlit);
                        if (tex != null)
                        {
                            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", tex);
                            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", tex);
                        }
                        if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 1f);
                        mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Geometry;
                        image.material = mat;
                        Debug.Log($"[{Plugin.MOD_NAME}] SetupWorldSpaceCanvases: patched '{image.gameObject.name}' tex={tex?.name ?? "none"}");
                    }
                }

                Debug.Log($"[{Plugin.MOD_NAME}] SetupWorldSpaceCanvases: '{canvas.gameObject.name}' pos={canvas.transform.position} size={canvas.GetComponent<RectTransform>()?.sizeDelta} scale={canvas.transform.localScale} layer={renderLayer}");
            }

            Debug.Log($"[{Plugin.MOD_NAME}] SetupWorldSpaceCanvases: configured {canvases.Length} canvas(es).");
        }

        private static void SetLayerRecursive(GameObject go, int layer)
        {
            go.layer = layer;
            foreach (Transform child in go.transform)
                SetLayerRecursive(child.gameObject, layer);
        }

        private void SetupStadiumColliders(int iceLayer)
        {
            if (stadiumInstance == null) return;

            int added = 0;

            // Handle MeshFilter-based renderers
            foreach (var mf in stadiumInstance.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf.sharedMesh == null) continue;
                // Always assign the layer so the PlayerCamera renders this object —
                // do this before the collider/sky checks that skip collider creation.
                mf.gameObject.layer = iceLayer;

                if (mf.GetComponent<Collider>() != null || IsPaintedOnField(mf.gameObject)) continue;
                if (IsSkyRenderer(mf.GetComponent<Renderer>(), mf.gameObject)) continue;

                var mc = mf.gameObject.AddComponent<MeshCollider>();
                mc.sharedMesh = mf.sharedMesh;
                mc.convex = false;
                mc.sharedMaterial = icePhysicsMaterial;
                added++;
            }

            // Handle SkinnedMeshRenderer — glTF importers sometimes produce these instead of MeshFilter+MeshRenderer
            foreach (var smr in stadiumInstance.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr.sharedMesh == null) continue;
                smr.gameObject.layer = iceLayer;

                if (smr.GetComponent<Collider>() != null || IsPaintedOnField(smr.gameObject)) continue;
                if (IsSkyRenderer(smr, smr.gameObject)) continue;

                var mc = smr.gameObject.AddComponent<MeshCollider>();
                mc.sharedMesh = smr.sharedMesh;
                mc.convex = false;
                mc.sharedMaterial = icePhysicsMaterial;
                added++;
            }

            Debug.Log($"[{Plugin.MOD_NAME}] Added {added} MeshColliders on Ice layer.");
        }

        // Shadows, chalk lines and the on-deck circles are sheets a few centimetres above the ground.
        // With colliders their edges would stop a rolling ball dead.
        private static bool IsPaintedOnField(GameObject go)
        {
            foreach (string part in new[] { "shadows", "baseline", "battingcircles" })
                if (go.name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private void CaptureOriginalPhysicsMaterials(int iceLayer, int boardsLayer)
        {
            Collider[] allColliders = UnityEngine.Object.FindObjectsByType<Collider>(FindObjectsInactive.Include, FindObjectsSortMode.None);

            foreach (var collider in allColliders)
            {
                if (collider.sharedMaterial == null) continue;
                if (stadiumInstance != null && collider.transform.IsChildOf(stadiumInstance.transform)) continue;

                if (collider.gameObject.layer == iceLayer && icePhysicsMaterial == null)
                {
                    icePhysicsMaterial = collider.sharedMaterial;
                    Debug.Log($"[{Plugin.MOD_NAME}] Captured Ice PhysicsMaterial: {icePhysicsMaterial.name}");
                }
                else if (collider.gameObject.layer == boardsLayer && boardsPhysicsMaterial == null)
                {
                    boardsPhysicsMaterial = collider.sharedMaterial;
                    Debug.Log($"[{Plugin.MOD_NAME}] Captured Boards PhysicsMaterial: {boardsPhysicsMaterial.name}");
                }

                if (icePhysicsMaterial != null && boardsPhysicsMaterial != null) break;
            }

            if (icePhysicsMaterial == null)
                Debug.LogWarning($"[{Plugin.MOD_NAME}] Could not capture Ice PhysicsMaterial!");
            if (boardsPhysicsMaterial == null)
                Debug.LogWarning($"[{Plugin.MOD_NAME}] Could not capture Boards PhysicsMaterial!");
        }

        private void DisableCollidersByLayer(int layer, string layerName)
        {
            if (layer < 0)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] Layer '{layerName}' not found, skipping.");
                return;
            }

            Collider[] allColliders = UnityEngine.Object.FindObjectsByType<Collider>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            int count = 0;

            foreach (var collider in allColliders)
            {
                if (collider.gameObject.layer == layer && collider.enabled)
                {
                    if (stadiumInstance != null && collider.transform.IsChildOf(stadiumInstance.transform))
                        continue;

                    Disable(collider);
                    count++;
                }
            }

            Debug.Log($"[{Plugin.MOD_NAME}] Disabled {count} colliders on layer '{layerName}'");
        }

        private void HideGoalComponents(GameObject root)
        {
            Transform[] allChildren = root.GetComponentsInChildren<Transform>(true);
            foreach (var child in allChildren)
            {
                string name = child.gameObject.name.ToLower();
                if (name.Contains("goal") || name.Contains("net") ||
                    name.Contains("crease") || name.Contains("post"))
                {
                    foreach (var renderer in child.GetComponents<Renderer>()) Hide(renderer);
                    foreach (var collider in child.GetComponents<Collider>()) Disable(collider);
                }
            }
        }

        private void RestoreOriginalArena()
        {
            if (stadiumInstance != null)
            {
                UnityEngine.Object.Destroy(stadiumInstance);
                stadiumInstance = null;
            }

            appliedScene = default;

            arena.Clear();

            foreach (var renderer in hiddenRenderers)
                if (renderer != null) renderer.forceRenderingOff = false;
            hiddenRenderers.Clear();

            if (otherDrawer != null) otherDrawer.SetActive(true);
            otherDrawer = null;

            foreach (var collider in disabledColliders)
                if (collider != null) collider.enabled = true;
            disabledColliders.Clear();

            icePhysicsMaterial = null;
            boardsPhysicsMaterial = null;

            Debug.Log($"[{Plugin.MOD_NAME}] Original arena restored.");
        }

        private void TryLoadBundleAndPrefab()
        {
            string bundlePath = Path.Combine(modDir ?? "", BundleFileName);
            Debug.Log($"[{Plugin.MOD_NAME}] Looking for bundle at: {bundlePath}");

            if (!File.Exists(bundlePath))
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] AssetBundle not found: {bundlePath}");
                return;
            }

            try
            {
                bundle = AssetBundle.LoadFromFile(bundlePath);
                if (bundle == null)
                {
                    Debug.LogError($"[{Plugin.MOD_NAME}] Failed to load AssetBundle: {bundlePath}");
                    return;
                }

                string[] assetNames = bundle.GetAllAssetNames();
                Debug.Log($"[{Plugin.MOD_NAME}] Bundle contains {assetNames.Length} assets:");
                foreach (var name in assetNames)
                    Debug.Log($"[{Plugin.MOD_NAME}]   - {name}");

                stadiumPrefab = bundle.LoadAsset<GameObject>(PrefabName);

                if (stadiumPrefab == null && assetNames.Length > 0)
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] Prefab '{PrefabName}' not found, trying first asset...");
                    stadiumPrefab = bundle.LoadAsset<GameObject>(assetNames[0]);
                }

                if (stadiumPrefab == null)
                    Debug.LogError($"[{Plugin.MOD_NAME}] No prefab found in bundle.");
                else
                    Debug.Log($"[{Plugin.MOD_NAME}] Loaded stadium prefab: {stadiumPrefab.name}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] Exception loading bundle: {ex.Message}");
                bundle = null;
                stadiumPrefab = null;
            }
        }

        internal static string GetModDirectory()
        {
            try
            {
                string asmPath = Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrWhiteSpace(asmPath))
                    return Path.GetDirectoryName(asmPath);
            }
            catch { }

            return Path.Combine(Path.GetFullPath("."), "Plugins", Plugin.MOD_NAME);
        }
    }
}

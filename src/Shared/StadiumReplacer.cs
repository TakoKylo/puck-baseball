using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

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

        private readonly List<RendererRecord> hiddenRenderers = new List<RendererRecord>();
        private readonly List<ColliderRecord> disabledColliders = new List<ColliderRecord>();
        private readonly List<GameObjectRecord> disabledObjects = new List<GameObjectRecord>();

        private PhysicsMaterial icePhysicsMaterial;
        private PhysicsMaterial boardsPhysicsMaterial;

        public void Enable()
        {
            modDir = GetModDirectory();
            TryLoadBundleAndPrefab();

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnLevelSpawned",
                Event_OnLevelSpawned
            );

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnLevelDestroyed",
                Event_OnLevelDestroyed
            );

            Debug.Log($"[{Plugin.MOD_NAME}] StadiumReplacer enabled. Bundle loaded: {bundle != null}");
        }

        public void Disable()
        {
            if (MonoBehaviourSingleton<EventManager>.Instance != null)
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnLevelSpawned",
                    Event_OnLevelSpawned
                );

                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnLevelDestroyed",
                    Event_OnLevelDestroyed
                );
            }

            RestoreOriginalArena();

            try { bundle?.Unload(false); } catch { }

            bundle = null;
            stadiumPrefab = null;

            Debug.Log($"[{Plugin.MOD_NAME}] StadiumReplacer disabled.");
        }

        private void Event_OnLevelSpawned(Dictionary<string, object> message)
        {
            if (stadiumPrefab == null)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] Stadium prefab not loaded, skipping replacement.");
                return;
            }

            ApplyCustomStadium();
        }

        private void Event_OnLevelDestroyed(Dictionary<string, object> message)
        {
            ZoneDetector.Reset();
            RestoreOriginalArena();
        }

        private void ApplyCustomStadium()
        {
            Debug.Log($"[{Plugin.MOD_NAME}] Applying baseball stadium...");

            int iceLayer    = LayerMask.NameToLayer("Ice");
            int boardsLayer = LayerMask.NameToLayer("Boards");
            int goalPostLayer = LayerMask.NameToLayer("Goal Post");
            int goalNetLayer  = LayerMask.NameToLayer("Goal Net");

            Debug.Log($"[{Plugin.MOD_NAME}] Layers - Ice:{iceLayer}, Boards:{boardsLayer}, GoalPost:{goalPostLayer}, GoalNet:{goalNetLayer}");

            GameObject[] rootObjects = UnityEngine.SceneManagement.SceneManager
                .GetActiveScene().GetRootGameObjects();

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

                var renderers = root.GetComponentsInChildren<Renderer>(true);
                if (renderers.Length > 3)
                    isArenaRelated = true;

                if (isArenaRelated)
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] Hiding object: {root.name}");

                    foreach (var renderer in renderers)
                    {
                        if (renderer.enabled)
                        {
                            hiddenRenderers.Add(new RendererRecord { Renderer = renderer, WasEnabled = true });
                            renderer.enabled = false;
                        }
                    }

                    var colliders = root.GetComponentsInChildren<Collider>(true);
                    foreach (var collider in colliders)
                    {
                        if (collider.enabled)
                        {
                            disabledColliders.Add(new ColliderRecord { Collider = collider, WasEnabled = true });
                            collider.enabled = false;
                        }
                    }
                }
            }

            CaptureOriginalPhysicsMaterials(iceLayer, boardsLayer);

            stadiumInstance = UnityEngine.Object.Instantiate(stadiumPrefab);
            stadiumInstance.name = $"{PrefabName}_Instance";

            Debug.Log($"[{Plugin.MOD_NAME}] Stadium spawned at origin.");

            FixMaterials();
            SetupStadiumColliders(iceLayer);

            DisableCollidersByLayer(iceLayer, "Ice");
            DisableCollidersByLayer(boardsLayer, "Boards");
            DisableCollidersByLayer(goalPostLayer, "Goal Post");
            DisableCollidersByLayer(goalNetLayer, "Goal Net");

            SetupZoneDetectors();

            Debug.Log($"[{Plugin.MOD_NAME}] Stadium position: {stadiumInstance.transform.position}");
            Debug.Log($"[{Plugin.MOD_NAME}] Hidden {hiddenRenderers.Count} renderers, disabled {disabledColliders.Count} colliders.");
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

                if (col.gameObject.GetComponent<ZoneDetector>() == null)
                {
                    var det = col.gameObject.AddComponent<ZoneDetector>();
                    det.Zone = zone.Value;
                    attached++;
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

            ZoneDetector.Reset();
            Debug.Log($"[{Plugin.MOD_NAME}] SetupZoneDetectors: {attached} detector(s) attached.");
        }

        /// <summary>
        /// Remaps glTF bundled shader materials to a URP-compatible shader available in the game.
        /// The bundled 'Shader Graphs/glTF-pbrMetallicRoughness' reports isSupported=True but
        /// renders as green/red garbage in Puck's URP environment. We force-replace by name.
        /// </summary>
        private void FixMaterials()
        {
            if (stadiumInstance == null) return;

            // Puck uses URP — Standard/Unlit are not available. Try URP shaders in priority order.
            Shader urpLit       = Shader.Find("Universal Render Pipeline/Lit");
            Shader urpSimpleLit = Shader.Find("Universal Render Pipeline/Simple Lit");
            Shader urpUnlit     = Shader.Find("Universal Render Pipeline/Unlit");
            Shader legacyDiff   = Shader.Find("Legacy Shaders/Diffuse");

            Shader replacement = urpLit ?? urpSimpleLit ?? urpUnlit ?? legacyDiff;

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

                    // Force-replace the glTF bundled shader regardless of isSupported.
                    // Also catch any other Shader Graph variants that may not render correctly.
                    bool needsRemap = shaderName.IndexOf("glTF", StringComparison.OrdinalIgnoreCase) >= 0
                                   || shaderName.IndexOf("Shader Graphs", StringComparison.OrdinalIgnoreCase) >= 0;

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
                            if (t != null && mainTex == null)
                            {
                                mainTex = t;
                                foundProp = prop;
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
        }

        private void SetupStadiumColliders(int iceLayer)
        {
            if (stadiumInstance == null) return;

            int added = 0;

            // Handle MeshFilter-based renderers
            foreach (var mf in stadiumInstance.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf.sharedMesh == null) continue;
                if (mf.GetComponent<Collider>() != null) continue;

                var mc = mf.gameObject.AddComponent<MeshCollider>();
                mc.sharedMesh = mf.sharedMesh;
                mc.convex = false;
                mc.sharedMaterial = icePhysicsMaterial;
                mf.gameObject.layer = iceLayer;
                added++;
            }

            // Handle SkinnedMeshRenderer — glTF importers sometimes produce these instead of MeshFilter+MeshRenderer
            foreach (var smr in stadiumInstance.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr.sharedMesh == null) continue;
                if (smr.GetComponent<Collider>() != null) continue;

                var mc = smr.gameObject.AddComponent<MeshCollider>();
                mc.sharedMesh = smr.sharedMesh;
                mc.convex = false;
                mc.sharedMaterial = icePhysicsMaterial;
                smr.gameObject.layer = iceLayer;
                added++;
            }

            Debug.Log($"[{Plugin.MOD_NAME}] Added {added} MeshColliders on Ice layer.");
        }

        private void CaptureOriginalPhysicsMaterials(int iceLayer, int boardsLayer)
        {
            Collider[] allColliders = UnityEngine.Object.FindObjectsOfType<Collider>(true);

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

            Collider[] allColliders = UnityEngine.Object.FindObjectsOfType<Collider>(true);
            int count = 0;

            foreach (var collider in allColliders)
            {
                if (collider.gameObject.layer == layer && collider.enabled)
                {
                    if (stadiumInstance != null && collider.transform.IsChildOf(stadiumInstance.transform))
                        continue;

                    disabledColliders.Add(new ColliderRecord { Collider = collider, WasEnabled = true });
                    collider.enabled = false;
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
                    foreach (var renderer in child.GetComponents<Renderer>())
                    {
                        if (renderer.enabled)
                        {
                            hiddenRenderers.Add(new RendererRecord { Renderer = renderer, WasEnabled = true });
                            renderer.enabled = false;
                        }
                    }

                    foreach (var collider in child.GetComponents<Collider>())
                    {
                        if (collider.enabled)
                        {
                            disabledColliders.Add(new ColliderRecord { Collider = collider, WasEnabled = true });
                            collider.enabled = false;
                        }
                    }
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

            foreach (var record in hiddenRenderers)
            {
                if (record.Renderer != null)
                    record.Renderer.enabled = record.WasEnabled;
            }
            hiddenRenderers.Clear();

            foreach (var record in disabledColliders)
            {
                if (record.Collider != null)
                    record.Collider.enabled = record.WasEnabled;
            }
            disabledColliders.Clear();

            foreach (var record in disabledObjects)
            {
                if (record.GameObject != null)
                    record.GameObject.SetActive(record.WasActive);
            }
            disabledObjects.Clear();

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

        private sealed class RendererRecord
        {
            public Renderer Renderer;
            public bool WasEnabled;
        }

        private sealed class ColliderRecord
        {
            public Collider Collider;
            public bool WasEnabled;
        }

        private sealed class GameObjectRecord
        {
            public GameObject GameObject;
            public bool WasActive;
        }
    }
}

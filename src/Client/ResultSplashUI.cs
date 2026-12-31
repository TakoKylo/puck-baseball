#if !SERVER_BUILD
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace PuckBaseball
{
    public class ResultSplashUI : MonoBehaviour
    {
        private const string BundleFileName = "puckbaseball_ui.bundle";
        private const float IntroSeconds = 0.12f;
        private const float SettleSeconds = 0.12f;
        private const float HoldSeconds = 0.75f;
        private const float OutroSeconds = 0.25f;

        // Two results came without a picture, so they are files of their own.
        private static readonly (BaseballResultSplashType type, string file)[] Files =
        {
            (BaseballResultSplashType.HomeRun, "homerun.png"),
            (BaseballResultSplashType.Walk, "walk.png"),
        };

        private static readonly bool EnableSplashRendering = true;

        private static ResultSplashUI instance;

        private readonly Dictionary<BaseballResultSplashType, Sprite> sprites =
            new Dictionary<BaseballResultSplashType, Sprite>();

        private readonly List<Texture2D> loaded = new List<Texture2D>();
        private AssetBundle bundle;
        private CanvasGroup canvasGroup;
        private RectTransform imageRect;
        private Image image;
        private Coroutine playCoroutine;
        private bool loggedRenderingDisabled;

        // Tiny queue so two splashes that fire back-to-back (e.g. STRIKE then
        // OUT on a strikeout) both render instead of the second canceling the
        // first mid-animation.
        private const int QueueCap = 2;
        // Use a List as a tiny FIFO (Queue<T> ambiguates between System and
        // mscorlib in the Unity reference set we're built against).
        private readonly System.Collections.Generic.List<BaseballResultSplashType> pending =
            new System.Collections.Generic.List<BaseballResultSplashType>();
        private float nextHandlerRetry;

        public static void Initialize()
        {
            // A server without a screen can wait forever for the pictures of a file it gives back too soon, which was the
            // end of it when baseball stopped right after it had started.
            if (instance != null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;

            var go = new GameObject("BaseballResultSplashUI");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<ResultSplashUI>();
            instance.InitializeInternal();
        }

        public static void Shutdown()
        {
            if (instance == null) return;

            BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        public static void Show(BaseballResultSplashType type)
        {
            if (instance == null)
                Initialize();

            instance?.Play(type);
        }

        public static Sprite PictureOf(BaseballResultSplashType type) =>
            instance != null && instance.TryGetSprite(type, out Sprite sprite) ? sprite : null;

        private void InitializeInternal()
        {
            LoadSprites();
            LoadFiles();
            BuildCanvas();
        }

        // Periodically retry handler registration in case NetworkManager wasn't
        // ready when Event_Everyone_OnLevelSpawned first fired. Without this,
        // a missed registration silently swallows every later splash broadcast.
        private void Update()
        {
            if (BaseballResultSplash.IsHandlerRegistered) return;
            if (Time.unscaledTime < nextHandlerRetry) return;
            nextHandlerRetry = Time.unscaledTime + 1f;
            BaseballResultSplash.EnsureHandlerRegistered();
        }

        private void OnDestroy()
        {
            if (playCoroutine != null)
            {
                StopCoroutine(playCoroutine);
                playCoroutine = null;
            }

            if (bundle != null)
            {
                try { bundle.Unload(true); } catch { } // with its pictures, or they pile up with every switch to baseball
                bundle = null;
            }
            foreach (Texture2D texture in loaded) Destroy(texture);
        }

        private void LoadFiles()
        {
            foreach (var (type, file) in Files)
            {
                Texture2D texture = Hud.Load(file);
                if (texture == null) continue;
                loaded.Add(texture);
                sprites[type] = Sprite.Create(texture, new Rect(0f, 0f, texture.width, texture.height), new Vector2(0.5f, 0.5f));
            }
        }

        private void LoadSprites()
        {
            string bundlePath = Path.Combine(StadiumReplacer.GetModDirectory(), BundleFileName);
            if (!File.Exists(bundlePath))
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ResultSplashUI: bundle not found at {bundlePath}");
                return;
            }

            try
            {
                bundle = AssetBundle.LoadFromFile(bundlePath);
                if (bundle == null)
                {
                    Debug.LogError($"[{Plugin.MOD_NAME}] ResultSplashUI: failed to load {bundlePath}");
                    return;
                }

                string[] assetNames = bundle.GetAllAssetNames();
                Debug.Log($"[{Plugin.MOD_NAME}] ResultSplashUI: bundle has {assetNames.Length} assets");
                foreach (string assetName in assetNames)
                    Debug.Log($"[{Plugin.MOD_NAME}] ResultSplashUI asset: {assetName}");

                foreach (Sprite sprite in bundle.LoadAllAssets<Sprite>())
                    AddSprite(sprite?.name, sprite);

                foreach (Texture2D texture in bundle.LoadAllAssets<Texture2D>())
                {
                    if (texture == null || sprites.ContainsValueName(texture.name)) continue;

                    var sprite = Sprite.Create(
                        texture,
                        new Rect(0f, 0f, texture.width, texture.height),
                        new Vector2(0.5f, 0.5f),
                        100f);
                    sprite.name = texture.name;
                    AddSprite(texture.name, sprite);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] ResultSplashUI: load error {ex}");
            }
        }

        private void AddSprite(string rawName, Sprite sprite)
        {
            if (string.IsNullOrWhiteSpace(rawName) || sprite == null) return;

            string key = Normalize(rawName);
            if (key == "mercy") return;

            TryMapSprite(key, BaseballResultSplashType.Ball, sprite, "ball");
            TryMapSprite(key, BaseballResultSplashType.Strike, sprite, "strike");
            TryMapSprite(key, BaseballResultSplashType.Foul, sprite, "foul");
            TryMapSprite(key, BaseballResultSplashType.Out, sprite, "out");
            TryMapSprite(key, BaseballResultSplashType.Strikeout, sprite, "strikeout", "struckout");
            TryMapSprite(key, BaseballResultSplashType.Single, sprite, "single");
            TryMapSprite(key, BaseballResultSplashType.Double, sprite, "double");
            TryMapSprite(key, BaseballResultSplashType.Triple, sprite, "triple");
            TryMapSprite(key, BaseballResultSplashType.HomeRun, sprite, "homerun", "home run", "hr");
            TryMapSprite(key, BaseballResultSplashType.ChangeSides, sprite, "change", "changesides", "changeside");
            TryMapSprite(key, BaseballResultSplashType.Walk, sprite, "walk");
        }

        private void TryMapSprite(
            string normalizedName,
            BaseballResultSplashType type,
            Sprite sprite,
            params string[] aliases)
        {
            if (sprites.ContainsKey(type)) return;

            foreach (string alias in aliases)
            {
                if (normalizedName == Normalize(alias))
                {
                    sprites[type] = sprite;
                    Debug.Log($"[{Plugin.MOD_NAME}] ResultSplashUI: mapped {sprite.name} -> {type}");
                    return;
                }
            }
        }

        private static string Normalize(string value)
        {
            return value
                .ToLowerInvariant()
                .Replace(" ", "")
                .Replace("_", "")
                .Replace("-", "")
                .Replace(".png", "");
        }

        private void BuildCanvas()
        {
            HudLayer layer = HudLayer.Create(transform, "Calls", HudLayer.Calls);
            var imageGo = new GameObject("ResultImage");
            imageGo.transform.SetParent(layer.transform, false);
            image = imageGo.AddComponent<Image>();
            image.preserveAspect = true;
            image.raycastTarget = false;

            canvasGroup = imageGo.AddComponent<CanvasGroup>();
            canvasGroup.alpha = 0f;
            canvasGroup.blocksRaycasts = false;
            canvasGroup.interactable = false;

            imageRect = imageGo.GetComponent<RectTransform>();
            // Anchor at horizontal center, lower-quarter of screen (midpoint between
            // vertical centre and bottom). anchoredPosition y deltas in PlayAnimation
            // are interpreted relative to this anchor.
            imageRect.anchorMin = new Vector2(0.5f, 0.25f);
            imageRect.anchorMax = new Vector2(0.5f, 0.25f);
            imageRect.pivot = new Vector2(0.5f, 0.5f);
            imageRect.anchoredPosition = new Vector2(0f, 0f);
            imageRect.sizeDelta = new Vector2(410f, 115f);
            imageRect.localScale = Vector3.one;
        }

        private void Play(BaseballResultSplashType type)
        {
            if (!EnableSplashRendering)
            {
                if (!loggedRenderingDisabled)
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] ResultSplashUI: rendering disabled while splash bundle artifacts are investigated");
                    loggedRenderingDisabled = true;
                }
                return;
            }

            if (type == BaseballResultSplashType.ChangeSides)
            {
                return; // comes with the teams changing sides (SceneView)
            }

            if (!TryGetSprite(type, out _))
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ResultSplashUI: no sprite for {type}");
                return;
            }

            // Queue rather than cancel the currently-playing splash. A second
            // splash arriving mid-animation used to StopCoroutine the first
            // before its fade-in/out tween completed, which sometimes left the
            // canvas at alpha 0 if the second sprite lookup failed afterwards.
            if (playCoroutine != null)
            {
                if (pending.Count < QueueCap) pending.Add(type);
                return;
            }

            playCoroutine = StartCoroutine(PlayAnimation(type));
        }

        private void ApplySprite(BaseballResultSplashType type)
        {
            if (!TryGetSprite(type, out Sprite sprite)) return;
            image.sprite = sprite;
            image.SetNativeSize();
            FitToMaxSize(imageRect, type == BaseballResultSplashType.HomeRun ? 640f : 430f, 125f);
        }

        private bool TryGetSprite(BaseballResultSplashType type, out Sprite sprite)
        {
            if (sprites.TryGetValue(type, out sprite)) return true;

            if (type == BaseballResultSplashType.Walk && sprites.TryGetValue(BaseballResultSplashType.Ball, out sprite))
                return true;

            return false;
        }

        private static void FitToMaxSize(RectTransform rect, float maxWidth, float maxHeight)
        {
            Vector2 size = rect.sizeDelta;
            if (size.x <= 0f || size.y <= 0f)
            {
                rect.sizeDelta = new Vector2(maxWidth, maxHeight);
                return;
            }

            float scale = Mathf.Min(maxWidth / size.x, maxHeight / size.y);
            rect.sizeDelta = size * scale;
        }

        private IEnumerator PlayAnimation(BaseballResultSplashType type)
        {
            ApplySprite(type);

            // Animation y values are offsets from the anchor (lower quarter of screen).
            // The splash rises slightly during intro and outro; the settled rest position
            // sits right at the anchor (y=0).
            yield return Animate(0.75f, 1.15f, -40f, 0f, 0f, 1f, IntroSeconds);
            yield return Animate(1.15f, 1.0f, 0f, 0f, 1f, 1f, SettleSeconds);
            yield return WaitUnscaled(HoldSeconds);
            yield return Animate(1.0f, 0.95f, 0f, 30f, 1f, 0f, OutroSeconds);

            canvasGroup.alpha = 0f;

            // Drain the queue so the next splash plays immediately instead of
            // requiring another network broadcast to wake us up.
            if (pending.Count > 0)
            {
                BaseballResultSplashType next = pending[0];
                pending.RemoveAt(0);
                playCoroutine = StartCoroutine(PlayAnimation(next));
            }
            else
            {
                playCoroutine = null;
            }
        }

        private IEnumerator Animate(
            float scaleFrom,
            float scaleTo,
            float yFrom,
            float yTo,
            float alphaFrom,
            float alphaTo,
            float seconds)
        {
            float elapsed = 0f;
            while (elapsed < seconds)
            {
                elapsed += Time.unscaledDeltaTime;
                float t = Mathf.Clamp01(elapsed / seconds);
                t = t * t * (3f - 2f * t);

                float scale = Mathf.Lerp(scaleFrom, scaleTo, t);
                imageRect.localScale = new Vector3(scale, scale, 1f);
                imageRect.anchoredPosition = new Vector2(0f, Mathf.Lerp(yFrom, yTo, t));
                canvasGroup.alpha = Mathf.Lerp(alphaFrom, alphaTo, t);
                yield return null;
            }
        }

        private static IEnumerator WaitUnscaled(float seconds)
        {
            float elapsed = 0f;
            while (elapsed < seconds)
            {
                elapsed += Time.unscaledDeltaTime;
                yield return null;
            }
        }
    }

    internal static class SpriteDictionaryExtensions
    {
        public static bool ContainsValueName(this Dictionary<BaseballResultSplashType, Sprite> sprites, string name)
        {
            foreach (Sprite sprite in sprites.Values)
            {
                if (sprite != null && sprite.name == name)
                    return true;
            }

            return false;
        }
    }
}
#endif

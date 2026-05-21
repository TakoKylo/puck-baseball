#if !SERVER_BUILD
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace PuckBaseball
{
    public class ScoreCountUI : MonoBehaviour
    {
        private const string AssetPath = "assets/puckbaseballui/score_count_ui.png";

        public static bool Enabled = false; // TEMP: disabled for testing

        private static ScoreCountUI instance;

        private GameObject canvasGo;
        private bool subscribed;

        public static void Initialize()
        {
            if (instance != null) return;
            var go = new GameObject("BaseballScoreCountUI");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<ScoreCountUI>();

            EventManager.AddEventListener("Event_Everyone_OnLevelSpawned",  instance.OnLevelSpawned);
            EventManager.AddEventListener("Event_Everyone_OnLevelDespawned", instance.OnLevelDespawned);
        }

        public static void Shutdown()
        {
            if (instance == null) return;

            try
            {
                EventManager.RemoveEventListener("Event_Everyone_OnLevelSpawned",  instance.OnLevelSpawned);
                EventManager.RemoveEventListener("Event_Everyone_OnLevelDespawned", instance.OnLevelDespawned);
            }
            catch { }

            Destroy(instance.gameObject);
            instance = null;
        }

        private void OnLevelSpawned(Dictionary<string, object> _)
        {
            if (canvasGo != null) return;
            BuildCanvas();
        }

        private void OnLevelDespawned(Dictionary<string, object> _)
        {
            if (canvasGo == null) return;
            Destroy(canvasGo);
            canvasGo = null;
        }

        private void OnDestroy()
        {
            Unsubscribe();
        }

        private void BuildCanvas()
        {
            if (!Enabled) return;

            Sprite bg = LoadSprite();
            if (bg == null)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ScoreCountUI: sprite not found at '{AssetPath}'");
                return;
            }

            canvasGo = new GameObject("ScoreCountCanvas");
            canvasGo.transform.SetParent(transform, false);

            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode  = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 4500;
            // No CanvasScaler — all positioning uses anchor percentages so it's resolution-independent.
            canvasGo.AddComponent<GraphicRaycaster>();

            var imgGo = new GameObject("ScoreBackground");
            imgGo.transform.SetParent(canvasGo.transform, false);

            var image = imgGo.AddComponent<Image>();
            image.sprite        = bg;
            image.preserveAspect = false;   // stretch to fill anchor rect
            image.raycastTarget = false;

            // Stretch full width. Height anchors derived from asset aspect ratio on 16:9:
            // (153/2048) * (16/9) ≈ 0.133 of screen height, centred at 77%.
            var rect = imgGo.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 0.70f);
            rect.anchorMax = new Vector2(1f, 0.84f);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            Subscribe();
            Debug.Log($"[{Plugin.MOD_NAME}] ScoreCountUI: canvas built");
        }

        private static Sprite LoadSprite()
        {
            foreach (var b in AssetBundle.GetAllLoadedAssetBundles())
            {
                try
                {
                    var s = b.LoadAsset<Sprite>(AssetPath);
                    if (s != null) return s;

                    var t = b.LoadAsset<Texture2D>(AssetPath);
                    if (t != null)
                        return Sprite.Create(t, new Rect(0, 0, t.width, t.height), new Vector2(0.5f, 0.5f));
                }
                catch { }
            }
            return null;
        }

        private void Subscribe()
        {
            if (subscribed) return;
            subscribed = true;
        }

        private void Unsubscribe()
        {
            subscribed = false;
        }
    }
}
#endif

#if !SERVER_BUILD
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.UI;

namespace PuckBaseball
{
    // Shows a countdown in the lower-right while a human pitcher is in PrePitch.
    // Server broadcasts MSG_PITCH_CLOCK at ~4 Hz with remaining seconds; client
    // ticks the displayed number down between broadcasts for a smooth feel.
    public class PitchClockUI : MonoBehaviour
    {
        private static PitchClockUI instance;

        private GameObject canvasGo;
        private CanvasGroup canvasGroup;
        private Text label;
        private bool handlerRegistered;
        private float displayedSeconds;
        private float lastTickTime;
        private bool visible;

        public static void Initialize()
        {
            if (instance != null) return;
            var go = new GameObject("BaseballPitchClockUI");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<PitchClockUI>();

            EventManager.AddEventListener("Event_Everyone_OnLevelSpawned", instance.OnLevelSpawned);
            EventManager.AddEventListener("Event_Everyone_OnLevelDespawned", instance.OnLevelDespawned);
        }

        public static void Shutdown()
        {
            if (instance == null) return;

            try
            {
                EventManager.RemoveEventListener("Event_Everyone_OnLevelSpawned", instance.OnLevelSpawned);
                EventManager.RemoveEventListener("Event_Everyone_OnLevelDespawned", instance.OnLevelDespawned);
            }
            catch { }

            instance.UnregisterHandler();
            Destroy(instance.gameObject);
            instance = null;
        }

        private void OnLevelSpawned(Dictionary<string, object> _)
        {
            if (canvasGo == null) BuildCanvas();
            RegisterHandler();
        }

        private void OnLevelDespawned(Dictionary<string, object> _)
        {
            UnregisterHandler();
            visible = false;
            if (canvasGroup != null) canvasGroup.alpha = 0f;
        }

        private void OnDestroy()
        {
            UnregisterHandler();
        }

        private void BuildCanvas()
        {
            canvasGo = new GameObject("PitchClockCanvas");
            canvasGo.transform.SetParent(transform, false);

            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 4700;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            canvasGo.AddComponent<GraphicRaycaster>();

            var labelGo = new GameObject("PitchClockLabel");
            labelGo.transform.SetParent(canvasGo.transform, false);

            label = labelGo.AddComponent<Text>();
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            label.fontSize = 64;
            label.fontStyle = FontStyle.Bold;
            label.alignment = TextAnchor.MiddleCenter;
            label.color = Color.white;
            label.raycastTarget = false;
            label.text = "";

            var outline = labelGo.AddComponent<Outline>();
            outline.effectColor = Color.black;
            outline.effectDistance = new Vector2(2f, -2f);

            var rect = label.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(1f, 0f);
            rect.anchorMax = new Vector2(1f, 0f);
            rect.pivot = new Vector2(1f, 0f);
            rect.anchoredPosition = new Vector2(-40f, 40f);
            rect.sizeDelta = new Vector2(220f, 100f);

            canvasGroup = labelGo.AddComponent<CanvasGroup>();
            canvasGroup.alpha = 0f;
            canvasGroup.blocksRaycasts = false;
            canvasGroup.interactable = false;
        }

        private void RegisterHandler()
        {
            if (handlerRegistered) return;
            var messaging = NetworkManager.Singleton?.CustomMessagingManager;
            if (messaging == null) return;

            messaging.RegisterNamedMessageHandler(BotAIManager.PitchClockMessageName, OnPitchClockReceived);
            handlerRegistered = true;
        }

        private void UnregisterHandler()
        {
            if (!handlerRegistered) return;
            try
            {
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(BotAIManager.PitchClockMessageName);
            }
            catch { }
            handlerRegistered = false;
        }

        private void OnPitchClockReceived(ulong _, FastBufferReader reader)
        {
            reader.ReadByte(out byte visibleByte);
            reader.ReadByte(out byte remaining);

            visible = visibleByte != 0;
            if (!visible)
            {
                displayedSeconds = 0f;
                return;
            }

            displayedSeconds = remaining;
            lastTickTime = Time.unscaledTime;
        }

        private void Update()
        {
            if (canvasGroup == null) return;
            float target = visible ? 1f : 0f;
            canvasGroup.alpha = Mathf.MoveTowards(canvasGroup.alpha, target, Time.unscaledDeltaTime * 6f);

            if (!visible || label == null) return;

            // Smoothly count down between server broadcasts so the UI doesn't tick
            // in coarse 0.25 s steps. Clamp to 0 so we never show negative time.
            float local = Mathf.Max(0f, displayedSeconds - (Time.unscaledTime - lastTickTime));
            int display = Mathf.CeilToInt(local);
            label.text = display.ToString();
            label.color = display <= 5 ? new Color(1f, 0.45f, 0.25f) : Color.white;
        }
    }
}
#endif

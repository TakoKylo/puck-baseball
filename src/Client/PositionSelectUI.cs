#if !SERVER_BUILD
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    public class PositionSelectUI : MonoBehaviour
    {
        private static PositionSelectUI instance;

        private static bool showUI = false;
        private static bool positionChangeLocked = false;
        public static bool IsLocked => positionChangeLocked;
        private static Coroutine lockCoroutine = null;

        // Saved cursor state so we can restore it when the menu closes
        private static CursorLockMode savedLockMode;
        private static bool savedCursorVisible;

        // Which team the local player is on (updated when UI shows)
        private static PlayerTeam localTeam = PlayerTeam.None;

        private const string MSG_CLAIM  = "baseball:ClaimPosition";
        private const string MSG_UPDATE = "baseball:PositionUpdate";

        private static GUIStyle titleStyle;
        private static GUIStyle buttonStyle;
        private static GUIStyle takenStyle;
        private static bool stylesBuilt = false;

        private static readonly (BaseballPosition pos, string label)[] Positions = new[]
        {
            (BaseballPosition.Pitcher,    "P"),
            (BaseballPosition.Catcher,    "C"),
            (BaseballPosition.FirstBase,  "1B"),
            (BaseballPosition.SecondBase, "2B"),
            (BaseballPosition.Shortstop,  "SS"),
            (BaseballPosition.ThirdBase,  "3B"),
            (BaseballPosition.LeftField,  "LF"),
            (BaseballPosition.CenterField,"CF"),
            (BaseballPosition.RightField, "RF"),
        };

        public static void Initialize()
        {
            if (instance != null) return;

            var go = new GameObject("BaseballPositionSelectUI");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<PositionSelectUI>();

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnLevelStarted", OnLevelStarted);
            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnGamePhaseChanged", OnGamePhaseChanged);

            Debug.Log($"[{Plugin.MOD_NAME}] PositionSelectUI initialized");
        }

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
            if (NetworkManager.Singleton?.CustomMessagingManager == null) return;

            NetworkManager.Singleton.CustomMessagingManager
                .RegisterNamedMessageHandler(MSG_UPDATE, OnPositionUpdateReceived);
            Debug.Log($"[{Plugin.MOD_NAME}] PositionSelectUI: registered update handler");
        }

        private static void OnGamePhaseChanged(Dictionary<string, object> message)
        {
            var newPhase = (GamePhase)message["newGamePhase"];
            Debug.Log($"[{Plugin.MOD_NAME}] PositionSelectUI: phase -> {newPhase}");

            if (lockCoroutine != null)
            {
                instance?.StopCoroutine(lockCoroutine);
                lockCoroutine = null;
            }

            switch (newPhase)
            {
                case GamePhase.Warmup:
                    positionChangeLocked = false;
                    ClearClientClaims();
                    // Game doesn't re-send PositionSelect RPC on warmup return — show manually
                    var warmupPlayer = NetworkBehaviourSingleton<PlayerManager>.Instance?.GetLocalPlayer();
                    if (warmupPlayer != null &&
                        (warmupPlayer.Team.Value == PlayerTeam.Blue || warmupPlayer.Team.Value == PlayerTeam.Red))
                        ShowForTeam(warmupPlayer.Team.Value);
                    break;

                case GamePhase.FaceOff:
                    positionChangeLocked = false;
                    ClearClientClaims();
                    // Allow changes for 10 seconds then lock — timer runs through Playing phase
                    lockCoroutine = instance?.StartCoroutine(LockAfterDelay(10f));
                    break;

                // Don't lock on Playing/BlueScore/RedScore — let the FaceOff timer finish
            }
        }

        private static IEnumerator LockAfterDelay(float seconds)
        {
            yield return new WaitForSeconds(seconds);
            positionChangeLocked = true;
            Hide();
            lockCoroutine = null;
            Debug.Log($"[{Plugin.MOD_NAME}] PositionSelectUI: position changes locked");
        }

        private static void ClearClientClaims()
        {
            foreach (var claims in PositionManager.ClientTeamClaims.Values)
                claims.Clear();
        }

        public static void Shutdown()
        {
            if (lockCoroutine != null)
            {
                instance?.StopCoroutine(lockCoroutine);
                lockCoroutine = null;
            }
            showUI = false;

            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }

            try
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnLevelStarted", OnLevelStarted);
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnGamePhaseChanged", OnGamePhaseChanged);
            }
            catch { }

            try
            {
                if (NetworkManager.Singleton?.CustomMessagingManager != null)
                    NetworkManager.Singleton.CustomMessagingManager
                        .UnregisterNamedMessageHandler(MSG_UPDATE);
            }
            catch { }

            Debug.Log($"[{Plugin.MOD_NAME}] PositionSelectUI shutdown");
        }

        public static void ShowForTeam(PlayerTeam team)
        {
            if (positionChangeLocked) return;
            localTeam = team;
            if (!showUI)
            {
                savedLockMode      = Cursor.lockState;
                savedCursorVisible = Cursor.visible;
            }
            showUI = true;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible   = true;
            Debug.Log($"[{Plugin.MOD_NAME}] PositionSelectUI: showing for team {team}");
        }

        public static void Hide()
        {
            if (showUI)
            {
                Cursor.lockState = savedLockMode;
                Cursor.visible   = savedCursorVisible;
            }
            showUI = false;
        }

        private void Update()
        {
            if (!showUI) return;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible   = true;
        }

        // ── Named message: position update broadcast from server ─────────────

        private static void OnPositionUpdateReceived(ulong _, FastBufferReader reader)
        {
            reader.ReadValueSafe(out ulong playerId);
            reader.ReadByte(out byte teamByte);
            reader.ReadByte(out byte posByte);

            var team = (PlayerTeam)teamByte;
            var pos  = (BaseballPosition)posByte;

            if (!PositionManager.ClientTeamClaims.ContainsKey(team)) return;

            foreach (var claims in PositionManager.ClientTeamClaims.Values)
            {
                BaseballPosition? old = null;
                foreach (var kv in claims)
                    if (kv.Value == playerId) { old = kv.Key; break; }
                if (old.HasValue) claims.Remove(old.Value);
            }

            PositionManager.ClientTeamClaims[team][pos] = playerId;
        }

        // ── Send claim to server ─────────────────────────────────────────────

        public static void ClaimPosition(BaseballPosition pos)
        {
            using var writer = new FastBufferWriter(1, Allocator.Temp);
            writer.WriteByte((byte)pos);
            NetworkManager.Singleton.CustomMessagingManager
                .SendNamedMessage(MSG_CLAIM, NetworkManager.ServerClientId, writer);

            Hide();
            Debug.Log($"[{Plugin.MOD_NAME}] PositionSelectUI: sent claim for {pos}");
        }

        // ── GUI ──────────────────────────────────────────────────────────────

        private void BuildStyles()
        {
            if (stylesBuilt) return;

            titleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize  = 22,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal    = { textColor = Color.white },
            };

            buttonStyle = new GUIStyle(GUI.skin.button)
            {
                fontSize  = 20,
                fontStyle = FontStyle.Bold,
                fixedWidth  = 90,
                fixedHeight = 60,
            };

            takenStyle = new GUIStyle(buttonStyle);
            takenStyle.normal.textColor = new Color(0.4f, 0.4f, 0.4f);
            takenStyle.hover.textColor  = new Color(0.4f, 0.4f, 0.4f);

            stylesBuilt = true;
        }

        private void OnGUI()
        {
            if (!showUI) return;

            BuildStyles();

            const float btnW   = 90f;
            const float btnH   = 60f;
            const float gap    = 12f;
            const float cols   = 3f;
            const float rows   = 3f;
            const float titleH = 40f;
            const float padX   = 24f;
            const float padY   = 20f;

            float totalW = cols * btnW + (cols - 1) * gap + padX * 2;
            float totalH = titleH + rows * btnH + (rows - 1) * gap + padY * 2;

            float x = (Screen.width  - totalW) * 0.5f;
            float y = (Screen.height - totalH) * 0.5f;

            GUI.Box(new Rect(x, y, totalW, totalH), GUIContent.none);
            GUI.Label(new Rect(x, y + padY, totalW, titleH), "Select Your Position", titleStyle);

            for (int i = 0; i < Positions.Length; i++)
            {
                int col = i % 3;
                int row = i / 3;

                float bx = x + padX + col * (btnW + gap);
                float by = y + padY + titleH + gap + row * (btnH + gap);

                var (pos, label) = Positions[i];

                bool taken = PositionManager.ClientTeamClaims.TryGetValue(localTeam, out var claims)
                             && claims.ContainsKey(pos);

                if (taken)
                    GUI.Button(new Rect(bx, by, btnW, btnH), label, takenStyle);
                else if (GUI.Button(new Rect(bx, by, btnW, btnH), label, buttonStyle))
                    ClaimPosition(pos);
            }
        }
    }

    // ── Harmony patches ──────────────────────────────────────────────────────

    [HarmonyPatch]
    public static class PositionSelectPatches
    {
        [HarmonyPatch(typeof(UIManagerInputs), "OnPositionSelectActionPerformed")]
        [HarmonyPrefix]
        public static bool OnPKey()
        {
            if (PositionSelectUI.IsLocked) return false;
            var player = NetworkBehaviourSingleton<PlayerManager>.Instance?.GetLocalPlayer();
            if (player != null && (player.Team.Value == PlayerTeam.Blue || player.Team.Value == PlayerTeam.Red))
                PositionSelectUI.ShowForTeam(player.Team.Value);
            return false;
        }

        [HarmonyPatch(typeof(Player), "Client_SetPlayerStateRpc")]
        [HarmonyPrefix]
        public static bool InterceptPositionSelectState(Player __instance, ref PlayerState state)
        {
            // Native Puck position select UI is used — let the RPC run unmodified.
            return true;
        }

        [HarmonyPatch(typeof(EventManager), nameof(EventManager.TriggerEvent))]
        [HarmonyPrefix]
        public static bool BlockPositionSelectEvent(string eventName)
        {
            if (NetworkManager.Singleton?.IsServer == true && NetworkManager.Singleton.IsClient == false) return true;
            if (eventName == "Event_Client_OnPlayerRequestPositionSelect")
                return false;
            return true;
        }

        [HarmonyPatch(typeof(PlayerPositionManagerController), "Event_Client_OnPositionSelectClickPosition")]
        [HarmonyPrefix]
        public static bool HandleOutfieldClick(Dictionary<string, object> message)
        {
            if (message == null) return true;
            var pp = message["playerPosition"] as PlayerPosition;
            if (pp == null) return true;

            // Real scene positions have a NetworkObject — let Puck handle those normally.
            // Our fake outfield slots have no NetworkObject, so we route through MSG_CLAIM instead.
            if (pp.GetComponent<NetworkObject>() != null) return true;

            var baseballPos = SpawnPointManager.LabelToPosition(pp.Name);
            if (baseballPos == BaseballPosition.None) return true;

            PositionSelectUI.ClaimPosition(baseballPos);
            Debug.Log($"[{Plugin.MOD_NAME}] PositionSelectUI: outfield click routed -> {baseballPos}");
            return false;
        }
    }
}
#endif

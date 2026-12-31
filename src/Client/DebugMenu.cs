#if !SERVER_BUILD
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PuckBaseball
{
    public class DebugMenu : MonoBehaviour
    {
        private static DebugMenu instance;

        private bool showMenu = false;
        private Rect windowRect = new Rect(20, 20, 420, 600);
        private Vector2 scrollPos = Vector2.zero;
        private int selectedTab = 0;

        // Message names live in Shared/DebugProtocol.cs so the client (this menu)
        // and server (DebugCommandHandler) reference the same literal.

        private InputAction toggleAction;
        private InputAction pitchAction;
        private InputAction recordStartAction;
        private InputAction recordStopAction;

        private static readonly string[] TabNames = { "Spawning", "Phases", "Info", "Diagnostics" };

        private static readonly (BaseballPosition pos, string label)[] AllPositions = new[]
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

            var go = new GameObject("BaseballDebugMenu");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<DebugMenu>();

            ModeEvents.Subscribe<LevelSpawned>(OnLevelStarted);

            Debug.Log($"[{Plugin.MOD_NAME}] DebugMenu initialized. F10 to toggle (admins).");
        }

        private static void OnLevelStarted(LevelSpawned _)
        {
            if (NetworkManager.Singleton?.CustomMessagingManager == null) return;
            NetworkManager.Singleton.CustomMessagingManager
                .RegisterNamedMessageHandler(DebugProtocol.ResponseMessageName, OnResponseReceived);
        }

        public static void Shutdown()
        {
            if (instance != null)
            {
                instance.CleanupInput();
                BaseballMode.Discard(instance.gameObject);
                instance = null;
            }

            try
            {
                ModeEvents.Unsubscribe<LevelSpawned>(OnLevelStarted);
            }
            catch { }

            try
            {
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(DebugProtocol.ResponseMessageName);
            }
            catch { }

            Debug.Log($"[{Plugin.MOD_NAME}] DebugMenu shutdown");
        }

        private void Start()
        {
            toggleAction = new InputAction("ToggleDebugMenu", InputActionType.Button);
            toggleAction.AddBinding("<Keyboard>/f10");
            toggleAction.performed += _ =>
            {
                if (!showMenu && !IsAllowed()) return;
                showMenu = !showMenu;
                Debug.Log($"[{Plugin.MOD_NAME}] DebugMenu: {(showMenu ? "open" : "closed")}");
            };
            toggleAction.Enable();

            pitchAction = new InputAction("PitchTest", InputActionType.Button);
            pitchAction.AddBinding("<Keyboard>/f7");
            pitchAction.performed += _ => SendFromKey("pitch_test");
            pitchAction.Enable();

            recordStartAction = new InputAction("RecordPitchStart", InputActionType.Button);
            recordStartAction.AddBinding("<Keyboard>/leftBracket");
            recordStartAction.performed += _ => SendFromKey("record_pitch_start");
            recordStartAction.Enable();

            recordStopAction = new InputAction("RecordPitchStop", InputActionType.Button);
            recordStopAction.AddBinding("<Keyboard>/rightBracket");
            recordStopAction.performed += _ => SendFromKey("record_pitch_stop");
            recordStopAction.Enable();
        }

        private void CleanupInput()
        {
            toggleAction?.Disable();
            toggleAction?.Dispose();
            pitchAction?.Disable();
            pitchAction?.Dispose();
            recordStartAction?.Disable();
            recordStartAction?.Dispose();
            recordStopAction?.Disable();
            recordStopAction?.Dispose();
        }

        private static void OnResponseReceived(ulong _, FastBufferReader reader)
        {
            reader.ReadValueSafe(out bool success);
            reader.ReadValueSafe(out string msg);
            if (success)
                Debug.Log($"[{Plugin.MOD_NAME}] DebugMenu response: {msg}");
            else
                Debug.LogWarning($"[{Plugin.MOD_NAME}] DebugMenu response FAILED: {msg}");
        }

        // The server checks this too.
        private static bool IsAllowed() =>
            NetworkManager.Singleton?.IsServer == true
            || PuckPlayers.Local != null && PlayerUtils.HasPermission(PuckPlayers.Local, PlayerPermission.Moderator);

        // Not while typing or in a menu
        private void SendFromKey(string cmd)
        {
            if (IsAllowed() && InputUtils.IsGameplayInputAllowed()) SendCmd(cmd);
        }

        private void SendCmd(string cmd, string args = "")
        {
            if (NetworkManager.Singleton?.CustomMessagingManager == null) return;
            using var writer = new FastBufferWriter(256, Allocator.Temp);
            writer.WriteValueSafe(cmd);
            writer.WriteValueSafe(args);
            NetworkManager.Singleton.CustomMessagingManager
                .SendNamedMessage(DebugProtocol.CommandMessageName, NetworkManager.ServerClientId, writer);
            Debug.Log($"[{Plugin.MOD_NAME}] DebugMenu: sent {cmd}");
        }

        // ── GUI ──────────────────────────────────────────────────────────────

        private void OnGUI()
        {
            if (!showMenu) return;
            windowRect = GUI.Window(9911, windowRect, DrawWindow, "Baseball Debug (F10)");
        }

        private void DrawWindow(int id)
        {
            GUILayout.BeginVertical();

            GUILayout.BeginHorizontal();
            for (int i = 0; i < TabNames.Length; i++)
                if (GUILayout.Button(TabNames[i], GUILayout.Width(95)))
                    selectedTab = i;
            GUILayout.EndHorizontal();

            GUILayout.Space(4);

            scrollPos = GUILayout.BeginScrollView(scrollPos, GUILayout.Width(400), GUILayout.Height(510));
            switch (selectedTab)
            {
                case 0: DrawSpawningTab(); break;
                case 1: DrawPhasesTab();   break;
                case 2: DrawInfoTab();     break;
                case 3: DrawDiagnosticsTab(); break;
            }
            GUILayout.EndScrollView();

            GUILayout.Label("F10 to close");
            GUILayout.EndVertical();

            GUI.DragWindow();
        }

        // ── Spawning tab ──────────────────────────────────────────────────────

        private void DrawSpawningTab()
        {
            GUILayout.Label("=== BOT SPAWNING ===", Bold());

            if (GUILayout.Button("Fill All Positions (17 bots)"))
                SendCmd("fill_bots");

            if (GUILayout.Button("Clear All Bots"))
                SendCmd("clear_bots");

            GUILayout.Space(8);
            GUILayout.Label("=== CURRENT CLAIMS ===", Bold());

            foreach (var team in new[] { PlayerTeam.Red, PlayerTeam.Blue })
            {
                GUILayout.Label($"--- {team} Team ---");
                foreach (var (pos, label) in AllPositions)
                {
                    ulong claimant = 0;
                    bool claimed = PositionManager.ClientTeamClaims.TryGetValue(team, out var claims)
                                   && claims.TryGetValue(pos, out claimant);
                    string who = claimed ? $"client {claimant}" : "—";
                    GUILayout.Label($"  {label,3}: {who}");
                }
            }
        }

        // ── Phases tab ────────────────────────────────────────────────────────

        private void DrawPhasesTab()
        {
            GUILayout.Label("=== GAME STATE ===", Bold());

            var gm = Managers.Game;
            if (gm != null)
            {
                GUILayout.Label($"Phase:  {gm.Phase}");
                GUILayout.Label($"Tick:   {gm.Tick}");
                GUILayout.Label($"Period: {gm.Period}  (= inning)");
                GUILayout.Label($"Blue:   {gm.BlueScore}");
                GUILayout.Label($"Red:    {gm.RedScore}");
            }
            else
            {
                GUILayout.Label("GameManager not available");
            }

            GUILayout.Space(8);
            GUILayout.Label("=== CONTROLS ===", Bold());

            if (GUILayout.Button("Start Warmup"))  SendCmd("start_warmup");
            if (GUILayout.Button("Start Match"))   SendCmd("start_match");
            if (GUILayout.Button("Next Inning"))   SendCmd("next_inning");

            GUILayout.Space(8);
            GUILayout.Label("=== SCORING ===", Bold());
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Score Blue Run")) SendCmd("score_blue");
            if (GUILayout.Button("Score Red Run"))  SendCmd("score_red");
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label("=== SIDE SWITCH DEBUG ===", Bold());
            if (GUILayout.Button("Force Change Sides + Spawn Logs"))
                SendCmd("force_change_sides_debug");
            if (GUILayout.Button("Log Spawn Snapshot"))
                SendCmd("log_spawn_state");

            GUILayout.Space(8);
            GUILayout.Label("=== PITCHING ===", Bold());
            if (GUILayout.Button("Pitch Test [F7]")) SendCmd("pitch_test");

            GUILayout.BeginHorizontal();
            GUILayout.Label("Speed:", GUILayout.Width(50));
            if (GUILayout.Button("-", GUILayout.Width(30))) SendCmd("pitch_speed_down");
            if (GUILayout.Button("+", GUILayout.Width(30))) SendCmd("pitch_speed_up");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("AimY:", GUILayout.Width(50));
            if (GUILayout.Button("-", GUILayout.Width(30))) SendCmd("pitch_aim_down");
            if (GUILayout.Button("+", GUILayout.Width(30))) SendCmd("pitch_aim_up");
            GUILayout.EndHorizontal();
        }

        // ── Info tab ──────────────────────────────────────────────────────────

        private void DrawInfoTab()
        {
            GUILayout.Label("=== LOCAL PLAYER ===", Bold());

            var player = GetLocalPlayer();
            if (player != null)
            {
                GUILayout.Label($"Name:   {player.Username}");
                GUILayout.Label($"Team:   {player.Team}");

                var pos = PositionManager.ClientTeamClaims.TryGetValue(player.Team, out var claims)
                    ? FindPositionForClient(player.OwnerClientId, claims)
                    : BaseballPosition.None;
                GUILayout.Label($"Pos:    {pos}");

                if (player.PlayerBody != null)
                {
                    var t = player.PlayerBody.transform;
                    var p = t.position;
                    var e = t.rotation.eulerAngles;
                    GUILayout.Label($"Pos X: {p.x:F2}  Y: {p.y:F2}  Z: {p.z:F2}");
                    GUILayout.Label($"Rot X: {e.x:F2}  Y: {e.y:F2}  Z: {e.z:F2}");

                    if (GUILayout.Button("Log Position + Rotation"))
                    {
                        Debug.Log($"[{Plugin.MOD_NAME}] Position: new Vector3({p.x:F4}f, {p.y:F4}f, {p.z:F4}f)");
                        Debug.Log($"[{Plugin.MOD_NAME}] Rotation: Quaternion.Euler({e.x:F4}f, {e.y:F4}f, {e.z:F4}f)");
                    }
                }
            }
            else
            {
                GUILayout.Label("No local player found");
            }

            GUILayout.Space(8);
            GUILayout.Label("=== SELECTION CAMERA ===", Bold());
            var mainCam = Camera.main;
            if (mainCam != null)
            {
                var cp = mainCam.transform.position;
                var ce = mainCam.transform.rotation.eulerAngles;
                GUILayout.Label($"Pos X:{cp.x:F2} Y:{cp.y:F2} Z:{cp.z:F2}");
                GUILayout.Label($"Rot X:{ce.x:F2} Y:{ce.y:F2} Z:{ce.z:F2}");
                if (GUILayout.Button("Log Cam Position + Rotation"))
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] SelectionCamPos = new Vector3({cp.x:F3}f, {cp.y:F3}f, {cp.z:F3}f)");
                    Debug.Log($"[{Plugin.MOD_NAME}] SelectionCamRot  = Quaternion.Euler({ce.x:F3}f, {ce.y:F3}f, {ce.z:F3}f)");
                }
            }
            else
            {
                GUILayout.Label("Camera.main not found");
            }

            // Server-side state — only visible in builds that include the server
            // managers (default bundled build or Server build). Pure-Client
            // deploys see "n/a" because the types are excluded by !CLIENT_BUILD.
#if !CLIENT_BUILD
            GUILayout.Space(8);
            GUILayout.Label("=== PITCH RECORDING ===", Bold());
            GUILayout.Label(PitchRecorder.IsRecording
                ? "● RECORDING  (] to stop)"
                : "○ Idle  ([ to start)");

            GUILayout.Space(8);
            GUILayout.Label("=== AT-BAT ===", Bold());
            GUILayout.Label($"Count:   {AtBatManager.Balls} balls  {AtBatManager.Strikes} strikes");
            GUILayout.Label($"Runners: {BaseRunnerTracker.GetRunnerStatus()}");

            GUILayout.Space(8);
            GUILayout.Label("=== SWING DETECTION ===", Bold());
            GUILayout.Label($"Total Swings: {SwingDetector.TotalSwings}");
            GUILayout.Label($"Last Swing:   {SwingDetector.LastSwing}");
            GUILayout.Label($"Threshold:    {SwingDetector.SWING_THRESHOLD} rad/s");
#else
            GUILayout.Space(8);
            GUILayout.Label("=== AT-BAT ===", Bold());
            GUILayout.Label($"Count: {AtBatManager.Balls} balls  {AtBatManager.Strikes} strikes");
            GUILayout.Label("(server-only diagnostics excluded from Client build)");
#endif

            GUILayout.Space(8);
            GUILayout.Label("=== SERVER ===", Bold());
            GUILayout.Label($"Is Server: {NetworkManager.Singleton?.IsServer}");
            GUILayout.Label($"Players:   {FindObjectsByType<Player>(FindObjectsSortMode.None).Length}");
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private void DrawDiagnosticsTab()
        {
            GUILayout.Label("=== SERVER DIAGNOSTICS ===", Bold());
            GUILayout.Label("Results are written to both this client log and the server log with [diag].");

            if (GUILayout.Button("Run All Diagnostics"))
                SendCmd("diag_all");

            GUILayout.Space(8);
            GUILayout.Label("=== SCENARIOS ===", Bold());

            if (GUILayout.Button("Warmup State"))
                SendCmd("diag", "warmup_state");
            if (GUILayout.Button("Catcher Roles"))
                SendCmd("diag", "catcher_roles");
            if (GUILayout.Button("Bot Cleanup"))
                SendCmd("diag", "bot_cleanup");
            if (GUILayout.Button("Bot Batter Swing"))
                SendCmd("diag", "bot_batter_swing");
            if (GUILayout.Button("Ball State"))
                SendCmd("diag", "ball_state");
        }

        private static GUIStyle Bold()
        {
            var s = new GUIStyle(GUI.skin.label);
            s.fontStyle = FontStyle.Bold;
            s.normal.textColor = Color.yellow;
            return s;
        }

        private Player GetLocalPlayer()
        {
            foreach (var p in FindObjectsByType<Player>(FindObjectsSortMode.None))
                if (p.IsOwner) return p;
            return null;
        }

        private static BaseballPosition FindPositionForClient(
            ulong clientId,
            Dictionary<BaseballPosition, ulong> claims)
        {
            foreach (var kv in claims)
                if (kv.Value == clientId) return kv.Key;
            return BaseballPosition.None;
        }
    }
}
#endif

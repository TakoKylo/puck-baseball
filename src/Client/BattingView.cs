#if !SERVER_BUILD
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace PuckBaseball
{
    // This player at bat: looks to the pitcher and the plate, holds the bat ready to swing when they step
    // into the box, and moves it in and out with the scroll wheel instead of turning a blade.
    // Everyone else who comes close sees the line that they can't cross before the ball is hit
    // (BattingServer.MakeRoom).
    public sealed class BattingView : MonoBehaviour
    {
        private const float IN_BOX = 1f;            // metres from the middle of it
        private const float SQUARE = 15f;           // degrees. A server with an older version turns them to the pitcher
        private const float LINE_NEAR = Batting.RoomRadius + 5f; // metres from the plate
        private const float LINE_HEIGHT = 0.04f, LINE_WIDTH = 0.07f;
        private const int CIRCLE_POINTS = 96;

        // Where the eyes go when the player doesn't move them, and the wheel's position. The game has no
        // other way to set them.
        private static readonly AccessTools.FieldRef<PlayerInput, Vector3> RestingLook = AccessTools.FieldRefAccess<PlayerInput, Vector3>("initialLookAngle");
        private static readonly AccessTools.FieldRef<PlayerInput, float> Wheel = AccessTools.FieldRefAccess<PlayerInput, float>("bladeAngleBuffer");

        private static BattingView instance;
        private static sbyte choke; // kept from one at-bat to the next

        private Player batting;     // this player while they are at bat, or null
        private Stick bat;
        private sbyte blade;        // how they hold the stick when they aren't
        private LineRenderer line;
        private Material lineMaterial;
        private bool? catchers;     // the line is the one for the catcher

        public static void Initialize()
        {
            if (instance != null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
            var go = new GameObject("BaseballBattingView");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BattingView>();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            instance.StepOut();
            if (instance.lineMaterial != null) Destroy(instance.lineMaterial);
            BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        private void Update()
        {
            Player me = PuckPlayers.Local;
            Player batter = PitchView.Stage == PitchStage.None ? null : PuckPlayers.ByClientId(AtBatManager.BatterId);
            bool mine = batter != null && batter == me && IsInBox(me);
            if (batting != null && (!mine || batting != me)) StepOut();
            if (mine) Bat(me);
            // Anyone may go in for a foul ball, or to tag a runner.
            ShowLine(me, PitchView.Stage == PitchStage.Played ? null : batter);
        }

        private static bool IsInBox(Player player) => player.PlayerBody != null && player.PlayerInput != null && player.Stick != null
            && Flat(player.PlayerBody.transform.position - Batting.Spot(player.Handedness)).magnitude <= IN_BOX
            && Quaternion.Angle(player.PlayerBody.transform.rotation, Batting.Facing(player.Handedness)) <= SQUARE;

        private void Bat(Player me)
        {
            PlayerInput input = me.PlayerInput;
            if (batting == null)
            {
                blade = input.BladeAngleInput.ClientValue;
                bat = null;
            }
            batting = me;
            if (bat != me.Stick)
            {
                bat = me.Stick;
                input.StickRaycastOriginAngleInput.ClientValue = Batting.Ready(me.Handedness);
                Turn(input, choke);
            }
            choke = input.BladeAngleInput.ClientValue;
            RestingLook(input) = Batting.Look(me.Handedness);
        }

        private void StepOut()
        {
            Player player = batting;
            batting = null;
            if (player == null || player.PlayerInput == null) return;
            Turn(player.PlayerInput, blade);
            RestingLook(player.PlayerInput) = new Vector3(SettingsManager.CameraAngle, 0f, 0f);
        }

        private static void Turn(PlayerInput input, sbyte to)
        {
            input.BladeAngleInput.ClientValue = to;
            Wheel(input) = to;
        }

        // ---- the line ----

        private void ShowLine(Player me, Player batter)
        {
            bool shown = !SceneView.IsCovering && batter != null && batter != me && me != null && me.PlayerBody != null
                && Flat(me.PlayerBody.transform.position - Batting.RoomCentre).magnitude <= LINE_NEAR;
            if (line == null)
            {
                if (!shown) return;
                Build();
            }
            if (line.enabled != shown) line.enabled = shown;
            if (shown) Draw(me.Team == InningManager.FieldingTeam && PositionManager.GetPositionForPlayer(me) == BaseballPosition.Catcher);
        }

        // A circle around the plate, or the front and the sides of the catcher's place behind it. It lies where
        // their feet stop, and people are placed by their middle.
        private void Draw(bool forCatcher)
        {
            if (catchers == forCatcher) return;
            catchers = forCatcher;
            line.loop = !forCatcher;
            Vector3 up = Vector3.up * LINE_HEIGHT;
            if (forCatcher)
            {
                const float SIDE = Batting.CatcherAside + Batting.BodyRadius;
                line.positionCount = 4;
                line.SetPosition(0, Batting.CatcherSpot(-SIDE, 2f) + up);
                line.SetPosition(1, Batting.CatcherSpot(-SIDE, -Batting.BodyRadius) + up);
                line.SetPosition(2, Batting.CatcherSpot(SIDE, -Batting.BodyRadius) + up);
                line.SetPosition(3, Batting.CatcherSpot(SIDE, 2f) + up);
                return;
            }
            line.positionCount = CIRCLE_POINTS;
            for (int i = 0; i < CIRCLE_POINTS; i++)
            {
                float turn = i * Mathf.PI * 2f / CIRCLE_POINTS;
                line.SetPosition(i, Batting.RoomCentre + up + new Vector3(Mathf.Cos(turn), 0f, Mathf.Sin(turn)) * (Batting.RoomRadius - Batting.BodyRadius));
            }
        }

        private void Build()
        {
            lineMaterial = new Material(Shader.Find("Sprites/Default")) { name = "Baseball Batter Line" };
            line = gameObject.AddComponent<LineRenderer>();
            line.sharedMaterial = lineMaterial;
            line.startColor = line.endColor = new Color(1f, 0.83f, 0.42f, 0.7f);
            line.startWidth = line.endWidth = LINE_WIDTH;
            line.useWorldSpace = true;
            line.alignment = LineAlignment.TransformZ; // flat on the ground
            line.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
            line.shadowCastingMode = ShadowCastingMode.Off;
            line.receiveShadows = false;
        }

        private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);
    }
}
#endif

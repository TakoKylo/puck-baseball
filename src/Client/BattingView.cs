#if !SERVER_BUILD
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace PuckBaseball
{
    // This player at bat: looks to the pitcher and the plate, holds the bat ready to swing when they step
    // into the box, and moves it in and out with the scroll wheel instead of turning a blade.
    // Everyone else who comes close sees the circle around the batter that they can't enter.
    public sealed class BattingView : MonoBehaviour
    {
        private const float IN_BOX = 1f;            // metres from the middle of it
        private const float SQUARE = 15f;           // degrees. A server with an older version turns them to the pitcher
        private const float CIRCLE_NEAR = 9f;       // metres
        private const float CIRCLE_HEIGHT = 0.04f, CIRCLE_WIDTH = 0.05f;
        private const int CIRCLE_POINTS = 64;

        // Where the eyes go when the player doesn't move them, and the wheel's position. The game has no
        // other way to set them.
        private static readonly AccessTools.FieldRef<PlayerInput, Vector3> RestingLook = AccessTools.FieldRefAccess<PlayerInput, Vector3>("initialLookAngle");
        private static readonly AccessTools.FieldRef<PlayerInput, float> Wheel = AccessTools.FieldRefAccess<PlayerInput, float>("bladeAngleBuffer");

        private static BattingView instance;
        private static sbyte choke; // kept from one at-bat to the next

        private Player batting;     // this player while they are at bat, or null
        private Stick bat;
        private sbyte blade;        // how they hold the stick when they aren't
        private LineRenderer circle;
        private Material circleMaterial;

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
            if (instance.circleMaterial != null) Destroy(instance.circleMaterial);
            Destroy(instance.gameObject);
            instance = null;
        }

        private void Update()
        {
            Player me = PuckPlayers.Local;
            Player batter = PitchView.Stage == PitchStage.None ? null : PuckPlayers.ByClientId(AtBatManager.BatterId);
            bool mine = batter != null && batter == me && IsInBox(me);
            if (batting != null && (!mine || batting != me)) StepOut();
            if (mine) Bat(me);
            // The catcher may go in for a foul ball, or to tag a runner.
            ShowCircle(me, PitchView.Stage == PitchStage.Played ? null : batter);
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

        // ---- the circle ----

        private void ShowCircle(Player me, Player batter)
        {
            bool shown = batter != null && batter != me && me != null && me.PlayerBody != null
                && Flat(me.PlayerBody.transform.position - Batting.RoomCentre(batter.Handedness)).magnitude <= CIRCLE_NEAR;
            if (circle == null)
            {
                if (!shown) return;
                Build();
            }
            if (circle.enabled != shown) circle.enabled = shown;
            if (shown) circle.transform.position = Batting.RoomCentre(batter.Handedness) + Vector3.up * CIRCLE_HEIGHT;
        }

        private void Build()
        {
            circleMaterial = new Material(Shader.Find("Sprites/Default")) { name = "Baseball Batter Circle" };
            circle = gameObject.AddComponent<LineRenderer>();
            circle.sharedMaterial = circleMaterial;
            circle.startColor = circle.endColor = new Color(1f, 0.83f, 0.42f, 0.7f);
            circle.startWidth = circle.endWidth = CIRCLE_WIDTH;
            circle.useWorldSpace = false;
            circle.alignment = LineAlignment.TransformZ; // flat on the ground
            circle.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
            circle.loop = true;
            circle.shadowCastingMode = ShadowCastingMode.Off;
            circle.receiveShadows = false;
            circle.positionCount = CIRCLE_POINTS;
            for (int i = 0; i < CIRCLE_POINTS; i++)
            {
                float turn = i * Mathf.PI * 2f / CIRCLE_POINTS;
                circle.SetPosition(i, new Vector3(Mathf.Cos(turn), Mathf.Sin(turn), 0f) * (Batting.RoomRadius - Batting.BodyRadius));
            }
        }

        private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);
    }
}
#endif

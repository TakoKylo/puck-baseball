#if !SERVER_BUILD
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace PuckBaseball
{
    // Where somebody looks from, and how much they see.
    internal readonly struct CameraView
    {
        private const float WIDEST = 55f;   // degrees to each side. A very wide screen shows less above and below

        public readonly Vector3 From;
        public readonly Quaternion Facing;
        public readonly float FieldOfView;  // degrees, from top to bottom

        public CameraView(Vector3 from, Quaternion facing, float fieldOfView)
        {
            From = from;
            Facing = facing;
            FieldOfView = fieldOfView;
        }

        public static CameraView Towards(Vector3 from, Vector3 at, float fieldOfView) => new CameraView(from, Quaternion.LookRotation(at - from),
            Mathf.Min(fieldOfView, Mathf.Atan(Mathf.Tan(WIDEST * Mathf.Deg2Rad) * Screen.height / Screen.width) * 2f * Mathf.Rad2Deg));

        // How far away something looks. A narrow view brings it closer than it is.
        public float DistanceTo(Vector3 at) =>
            Vector3.Distance(From, at) * Mathf.Tan(FieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Tan(SettingsManager.Fov * 0.5f * Mathf.Deg2Rad);

        // This player's own, or that of a spectator
        public static CameraView Of(BaseCamera eye) => new CameraView(eye.transform.position, eye.transform.rotation, SettingsManager.Fov);
    }

    // A camera of the mod's own, which takes the place of this player's: in the scenes (SceneView), and for those
    // who watch from the dugout (BenchView). It sees what the game's does: layers, distance, effects.
    internal sealed class FilmCamera
    {
        private static FilmCamera showing;  // the one that is on
        private static BaseCamera dimmed;   // the game's, which is off meanwhile

        private readonly Camera camera;
        private readonly UniversalAdditionalCameraData settings;
        private readonly Volume steady;     // no motion blur, which smears the first picture after every jump
        private BaseCamera copied;

        public FilmCamera(Transform parent)
        {
            var go = new GameObject("Camera") { tag = "MainCamera" }; // the game looks for one with that tag
            go.transform.SetParent(parent, false);
            camera = go.AddComponent<Camera>();
            camera.enabled = false;
            settings = go.AddComponent<UniversalAdditionalCameraData>();

            steady = go.AddComponent<Volume>();
            steady.enabled = false;
            steady.priority = 100f;
            steady.sharedProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            steady.sharedProfile.Add<MotionBlur>().intensity.Override(0f);
        }

        public void Destroy()
        {
            Switch(false, null);
            foreach (var effect in steady.sharedProfile.components) Object.Destroy(effect);
            Object.Destroy(steady.sharedProfile);
            Object.Destroy(camera.gameObject);
        }

        public void Copy(BaseCamera eye)
        {
            if (eye == null || eye == copied) return;
            copied = eye;
            camera.CopyFrom(eye.UnityCamera);
            camera.targetTexture = null;
            if (!eye.TryGetComponent<UniversalAdditionalCameraData>(out var original)) return;
            JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(original), settings);
            settings.volumeTrigger = null;
        }

        public void Look(CameraView view)
        {
            camera.transform.SetPositionAndRotation(view.From, view.Facing);
            camera.fieldOfView = view.FieldOfView;
        }

        // Every frame while it is on: the game may have a new camera, and switches that one on.
        public void Switch(bool on, BaseCamera eye)
        {
            camera.enabled = steady.enabled = on;
            if (on) showing = this;
            else if (showing == this) showing = null;
            else return; // the game's camera is on, or stays off for another one of ours

            if (dimmed != null && (dimmed != eye || !on)) dimmed.UnityCamera.enabled = dimmed.IsEnabled;
            dimmed = on ? eye : null;
            if (dimmed != null) dimmed.UnityCamera.enabled = false;
        }

        // A single picture of what it sees now
        public void Render(RenderTexture into)
        {
            camera.targetTexture = into;
            steady.enabled = true;
            try { camera.Render(); }
            finally { camera.targetTexture = null; }
        }
    }
}
#endif

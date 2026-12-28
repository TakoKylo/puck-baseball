#if !CLIENT_BUILD
using UnityEngine;

namespace PuckBaseball
{
    // Gives the puck the shape of a ball. It is still the game's puck, so sticks and network sync
    // work as they always do. Clients follow the server's position and need none of this.
    internal static class BallBody
    {
        public const float Radius = 0.15f; // as wide as the puck
        private const string ColliderName = "Baseball Collider";

        public static void Attach(Puck puck)
        {
            if (puck.transform.Find(ColliderName) != null) return;
            puck.StickCollider.enabled = false;
            puck.IceCollider.enabled = false;

            var shape = new GameObject(ColliderName) { layer = puck.StickCollider.gameObject.layer };
            shape.transform.SetParent(puck.transform, false);
            var sphere = shape.AddComponent<SphereCollider>();
            sphere.radius = Radius;
            sphere.sharedMaterial = puck.StickCollider.sharedMaterial;
        }
    }
}
#endif

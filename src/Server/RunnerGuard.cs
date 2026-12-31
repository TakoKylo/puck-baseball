#if !CLIENT_BUILD
using System.Collections.Generic;
using System.Linq;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Nobody can get in the way of the batter or a runner: all other players go through them, and so does
    // the ball. Tags and outs need no contact, BaseRunnerTracker goes by distance.
    public sealed class RunnerGuard : MonoBehaviour
    {
        private static RunnerGuard instance;
        private static int playersAndBall;
        // Each guarded body, and the ones that it has been told not to push away and be pushed by. The game
        // does that with rays of its own (SoftCollider), which know nothing of the excluded layers.
        private static readonly Dictionary<PlayerBody, HashSet<PlayerBody>> guarded = new Dictionary<PlayerBody, HashSet<PlayerBody>>();

        public static void Initialize()
        {
            if (instance != null) return;
            playersAndBall = LayerMask.GetMask("Player", "Goal Player Collider", "Puck");
            var go = new GameObject("BaseballRunnerGuard");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<RunnerGuard>();
        }

        public static void Shutdown()
        {
            if (instance == null) return;
            foreach (var body in guarded.Keys.ToList()) LetGo(body);
            BaseballMode.Discard(instance.gameObject);
            instance = null;
        }

        private void FixedUpdate()
        {
            if (NetworkManager.Singleton?.IsServer != true) return;

            foreach (var body in guarded.Keys.Where(body => body == null || !IsBatting(body)).ToList()) LetGo(body);

            List<PlayerBody> everyone = PuckPlayers.All.Select(player => player.PlayerBody).Where(body => body != null && body.Rigidbody != null).ToList();
            foreach (var body in everyone)
            {
                if (!IsBatting(body)) continue;
                if (!guarded.TryGetValue(body, out var others)) guarded[body] = others = new HashSet<PlayerBody>();
                if (body.Rigidbody.excludeLayers != playersAndBall) body.Rigidbody.excludeLayers = playersAndBall;
                foreach (var other in everyone)
                    if (other != body && others.Add(other)) Ignore(body, other, true);
            }
        }

        // In the box, or on the way around the bases
        private static bool IsBatting(PlayerBody body)
        {
            if (body.Player == null || body.Player.PlayerBody != body || BallManager.IsWarmupPhase()) return false;
            ulong id = body.Player.OwnerClientId;
            return BattingServer.IsHeld(id) || BaseRunnerTracker.IsLiveRunner(id) || BaseRunnerTracker.IsAirborneBatter(id);
        }

        private static void LetGo(PlayerBody body)
        {
            HashSet<PlayerBody> others = guarded[body];
            guarded.Remove(body);
            if (body == null) return;
            if (body.Rigidbody != null) body.Rigidbody.excludeLayers = 0;
            foreach (var other in others)
                if (other != null && !guarded.ContainsKey(other)) Ignore(body, other, false);
        }

        private static void Ignore(PlayerBody a, PlayerBody b, bool ignored)
        {
            if (a.TryGetComponent<SoftCollider>(out var soft)) soft.SetSoftCollisionIgnored(b.Rigidbody, ignored);
            if (b.TryGetComponent(out soft)) soft.SetSoftCollisionIgnored(a.Rigidbody, ignored);
        }
    }
}
#endif

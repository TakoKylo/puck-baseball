using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // The game's managers. Their singleton base keeps the instance private since B1692.
    internal static class Managers
    {
        private static class Networked<T> where T : NetworkBehaviour
        {
            public static readonly FieldInfo Instance = AccessTools.Field(typeof(NetworkBehaviourSingleton<T>), "instance");
        }

        public static GameManager Game => (GameManager)Networked<GameManager>.Instance.GetValue(null);
        public static GameModeManager GameMode => (GameModeManager)Networked<GameModeManager>.Instance.GetValue(null);
        public static ServerManager Server => (ServerManager)Networked<ServerManager>.Instance.GetValue(null);
        public static ChatManager Chat => (ChatManager)Networked<ChatManager>.Instance.GetValue(null);
        public static SynchronizedObjectManager Sync => (SynchronizedObjectManager)Networked<SynchronizedObjectManager>.Instance.GetValue(null);
    }

    // Player lookups. The game moved these from PlayerManager to the static PlayerRegistry.
    // Lists are copies: callers spawn and despawn players while they loop.
    internal static class PuckPlayers
    {
        public static List<Player> All => PlayerRegistry.GetPlayers().Where(p => p != null).ToList();
        public static Player ByClientId(ulong clientId) => PlayerRegistry.GetPlayerByClientId(clientId);
        public static Player Local => PlayerRegistry.LocalPlayer;
    }

    // Puck lookups and spawning. The game moved the list to PuckRegistry and spawning to requests.
    internal static class PuckPucks
    {
        public static List<Puck> All => PuckRegistry.GetPucks().Where(p => p != null).ToList();

        public static Puck Server_Spawn(Vector3 position, Quaternion rotation)
        {
            Puck spawned = null;
            // The game answers this request before Trigger returns.
            EventManager.Trigger(new PuckSpawnRequested(position, rotation, false, puck => spawned = puck));
            return spawned;
        }

        public static void Server_Despawn(Puck puck)
        {
            if (puck != null) EventManager.Trigger(new PuckDespawnRequested(puck));
        }
    }

    // Server actions on a player's body and stick that the game no longer offers publicly.
    internal static class PuckBodyExtensions
    {
        private static readonly FieldInfo IsSlidingField       = Field<PlayerBody>("isSliding");
        private static readonly FieldInfo IsExtendedLeftField  = Field<PlayerBody>("isExtendedLeft");
        private static readonly FieldInfo IsExtendedRightField = Field<PlayerBody>("isExtendedRight");
        private static readonly FieldInfo ShaftPidField        = Field<Stick>("shaftHandlePIDController");
        private static readonly FieldInfo BladePidField        = Field<Stick>("bladeHandlePIDController");

        private static readonly Action<PlayerBody, float> StaminaSetter = Method<PlayerBody, Action<PlayerBody, float>>("SetStamina");
        private static readonly Action<PlayerBody> SlipMethod    = Method<PlayerBody, Action<PlayerBody>>("Slip");
        private static readonly Action<PlayerBody> StandUpMethod = Method<PlayerBody, Action<PlayerBody>>("StandUp");

        private static FieldInfo Field<T>(string name) =>
            AccessTools.Field(typeof(T), name) ?? throw new MissingFieldException(typeof(T).Name, name);

        private static TDelegate Method<T, TDelegate>(string name) where TDelegate : Delegate =>
            AccessTools.MethodDelegate<TDelegate>(
                AccessTools.Method(typeof(T), name) ?? throw new MissingMethodException(typeof(T).Name, name));

        public static void Server_SetSliding(this PlayerBody body, bool value) => Set(IsSlidingField, body, value);
        public static void Server_SetExtendedLeft(this PlayerBody body, bool value) => Set(IsExtendedLeftField, body, value);
        public static void Server_SetExtendedRight(this PlayerBody body, bool value) => Set(IsExtendedRightField, body, value);
        public static void Server_SetStamina(this PlayerBody body, float value) => StaminaSetter(body, value);
        public static void Server_Slip(this PlayerBody body) => SlipMethod(body);
        public static void Server_StandUp(this PlayerBody body) => StandUpMethod(body);

        private static void Set(FieldInfo field, PlayerBody body, bool value) =>
            ((NetworkVariable<bool>)field.GetValue(body)).Value = value;

        // Moves the body and puts the stick where the player is aiming, as the game does on a spawn.
        public static void Server_Teleport(this PlayerBody body, Vector3 position, Quaternion rotation)
        {
            body.transform.SetPositionAndRotation(position, rotation);
            Place(body.Rigidbody, position, rotation);

            var player = body.Player;
            var stick = body.Stick;
            if (stick == null) return;
            if (player != null && player.StickPositioner != null && player.PlayerInput != null &&
                player.StickPositioner.TryGetStickPose(player.PlayerInput.StickRaycastOriginAngleInput.ServerValue, out var stickPosition, out var stickRotation))
            {
                stick.Server_Teleport(stickPosition, stickRotation);
            }
            else
            {
                stick.Server_Teleport(position, rotation);
            }
        }

        public static void Server_Teleport(this Stick stick, Vector3 position, Quaternion rotation)
        {
            stick.transform.SetPositionAndRotation(position, rotation);
            Place(stick.Rigidbody, position, rotation);
            ((Vector3PIDController)ShaftPidField.GetValue(stick)).Reset();
            ((Vector3PIDController)BladePidField.GetValue(stick)).Reset();
        }

        public static void Server_Freeze(this Stick stick) => stick.Rigidbody.constraints = RigidbodyConstraints.FreezeAll;
        public static void Server_Unfreeze(this Stick stick) => stick.Rigidbody.constraints = RigidbodyConstraints.None;

        private static void Place(Rigidbody rigidbody, Vector3 position, Quaternion rotation)
        {
            rigidbody.position = position;
            rigidbody.rotation = rotation;
            if (rigidbody.isKinematic) return;
            rigidbody.linearVelocity = Vector3.zero;
            rigidbody.angularVelocity = Vector3.zero;
        }
    }
}

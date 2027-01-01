using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Keeps clients in the same mode as the server.
    //
    //   client -> server  Hello   "I have this mod", and what it can do
    //   server -> client  Mode    baseball on or off
    //   client -> server  Ready   "done switching"; the server answers with everything it knows
    //
    // The last step also makes the game resend every object's position: they are encoded with another
    // range in baseball (NetworkBoundsPatches), so what a client got while the two sides disagreed is
    // in the wrong place, and objects at rest would stay there.
    internal static class ModeSync
    {
        private const string MSG_HELLO = "baseball:Hello";
        private const string MSG_MODE  = "baseball:Mode";
        private const string MSG_READY = "baseball:Ready";
        // Raise this when the messages between client and server change.
        private const byte Version = 1;
        // The second byte of Hello and of Mode, which older versions don't send: a bit for everything that came later
        // and makes the other side treat them differently.
        private const byte CanShowNews = 1; // clients: shows what happens on the screen (PlayNews, GameTips)
        private const byte CanWatch = 2;    // clients: looks around from the dugout (BenchView), which /howto then tells about
        private const byte OwnRange = 4;    // both: positions reach across the field in a larger arena too (NetworkBoundsPatches)
        private const byte CanHold = 8;     // clients: the button holds the ball in the field, and a pitch needs a windup (PitchView says so)

        private static readonly HashSet<ulong> listeners = new HashSet<ulong>();
        private static readonly Dictionary<ulong, byte> abilities = new Dictionary<ulong, byte>();
        private static CustomMessagingManager registeredWith;
        private static bool saidHello;

        private static NetworkManager Net => NetworkManager.Singleton;

        // For clients: an older server packs positions as CompetitiveAdjustments wants them once that has made the arena larger.
        public static bool ServerHasOwnRange { get; private set; }

        public static void Initialize()
        {
            ModeRunner.Ticked += Tick;
        }

        public static void Shutdown()
        {
            ModeRunner.Ticked -= Tick;
            if (registeredWith != null && Net != null && Net.CustomMessagingManager == registeredWith)
                foreach (var name in new[] { MSG_HELLO, MSG_MODE, MSG_READY })
                    registeredWith.UnregisterNamedMessageHandler(name);
            Reset();
        }

        private static void Tick()
        {
            if (Net == null || !Net.IsListening || Net.CustomMessagingManager == null)
            {
                if (registeredWith != null) Reset();
                return;
            }
            if (registeredWith != Net.CustomMessagingManager)
            {
                Reset();
                registeredWith = Net.CustomMessagingManager;
                if (Net.IsServer)
                {
                    registeredWith.RegisterNamedMessageHandler(MSG_HELLO, OnHello);
                    registeredWith.RegisterNamedMessageHandler(MSG_READY, OnReady);
                }
                else
                {
                    registeredWith.RegisterNamedMessageHandler(MSG_MODE, OnMode);
                }
            }
            if (!Net.IsServer && Net.IsConnectedClient && !saidHello)
            {
                saidHello = true;
                Send(MSG_HELLO, NetworkManager.ServerClientId, Version, CanShowNews | CanWatch | OwnRange | CanHold);
            }
        }

        private static void Reset()
        {
            registeredWith = null;
            saidHello = false;
            ServerHasOwnRange = false;
            listeners.Clear();
            abilities.Clear();
            // A server's game mode stops baseball itself. A client that lost its server has to.
            if (Net == null || !Net.IsServer) BaseballMode.Stop();
        }

        private static void Send(string message, ulong target, params byte[] values)
        {
            using var writer = new FastBufferWriter(values.Length, Allocator.Temp);
            foreach (byte value in values) writer.WriteValueSafe(value);
            registeredWith.SendNamedMessage(message, target, writer);
        }

        // ---- server ----

        // Tells every client that has the mod which mode the server is in now.
        public static void Server_Announce()
        {
            if (registeredWith == null || Net == null) return;
            listeners.IntersectWith(Net.ConnectedClientsIds);
            foreach (ulong client in listeners.ToArray()) SendMode(client);
        }

        // Everybody else has to read it in the chat.
        public static bool ShowsNews(ulong client) => Can(client, CanShowNews);

        public static bool Watches(ulong client) => Can(client, CanWatch);

        public static bool Holds(ulong client) => Can(client, CanHold);

        private static bool Can(ulong client, byte what) => abilities.TryGetValue(client, out byte can) && (can & what) != 0;

        private static void SendMode(ulong client) => Send(MSG_MODE, client, (byte)(BaseballMode.Active ? 1 : 0), OwnRange);

        private static void OnHello(ulong sender, FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte version);
            if (version != Version)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ModeSync: client {sender} has another version of the mod (speaks {version}, this server {Version})");
                return;
            }
            byte can = 0;
            if (reader.Length > reader.Position) reader.ReadValueSafe(out can);
            abilities[sender] = can;
            listeners.Add(sender);
            SendMode(sender);
        }

        private static void OnReady(ulong sender, FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte active);
            // Switched again in the meantime: the client has that message too and will answer it.
            if ((active != 0) != BaseballMode.Active) return;
            Managers.Sync?.Server_ForceSynchronizeClientId(sender);
            if (!BaseballMode.Active) return;
            InningManager.Server_Resend();
            AtBatManager.Server_Resend();
            ServerHooks.ResendPositions();
            ServerHooks.ResendPitching(sender);
            if (NetworkBoundsPatches.InLargerArena && !Can(sender, OwnRange))
                GameChat.Tell(sender, "This server has a newer version of Baseball than you, so you may see everybody in the wrong place. Restart Puck to get it too.", GameChat.Red);
        }

        // ---- client ----

        private static void OnMode(ulong sender, FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte active);
            byte can = 0;
            if (reader.Length > reader.Position) reader.ReadValueSafe(out can);
            ServerHasOwnRange = (can & OwnRange) != 0;
            // Loading the stadium doesn't belong inside the netcode's message loop.
            var session = registeredWith;
            ModeRunner.NextFrame(() =>
            {
                if (registeredWith != session) return;
                if (active != 0) BaseballMode.Start();
                else BaseballMode.Stop();
                Send(MSG_READY, NetworkManager.ServerClientId, active);
            });
        }
    }
}

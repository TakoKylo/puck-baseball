using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Sends a system chat message visible to all connected clients.
    // Must be called server-side — UIChat.Server_SendSystemChatMessage handles the RPC.
    public static class GameChat
    {
        public static void Send(string message)
        {
            try
            {
                var chatManager = NetworkBehaviourSingleton<ChatManager>.Instance;
                if (chatManager != null)
                    chatManager.Server_BroadcastChatMessage(message);
                else
                    Debug.Log($"[{Plugin.MOD_NAME}] [chat] {message}");
            }
            catch
            {
                Debug.Log($"[{Plugin.MOD_NAME}] [chat] {message}");
            }
        }
    }
}

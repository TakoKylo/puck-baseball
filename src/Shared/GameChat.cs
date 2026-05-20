using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Sends a system chat message visible to all connected clients.
    // Must be called server-side — UIChat.Server_SendSystemChatMessage handles the RPC.
    public static class GameChat
    {
        // Suppress an identical message if it was just sent within this window.
        // Stops repeated retry passes (PositionBattingTeam, RepositionBattingTeamRoutine, etc.)
        // from flooding chat with the same line.
        private const float DUPLICATE_SUPPRESS_SECONDS = 3f;
        private static string lastMessage = null;
        private static float lastMessageTime = float.NegativeInfinity;

        public static void Send(string message)
        {
            if (IsDuplicate(message)) return;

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

        private static bool IsDuplicate(string message)
        {
            float now = Time.realtimeSinceStartup;
            if (message == lastMessage && (now - lastMessageTime) < DUPLICATE_SUPPRESS_SECONDS)
                return true;
            lastMessage = message;
            lastMessageTime = now;
            return false;
        }
    }
}

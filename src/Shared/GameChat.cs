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

        // Line colours. Gold and grey are the ones the game uses itself.
        public const string Gold  = "#ffe97f";
        public const string Green = "#8fe388";
        public const string Red   = "#ff8a80";
        public const string Grey  = "#b8b8b8";

        private static string lastMessage = null;
        private static float lastMessageTime = float.NegativeInfinity;

        // A player's name in their team's colour.
        public static string Name(ulong clientId)
        {
            var player = PuckPlayers.ByClientId(clientId);
            if (player == null) return $"id:{clientId}";
            // The game's own version also hides names for those who turned them off, but needs a Steam ID.
            return BotIdentity.IsFakeClientId(clientId)
                ? PlayerUtils.WrapInTeamColor(player.Username.ToString(), player.Team)
                : PlayerUtils.GetColoredUsername(player);
        }

        public static string Team(PlayerTeam team) => PlayerUtils.WrapInTeamColor(team.ToString(), team);

        // Send this before the out is counted: it says how many there are with it.
        public static void Out(string text)
        {
            int outs = InningManager.Outs + 1;
            Send($"[OUT] {text} ({outs} {(outs == 1 ? "out" : "outs")})", Red);
        }

        // To one player only.
        public static void Tell(ulong clientId, string message, string color = Gold)
        {
            if (BotIdentity.IsFakeClientId(clientId)) return;
            var chatManager = Managers.Chat;
            if (chatManager != null) chatManager.Server_SendChatMessage(message, color, clientId);
        }

        public static void Send(string message, string color = null)
        {
            if (IsDuplicate(message)) return;

            try
            {
                var chatManager = Managers.Chat;
                if (chatManager != null)
                    chatManager.Server_BroadcastChatMessage(message, color);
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

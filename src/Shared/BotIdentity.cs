namespace PuckBaseball
{
    // Synthetic-bot client-id range. Used by both the server-side bot manager
    // (DebugCommandHandler — assigns IDs) and shared/client code (filters bots
    // out of UI lists). Lives in Shared/ so the predicate doesn't cross the
    // Server/Client folder boundary.
    public static class BotIdentity
    {
        public const ulong FirstFakeClientId = 8888888UL;
        public const int   MaxFakeClients    = 1000;
        public const string SteamIdPrefix    = "BOT_";

        public static bool IsFakeClientId(ulong id)
            => id >= FirstFakeClientId && id < FirstFakeClientId + (ulong)MaxFakeClients;
    }
}

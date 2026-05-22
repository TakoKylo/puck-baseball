namespace PuckBaseball
{
    // Shared protocol constants for the debug command channel.
    // Client (DebugMenu) sends Command; server (DebugCommandHandler) handles it
    // and sends Response back on the response channel. Defined in Shared/ so
    // both folders reference the same string literal.
    public static class DebugProtocol
    {
        public const string CommandMessageName  = "baseball:debug";
        public const string ResponseMessageName = "baseball:debugResponse";
    }
}

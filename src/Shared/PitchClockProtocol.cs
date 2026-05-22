namespace PuckBaseball
{
    // Shared protocol constants for the pitch-clock countdown.
    // Server (BotAIManager) broadcasts on MessageName; client (PitchClockUI)
    // subscribes. Lives in Shared/ so both sides reference the same string
    // without crossing the Server/Client folder boundary.
    public static class PitchClockProtocol
    {
        public const string MessageName = "baseball:PitchClock";
    }
}

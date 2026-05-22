namespace PuckBaseball
{
    // Shared message-name for the dive request. Client (DiveInput) sends an
    // empty payload to the server (DiveServer) when the dive keybind fires.
    public static class DiveProtocol
    {
        public const string MessageName = "baseball:Dive";
    }
}

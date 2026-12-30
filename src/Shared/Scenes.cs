namespace PuckBaseball
{
    // The scenes between plays, after those in Wii Sports: the teams line up and run out before a game, they
    // cross the field when the sides change, and every batter walks to the plate.
    //
    // They are only pictures. The server puts everyone where they belong at once, tells the clients which
    // scenes to show meanwhile, and lets nobody pitch until they are over (SceneServer). Every client plays
    // them for itself, with the characters it has (SceneView, SceneActors).
    public enum SceneKind : byte
    {
        Pause,          // the game stays in view for a moment, so that the end of a play can be seen
        LineUp,
        RunOut,
        ChangeSides,
        Batter,
    }

    public static class SceneProtocol
    {
        // server -> client: the scenes that begin now, one after the other
        //   byte count, and for each one: byte kind, byte tenths of a second
        //   ulong batter, byte place in the batting order, byte count, and a byte for each earlier time at bat
        //   (BaseballResultSplashType)
        public const string Play = "baseball:Scenes";

        // client -> server: one of the bytes below
        public const string Audience = "baseball:SceneAudience";
        public const byte Watching = 1;     // sent once: this version of the mod shows scenes
        public const byte Skipped  = 2;     // this player doesn't want to see the rest of these

        public const float PlayBallAt = 1.4f; // seconds into the run-out, for the umpire's voice and the words
    }
}

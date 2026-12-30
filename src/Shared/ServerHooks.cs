using System;

namespace PuckBaseball
{
    // Indirection layer for the handful of times Shared/ code needs to poke
    // server-only systems (BaseRunnerTracker, PitchRecorder, BallManager).
    // Those classes live under src/Server/ and are excluded from CLIENT_BUILD,
    // so Shared code can't reference them directly without breaking the Client
    // build.
    //
    // Each delegate defaults to a safe no-op. The server-side Initialize of the
    // owning manager replaces the slot with the real implementation; Client
    // builds keep the defaults and the calls become harmless predicates.
    public static class ServerHooks
    {
        public static Func<ulong, bool> IsLiveRunner          = _ => false;
        public static Action            ClearBases            = () => { };
        public static Action<string>    CancelPitchPlayback   = _ => { };
        public static Action            RespawnBall           = () => { };
        public static Action<Player>    ApplyRoleForHalf      = _ => { };
        public static Action            RefreshRolesForHalf   = () => { };
        public static Action            ResendPositions       = () => { };
        // The game mode's side of the match (BaseballGameMode): start the
        // half-inning of the given inning, and end the game.
        public static Action<int>       StartHalfInning       = _ => { };
        public static Action            EndGame               = () => { };
        // Lineup exhausted (all eligible batters are live runners). Drops the
        // given runner's base claim so they can step back into the batter's
        // box. HCBB-style — keeps short rosters from softlocking on bases
        // loaded. See BatterManager.FindNextEligibleBatter for the caller.
        public static Action<ulong>     RecycleRunnerAsBatter = _ => { };
        // Whether this player throws the ball by hand (PitchingServer), and all it knows for one client.
        public static Func<ulong, bool> PitchesByHand         = _ => false;
        public static Action<ulong>     ResendPitching        = _ => { };
        // Whether the scene before the game says "Play ball" at its own time (SceneServer).
        public static Func<bool>        SaysPlayBall          = () => false;
    }
}

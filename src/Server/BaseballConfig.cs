#if !CLIENT_BUILD
using System.Collections.Generic;

namespace PuckBaseball
{
    // baseball_game_mode_config.json next to the server. The game writes the file with these defaults
    // the first time, and fills in anything missing from it later.
    public class BaseballConfig : PublicGameModeConfig
    {
        public BaseballConfig()
        {
            phaseDurationMap = new Dictionary<GamePhase, int>
            {
                { GamePhase.None, 0 },
                { GamePhase.Warmup, 60 },
                { GamePhase.PreGame, 5 },
                { GamePhase.FaceOff, 4 },       // before each half-inning
                { GamePhase.Play, 3600 },       // starts over: only outs end a half-inning
                { GamePhase.BlueScore, 0 },     // not used, like the next three
                { GamePhase.RedScore, 0 },
                { GamePhase.Replay, 0 },
                { GamePhase.Intermission, 0 },
                { GamePhase.GameOver, 15 },
                { GamePhase.PostGame, 10 },
            };
            maxPeriods = 7;
            goalSlowMotion = false;
            goalieCreaseProtection = false;
        }

        // Regulation innings. A tie goes to extra innings.
        public int innings { get; set; } = 7;

        // Raised when a default changes that stands in every server's file already (BaseballGameMode.UpdateFile).
        public int version { get; set; } = 2;
    }
}
#endif

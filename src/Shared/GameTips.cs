using System.Collections.Generic;

namespace PuckBaseball
{
    // What to do now, in the chat of the player who has to do it. The server sends each player each
    // tip once; /howto shows them all again.
    public static class GameTips
    {
        private const string BatterTip  = "Hold the bat back, and swing it just before the ball gets to the plate. An early swing pulls the ball, a late one pushes it the other way. The scroll wheel moves the bat closer to you or further out. To bunt, hold the bat out over the plate and keep your stop key down. If it lands fair, run to first base.";
        private const string RunnerTip  = "Run on when the ball is hit, as many bases as you dare. There is no stealing: until then you only get a few steps away from your base. The defence can throw you out while you are off it. If a fly ball is caught, go back and touch your base first.";
        private const string PitcherTip = "Hold left click, swing the ball and let go to throw it over home plate. A faster swing is a faster pitch, and it goes where your hand was. The scroll wheel picks the pitch. The batter gets a few seconds to be ready for it. To catch a runner who has left a base, turn to that base and throw.";
        // For those who have a version of the mod from before pitching by hand
        private const string ShooterTip = "Shoot the ball over home plate before the pitch clock runs out. You can also throw it to a base to catch a runner who has left it.";
        private const string FielderTip = "Catch the ball in the air, get it to a base before a runner who has to go there, or get it next to a runner who is off base. Until it is hit, the yellow line around home plate stops everyone.";

        private static readonly HashSet<(ulong player, string tip)> shown = new HashSet<(ulong, string)>();

        public static void Batter(ulong clientId) => Show(clientId, "You're batting", BatterTip);
        public static void Runner(ulong clientId) => Show(clientId, "You're on base", RunnerTip);

        public static void Fielder(Player player)
        {
            var position = PositionManager.GetPositionForPlayer(player);
            if (position == BaseballPosition.Pitcher) Show(player.OwnerClientId, "You're pitching", PitcherTipFor(player.OwnerClientId));
            else if (position != BaseballPosition.None) Show(player.OwnerClientId, "You're in the field", FielderTip);
        }

        public static void LeadEnds(ulong clientId) =>
            Show(clientId, "That's far enough", "There is no stealing. You can run on when the ball is hit.");

        public static void TooSoon(ulong clientId) =>
            Show(clientId, "Not yet", "The batter gets 3 seconds after a pitch to be ready for the next one, and a new batter gets 5.");

        public static void NobodyThere(ulong clientId) =>
            Show(clientId, "There is nobody to get out at that base", "Turn to home plate to pitch, or to a base with a runner.");

        public static void Welcome(ulong clientId) =>
            Show(clientId, "Welcome to baseball", "Blue bats first. Type /howto to see how to play.");

        public static void Everything(ulong clientId)
        {
            GameChat.Tell(clientId, "Batting: " + BatterTip);
            GameChat.Tell(clientId, "On base: " + RunnerTip);
            GameChat.Tell(clientId, "Pitching: " + PitcherTipFor(clientId));
            GameChat.Tell(clientId, "Fielding: " + FielderTip);
            GameChat.Tell(clientId, $"Three outs and the teams swap. Most runs after {InningManager.RegulationInnings} innings wins.");
        }

        private static string PitcherTipFor(ulong clientId) => ServerHooks.PitchesByHand(clientId) ? PitcherTip : ShooterTip;

        private static void Show(ulong clientId, string role, string tip)
        {
            if (shown.Add((clientId, tip))) GameChat.Tell(clientId, $"{role}! {tip}");
        }
    }
}

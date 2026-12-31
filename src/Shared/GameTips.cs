using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;

namespace PuckBaseball
{
    // Only append, as with News.
    public enum Tip : byte
    {
        Welcome = 1,
        Batting,
        OnBase,
        Pitching,
        PitchingByShooting, // for those who have a version of the mod from before pitching by hand
        Fielding,
        LeadEnds,
        TooSoon,
        NobodyThere,
    }

    // What to do now, for the player who has to do it. The server sends each player each tip once. Clients show it
    // on a card (CardUI), and those with a version from before that get it in the chat. /howto tells it all again.
    public static class GameTips
    {
        public const string MessageName = "baseball:Tip"; // server -> client: byte Tip

        // The card has room for two short lines. What the line at the bottom of the screen says while somebody
        // bats or pitches (PitchView) isn't repeated there.
        private static readonly Dictionary<Tip, (string title, string card, string chat)> Texts = new Dictionary<Tip, (string, string, string)>
        {
            [Tip.Welcome] = ("Welcome to baseball",
                "Blue bats first.\nType /howto in the chat to see how to play.",
                "Blue bats first. Type /howto to see how to play."),
            [Tip.Batting] = ("You're batting",
                "Swing early to pull the ball, or late to push it the other way.\nIf it lands fair, run to first base!",
                "Hold the bat back, and swing it just before the ball gets to the plate. An early swing pulls the ball, a late one pushes it the other way. Walk to stand closer to the plate or further away from it, and turn the scroll wheel to move the bat closer to you or further out. To bunt, hold the bat out over the plate and keep your stop key down. If it lands fair, run to first base."),
            [Tip.OnBase] = ("You're on base",
                "Run when the ball is hit, as many bases as you dare. There is no stealing.\nIf a fly ball is caught, go back and touch your base first.",
                "Run on when the ball is hit, as many bases as you dare. There is no stealing: until then you only get a few steps away from your base. The defence can throw you out while you are off it. If a fly ball is caught, go back and touch your base first."),
            [Tip.Pitching] = ("You're pitching",
                "The scroll wheel picks the pitch. Turn a little to aim left or right.\nTo catch a runner off base, turn to that base and swing.",
                "Pull your stick back and swing it at home plate: the ball flies off it where the swing is fastest. A faster swing is a faster pitch, a higher one goes higher, and you can turn a little to aim left or right. The scroll wheel picks the pitch. The batter gets a few seconds to be ready for it. To catch a runner who has left a base, turn to that base and swing."),
            [Tip.PitchingByShooting] = ("You're pitching",
                "Shoot the ball over home plate before the pitch clock runs out.\nYou can also throw it to a base with a runner.",
                "Shoot the ball over home plate before the pitch clock runs out. You can also throw it to a base to catch a runner who has left it."),
            [Tip.Fielding] = ("You're in the field",
                "A fly ball stays on your stick for a moment. Pull back and swing to throw it.\nGet the ball to a base before the runner, or next to one who is off base.",
                "Catch a hit in the air and it stays on your stick for a moment: turn to where you want it, pull the stick back and swing to throw it on. Any other ball bounces off your stick. Get it to a base before a runner who has to go there, or next to a runner who is off base. Until the ball is hit, the yellow line around home plate stops everyone."),
            [Tip.LeadEnds] = ("That's far enough",
                "There is no stealing.\nYou can run on when the ball is hit.",
                "There is no stealing. You can run on when the ball is hit."),
            [Tip.TooSoon] = ("Not yet",
                "The batter gets a few seconds after each pitch\nto be ready for the next one.",
                "The batter gets 3 seconds after a pitch to be ready for the next one, and a new batter gets a little longer."),
            [Tip.NobodyThere] = ("Nobody to get out there",
                "Turn to home plate to pitch,\nor to a base with a runner.",
                "Turn to home plate to pitch, or to a base with a runner."),
        };

        private static readonly HashSet<(ulong player, Tip tip)> shown = new HashSet<(ulong, Tip)>();

        // ---- server ----

        public static void Batter(ulong clientId) => Show(clientId, Tip.Batting);
        public static void Runner(ulong clientId) => Show(clientId, Tip.OnBase);

        public static void Fielder(Player player)
        {
            var position = PositionManager.GetPositionForPlayer(player);
            if (position == BaseballPosition.Pitcher) Show(player.OwnerClientId, PitchingTip(player.OwnerClientId));
            else if (position != BaseballPosition.None) Show(player.OwnerClientId, Tip.Fielding);
        }

        public static void LeadEnds(ulong clientId) => Show(clientId, Tip.LeadEnds);
        public static void TooSoon(ulong clientId) => Show(clientId, Tip.TooSoon);
        public static void NobodyThere(ulong clientId) => Show(clientId, Tip.NobodyThere);
        public static void Welcome(ulong clientId) => Show(clientId, Tip.Welcome);

        public static void Everything(ulong clientId)
        {
            GameChat.Tell(clientId, "Batting: " + Texts[Tip.Batting].chat);
            GameChat.Tell(clientId, "On base: " + Texts[Tip.OnBase].chat);
            GameChat.Tell(clientId, "Pitching: " + Texts[PitchingTip(clientId)].chat);
            GameChat.Tell(clientId, "Fielding: " + Texts[Tip.Fielding].chat);
            if (ModeSync.Watches(clientId)) GameChat.Tell(clientId, "Waiting to bat: press the Use key (F) in the dugout to watch the game on TV, and again to fly around the field.");
            GameChat.Tell(clientId, $"Three outs and the teams swap. Most runs after {InningManager.RegulationInnings} innings wins.");
        }

        private static Tip PitchingTip(ulong clientId) => ServerHooks.PitchesByHand(clientId) ? Tip.Pitching : Tip.PitchingByShooting;

        private static void Show(ulong clientId, Tip tip)
        {
            if (BotIdentity.IsFakeClientId(clientId) || !shown.Add((clientId, tip))) return;
            if (!ModeSync.ShowsNews(clientId))
            {
                GameChat.Tell(clientId, $"{Texts[tip].title}! {Texts[tip].chat}");
                return;
            }
            using var writer = new FastBufferWriter(1, Allocator.Temp);
            writer.WriteValueSafe((byte)tip);
            NetworkManager.Singleton?.CustomMessagingManager?.SendNamedMessage(MessageName, clientId, writer);
        }

        // ---- client ----

        public static bool TryGetCard(Tip tip, out string title, out string text)
        {
            bool known = Texts.TryGetValue(tip, out var words);
            title = words.title;
            text = words.card;
            return known;
        }
    }
}

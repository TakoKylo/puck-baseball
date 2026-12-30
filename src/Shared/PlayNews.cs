using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Only append: clients and servers can have different versions for a while.
    public enum News : byte
    {
        Strikeout = 1,      // detail: 1 for a swing, 0 for a look
        Walk,
        FlyOut,             // other: who caught it
        ForcedOut,          // detail, here and in the next four: the base, 0 for home
        TaggedAtBase,
        TaggedGoingBack,
        DoubledOff,
        DidNotRun,
        TaggedOffBase,
        LeftTheField,
        Hit,                // detail: bases, 4 for a home run inside the park
        HomeRun,            // detail: runs. There is no news of each of them
        GroundRuleDouble,
        Run,                // detail: 1 if walked in
        RunsTakenBack,      // detail: how many
        NewHalf,            // detail: the inning, and 128 more for the bottom half
    }

    // What happened in the game, for everyone. Clients put it on the screen (NewsUI). Those with a version from
    // before that get the same in the chat.
    public static class PlayNews
    {
        // server -> client: byte News, ulong player, ulong other player, byte detail
        public const string MessageName = "baseball:News";
        public const ulong Nobody = ulong.MaxValue;
        public const byte Bottom = 128;

        private static readonly string[] BaseNames = { "home", "first", "second", "third" };
        private static readonly string[] HitNames = { "single", "double", "triple", "home run" };

        // ---- server ----

        public static void Send(News what, ulong who = Nobody, int detail = 0, ulong other = Nobody)
        {
            var net = NetworkManager.Singleton;
            if (net?.IsServer != true || net.CustomMessagingManager == null) return;

            Debug.Log($"[{Plugin.MOD_NAME}] PlayNews: {what} {Plain(who)} {detail} {Plain(other)}");
            string line = null;
            foreach (ulong client in net.ConnectedClientsIds)
            {
                if (BotIdentity.IsFakeClientId(client)) continue;
                if (!ModeSync.ShowsNews(client))
                {
                    GameChat.Tell(client, line ??= ChatLine(what, who, detail, other), ChatColor(what));
                    continue;
                }
                using var writer = new FastBufferWriter(32, Allocator.Temp);
                writer.WriteValueSafe((byte)what);
                writer.WriteValueSafe(who);
                writer.WriteValueSafe(other);
                writer.WriteValueSafe((byte)detail);
                net.CustomMessagingManager.SendNamedMessage(MessageName, client, writer);
            }
        }

        private static string Plain(ulong id) => id == Nobody ? "-" : PuckPlayers.ByClientId(id)?.Username ?? $"id:{id}";

        // ---- the words ----

        public static bool IsOut(News what) => what == News.Strikeout || what >= News.FlyOut && what <= News.LeftTheField;

        // On the screen: what comes behind the player's name, and in smaller letters how it came about.
        public static (string what, string how) Words(News what, int detail)
        {
            switch (what)
            {
                case News.Strikeout:        return ("STRIKEOUT", detail == 1 ? "swinging" : "looking");
                case News.Walk:             return ("WALK", "");
                case News.FlyOut:           return ("FLY OUT", "");
                case News.ForcedOut:        return ("OUT", $"forced at {BaseName(detail)}");
                case News.TaggedAtBase:     return ("OUT", $"tagged at {BaseName(detail)}");
                case News.TaggedGoingBack:  return ("OUT", $"tagged going back to {BaseName(detail)}");
                case News.DoubledOff:       return ("OUT", $"doubled off {BaseName(detail)}");
                case News.DidNotRun:        return ("OUT", $"didn't run to {BaseName(detail)}");
                case News.TaggedOffBase:    return ("OUT", "tagged between the bases");
                case News.LeftTheField:     return ("OUT", "left the field");
                case News.Hit:              return (HitName(detail).ToUpperInvariant(), detail == 4 ? "inside the park" : "");
                case News.HomeRun:          return (detail >= 4 ? "GRAND SLAM" : "HOME RUN", detail > 1 ? $"{detail} runs" : "solo");
                case News.GroundRuleDouble: return ("GROUND RULE DOUBLE", "bounced over the fence");
                case News.Run:              return ("SCORES", detail == 1 ? "walked in" : "");
                case News.RunsTakenBack:    return (detail > 1 ? $"{detail} RUNS DON'T COUNT" : "RUN DOESN'T COUNT", "the third out was a force");
                case News.NewHalf:          return ($"{(detail >= Bottom ? "BOTTOM" : "TOP")} OF INNING {detail % Bottom}", detail >= Bottom ? "Red bats" : "Blue bats");
                default:                    return ("", "");
            }
        }

        // For one player, and sent before the out counts: it says how many there are with it.
        private static string ChatLine(News what, ulong who, int detail, ulong other)
        {
            string line = Sentence(what, detail).Replace("{who}", who == Nobody ? "The batter" : GameChat.Name(who));
            if (other != Nobody) line += $", caught by {GameChat.Name(other)}";
            if (!IsOut(what)) return line;
            int outs = InningManager.Outs + 1;
            return $"[OUT] {line} ({outs} {(outs == 1 ? "out" : "outs")})";
        }

        private static string Sentence(News what, int detail)
        {
            switch (what)
            {
                case News.Strikeout:        return $"{{who}} strikes out {(detail == 1 ? "swinging" : "looking")}";
                case News.Walk:             return "[WALK] {who} walks to first base";
                case News.FlyOut:           return "{who} flies out";
                case News.ForcedOut:        return $"{{who}} is forced out at {BaseName(detail)}";
                case News.TaggedAtBase:     return $"{{who}} is tagged out at {BaseName(detail)}";
                case News.TaggedGoingBack:  return $"{{who}} is tagged going back to {BaseName(detail)}";
                case News.DoubledOff:       return $"{{who}} is doubled off {BaseName(detail)}";
                case News.DidNotRun:        return $"{{who}} is out for not running to {BaseName(detail)}";
                case News.TaggedOffBase:    return "{who} is tagged out";
                case News.LeftTheField:     return "{who} is out for leaving the field";
                case News.Hit:              return $"[HIT] {{who}} hits {(detail == 4 ? "an inside-the-park" : "a")} {HitName(detail)}!";
                case News.HomeRun:          return $"[HOME RUN!] {{who}} hits it over the fence{(detail > 1 ? $", for {detail} runs" : "")}!";
                case News.GroundRuleDouble: return "[GROUND RULE DOUBLE] It bounced over the fence: everyone gets two bases";
                case News.Run:              return detail == 1 ? "[RUN] {who} is walked in!" : "[RUN] {who} scores!";
                case News.RunsTakenBack:    return "[RUN] Doesn't count: the inning ended on a force out";
                case News.NewHalf:
                    return $"[INNING] {InningManager.HalfName} of inning {InningManager.Inning}: {GameChat.Team(InningManager.BattingTeam)} bats. "
                        + $"{GameChat.Team(PlayerTeam.Blue)} {InningManager.HomeRuns}, {GameChat.Team(PlayerTeam.Red)} {InningManager.AwayRuns}";
                default:                    return "";
            }
        }

        private static string ChatColor(News what)
        {
            if (IsOut(what)) return GameChat.Red;
            if (what == News.RunsTakenBack) return GameChat.Grey;
            return what == News.HomeRun || what == News.NewHalf ? GameChat.Gold : GameChat.Green;
        }

        private static string BaseName(int number) => BaseNames[Mathf.Clamp(number, 0, 3)];
        private static string HitName(int bases) => HitNames[Mathf.Clamp(bases, 1, 4) - 1];
    }
}

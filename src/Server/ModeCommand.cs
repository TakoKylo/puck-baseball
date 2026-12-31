#if !CLIENT_BUILD
using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    // /mode, whichever game mode the server plays: moderators change it, everyone else votes.
    // The dodgeball and curling mods bring the same command. With one of them on the server theirs stays.
    internal static class ModeCommand
    {
        private const string Name = "/mode";
        private const string VoteName = "mode";

        // These two are for one player alone.
        private static readonly string[] Hidden = { "tutorial", "preview" };
        private static readonly string[] ModeratorsOnly = { "competitive" };

        // The router can't be asked what it has.
        private static readonly FieldInfo ByName = AccessTools.Field(typeof(ChatCommandRouter), "commandsByName");

        private static ChatCommandRouter router;
        private static ChatCommand command;

        // Each mode makes its commands anew when it starts.
        public static void AddTo(object mode)
        {
            try
            {
                // Protected, and in the generic class that every mode of the game comes from.
                var commands = mode == null ? null : AccessTools.Property(mode.GetType(), "ChatCommands")?.GetValue(mode) as ChatCommandRouter;
                if (commands == null || Named(commands).Contains(Name)) return;
                command = new ChatCommand(new[] { Name }, "[name]", "Show the game modes, or change to one", Run);
                commands.Add(command);
                router = commands;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Plugin.MOD_NAME}] ModeCommand: {ex}");
            }
        }

        public static void Remove()
        {
            if (router != null && ReferenceEquals(Named(router)[Name], command)) router.Remove(Name);
            router = null;
            command = null;
        }

        private static IDictionary Named(ChatCommandRouter commands) => (IDictionary)ByName.GetValue(commands);

        private static void Run(Player player, string[] args)
        {
            string current = GameModes.Current;
            var names = GameModes.Names.Except(Hidden).ToList();
            if (args.Length == 0)
            {
                GameChat.Tell(player.OwnerClientId, "Game modes: " + string.Join(", ", names.Select(name => name == current ? $"<b>{name}</b> (now)" : name))
                    + $". Type {Name} and a name to change it.", GameChat.Grey);
                return;
            }

            string wanted = args[0].ToLowerInvariant();
            if (!names.Contains(wanted)) Refuse(player, $"There is no game mode called {args[0]}. Type {Name} to see them.");
            else if (wanted == current) Refuse(player, $"The game mode is already {wanted}");
            else if (PlayerUtils.HasPermission(player, PlayerPermission.Moderator)) Change(wanted, $"{GameChat.Name(player.OwnerClientId)} changed the game mode to {wanted}");
            else if (ModeratorsOnly.Contains(wanted)) Refuse(player, $"Only a moderator can start {wanted}");
            else Vote(player, wanted);
        }

        private static void Vote(Player player, string wanted)
        {
            VoteCastResult result;
            if (VoteRegistry.TryGetTeamVoteByName(VoteName, player.Team, out var running))
            {
                if (running.Data != wanted)
                {
                    Refuse(player, $"There is already a vote to change to {running.Data}");
                    return;
                }
                result = Managers.Vote.Server_CastVote(running.Id, player);
            }
            else
            {
                result = Managers.Vote.Server_StartVote(player, new VoteProposal(VoteName, "Game mode: " + wanted, $"use {Name} {wanted}",
                    $"Change the game mode to {wanted}?", new[] { PlayerTeam.Blue, PlayerTeam.Red },
                    () => Change(wanted, "The game mode is now " + wanted), wanted));
            }
            if (result == VoteCastResult.AlreadyVoted) Refuse(player, "You have already voted");
            else if (result != VoteCastResult.Cast) Refuse(player, "Join a team to vote on the game mode");
        }

        // The running mode must not end in the middle of its own command or vote.
        private static void Change(string wanted, string news) => ModeRunner.NextFrame(() =>
        {
            if (GameModes.Switch(wanted)) GameChat.Send(news, GameChat.Grey);
        });

        private static void Refuse(Player player, string why) => Managers.Chat.Server_SendErrorMessage(why, player.OwnerClientId);
    }
}
#endif

#if !CLIENT_BUILD
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Puts baseball in the game's own list of modes, so "gameMode": "baseball" works in the server
    // config and any mode switcher that uses that list can switch to it. ModeCommand is one.
    internal static class GameModes
    {
        private const string Fallback = "public";

        // IGameMode and the manager's fields are not public.
        private static readonly FieldInfo MapField = AccessTools.Field(typeof(GameModeManager), "gameModeMap");
        private static readonly FieldInfo SelectedField = AccessTools.Field(typeof(GameModeManager), "selectedGameMode");

        private static readonly Harmony harmony = new Harmony(Plugin.MOD_GUID);
        private static string ourName;
        private static object ourMode;

        private static IDictionary Map => (IDictionary)MapField.GetValue(Managers.GameMode);
        private static object Selected => SelectedField.GetValue(Managers.GameMode);
        private static bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        public static IEnumerable<string> Names => Map.Keys.Cast<string>();
        public static string Current => Names.FirstOrDefault(name => ReferenceEquals(Map[name], Selected));

        private static void Call(string method, params object[] args)
        {
            var info = AccessTools.Method(typeof(GameModeManager), method)
                ?? throw new MissingMethodException(nameof(GameModeManager), method);
            info.Invoke(Managers.GameMode, args);
        }

        public static void Register(string name, object mode)
        {
            ourName = name;
            ourMode = mode;
            // The manager fills its list when it wakes up, which may be before or after this.
            harmony.Patch(
                AccessTools.Method(typeof(GameModeManager), "RegisterGameModes"),
                postfix: new HarmonyMethod(typeof(GameModes), nameof(AddOurMode)));
            // By hand and not with [HarmonyPatch]: those patches are there only while baseball is played.
            harmony.Patch(
                AccessTools.Method(typeof(GameModeManager), "EnableSelectedGameMode"),
                postfix: new HarmonyMethod(typeof(GameModes), nameof(AddCommand)));
            if (Managers.GameMode == null) return;
            Map[name] = mode;
            AddCommand();

            // The server may have looked for its mode before this mod was loaded, and not found it.
            if (Selected != null || !IsServer || Managers.Server?.ServerConfig?.gameMode != name) return;
            Call("SelectGameMode", name);
            if (Managers.GameMode.Level != null) Call("EnableSelectedGameMode");
        }

        public static void Unregister()
        {
            harmony.UnpatchSelf();
            ModeCommand.Remove();
            if (ourMode == null || Managers.GameMode == null) return;
            if (ReferenceEquals(Selected, ourMode) && !Switch(Fallback))
            {
                Call("DisableSelectedGameMode");
                Call("DeselectGameMode");
            }
            Map.Remove(ourName);
            ourMode = null;
        }

        // Ends the mode that is played and starts another, for everyone who is on the server.
        public static bool Switch(string name)
        {
            if (!IsServer || Managers.GameMode.Level == null || !Map.Contains(name)) return false;
            // A vote belongs to the mode it was started in. One to start the match would start it in a mode that is over.
            foreach (string vote in VoteRegistry.Votes.Select(vote => vote.Name.ToString()).Distinct().ToList())
                Managers.Vote.Server_CancelVotes(vote);
            Managers.Game.Server_StopSlowMotion();
            Debug.Log($"[{Plugin.MOD_NAME}] GameModes: from {Current ?? "none"} to {name}");
            Call("DisableSelectedGameMode");
            // The next mode only sets itself up when the phase changes, and it starts in warmup too.
            Managers.Game.Server_SetGameState(GamePhase.None, 0, 1, 0, 0, false);
            Managers.Server.ServerConfig.gameMode = name;
            Call("SelectGameMode", name);
            Call("EnableSelectedGameMode");
            return true;
        }

        private static void AddOurMode(GameModeManager __instance)
        {
            if (ourMode != null) ((IDictionary)MapField.GetValue(__instance))[ourName] = ourMode;
        }

        // Not on a player's own computer, where practice is a game mode too.
        private static void AddCommand()
        {
            if (ApplicationManager.IsDedicatedGameServer) ModeCommand.AddTo(Selected);
        }
    }
}
#endif

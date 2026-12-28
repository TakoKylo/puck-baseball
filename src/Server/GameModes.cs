#if !CLIENT_BUILD
using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Puts baseball in the game's own list of modes, so "gameMode": "baseball" works in the server
    // config and any mode switcher that uses that list can switch to it.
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
            if (Managers.GameMode == null) return;
            Map[name] = mode;

            // The server may have looked for its mode before this mod was loaded, and not found it.
            if (Selected != null || !IsServer || Managers.Server?.ServerConfig?.gameMode != name) return;
            Call("SelectGameMode", name);
            if (Managers.GameMode.Level != null) Call("EnableSelectedGameMode");
        }

        public static void Unregister()
        {
            harmony.UnpatchSelf();
            if (ourMode == null || Managers.GameMode == null) return;
            if (ReferenceEquals(Selected, ourMode))
            {
                Call("DisableSelectedGameMode");
                if (IsServer && Managers.GameMode.Level != null)
                {
                    // The next mode only sets itself up when the phase changes, and it starts in warmup too.
                    Managers.Game.Server_SetGameState(GamePhase.None, 0, 1, 0, 0, false);
                    Managers.Server.ServerConfig.gameMode = Fallback;
                    Call("SelectGameMode", Fallback);
                    Call("EnableSelectedGameMode");
                }
                else
                {
                    Call("DeselectGameMode");
                }
            }
            Map.Remove(ourName);
            ourMode = null;
        }

        private static void AddOurMode(GameModeManager __instance)
        {
            if (ourMode != null) ((IDictionary)MapField.GetValue(__instance))[ourName] = ourMode;
        }
    }
}
#endif

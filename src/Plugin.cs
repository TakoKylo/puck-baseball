using System;
using UnityEngine;

namespace PuckBaseball
{
    // Loading the mod changes nothing in the game yet: it adds baseball to the server's game modes and
    // listens for the server's mode as a client. BaseballMode does the rest when baseball is played.
    public class Plugin : IPuckPlugin
    {
        public static string MOD_NAME = "puck-baseball";
        public static string MOD_GUID = "com.puck.puck-baseball";

        public bool OnEnable()
        {
            Debug.Log($"[{MOD_NAME}] Enabling...");
            try
            {
                ModeRunner.Create();
                HockeyPlaces.Initialize();
                ModeSync.Initialize();
#if !CLIENT_BUILD
                GameModes.Register(BaseballGameMode.ModeName, new BaseballGameMode());
#endif
                Debug.Log($"[{MOD_NAME}] Enabled.");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{MOD_NAME}] Failed to enable: {ex}");
                OnDisable();
                return false;
            }
        }

        public bool OnDisable()
        {
            try
            {
#if !CLIENT_BUILD
                // Ends a running game of baseball on a server.
                GameModes.Unregister();
#endif
                // And on a client.
                BaseballMode.Stop();
                ModeSync.Shutdown();
                HockeyPlaces.Shutdown();
                ModeRunner.Remove();
                Debug.Log($"[{MOD_NAME}] Disabled.");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{MOD_NAME}] Failed to disable: {ex}");
                return false;
            }
        }
    }
}

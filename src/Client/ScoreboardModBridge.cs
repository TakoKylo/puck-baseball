#if !SERVER_BUILD
using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace PuckBaseball
{
    // The Scoreboard mod can put a board of its own at the top of the screen. Whoever has turned that on wants to see
    // that one, so ours stays away, and the inning and the pitch clock go on theirs. It knows nothing of this mod.
    internal static class ScoreboardModBridge
    {
        private const float LOOK_EVERY = 1f; // seconds. It can be turned on at any time, and builds its board anew now and then

        private static float nextLook;
        private static Func<bool> showsItsOwn;
        private static readonly Lent period = new Lent("periodLabel"), time = new Lent("timeLabel");

        public static bool IsOn { get; private set; }

        // After it has written its own. Without words it keeps those.
        public static void Tick(string title, string clock)
        {
            if (Time.unscaledTime >= nextLook)
            {
                nextLook = Time.unscaledTime + LOOK_EVERY;
                Look();
            }
            period.Write(title);
            time.Write(clock);
        }

        public static void Release()
        {
            period.GiveBack();
            time.GiveBack();
            IsOn = false;
            showsItsOwn = null;
            nextLook = 0f;
        }

        private static void Look()
        {
            try
            {
                if (showsItsOwn == null && Find("Scoreboard_ClientMod")?.GetMethod("ShouldSuppressNativeScorebug", BindingFlags.NonPublic | BindingFlags.Static) is MethodInfo asks)
                    showsItsOwn = (Func<bool>)asks.CreateDelegate(typeof(Func<bool>));
                IsOn = showsItsOwn != null && showsItsOwn();
                Type type = IsOn ? Find("CustomScoreboard.UI.CustomBroadcastScoreboard") : null;
                Object board = type != null && typeof(Object).IsAssignableFrom(type) ? Object.FindAnyObjectByType(type, FindObjectsInactive.Include) : null;
                period.Take(board);
                time.Take(board);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ScoreboardModBridge: {ex.Message}");
                Release();
                nextLook = float.MaxValue;
            }
        }

        private static Type Find(string name) => AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType(name)).LastOrDefault(type => type != null);

        // One of its labels, and what it said there
        private sealed class Lent
        {
            private readonly string field;
            private Label label;
            private string before, ours;

            public Lent(string field) => this.field = field;

            public void Take(Object board)
            {
                Label now = board != null ? AccessTools.Field(board.GetType(), field)?.GetValue(board) as Label : null;
                if (now == label) return;
                GiveBack();
                label = now;
            }

            public void Write(string text)
            {
                if (label == null) return;
                if (text != null)
                {
                    if (label.text != ours) before = label.text;
                    if (label.text != text) label.text = text;
                }
                else if (ours != null && label.text == ours) label.text = before;
                ours = text;
            }

            public void GiveBack()
            {
                Write(null);
                label = null;
            }
        }
    }
}
#endif

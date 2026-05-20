using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    // Compatibility shim for ToasterPerformance (pw.stellaric.toaster.performance).
    //
    // ToasterPerformance replaces Server_GatherSynchronizedObjectData and
    // Client_SynchronizeObjects with full-method Prefix patches (return false) that
    // inline position encoding/decoding with hardcoded 655f. This bypasses
    // NetworkBoundsPatches entirely — our transpilers on EncodeSynchronizedObject and
    // DecodeSynchronizedObjectData are applied but never called at runtime.
    //
    // Fix: transpile ToasterPerformance's own patch methods to swap 655f -> 300f.
    //
    // Load order problem: puck-baseball's OnEnable often runs before ToasterPerformance
    // loads its assembly, so AccessTools.TypeByName returns null on the first attempt.
    // We try immediately and fall back to Event_Everyone_OnLevelSpawned, by which
    // point all mods are fully initialized.
    internal static class ToasterPerformanceCompat
    {
        private const string ServerGatherType = "ToasterPerformance.PatchSyncObjects+PatchServerGather";
        private const string ClientSyncType   = "ToasterPerformance.PatchSyncObjects+PatchClientSync";

        private static Harmony _harmony;
        private static bool _applied;

        internal static void Initialize(Harmony harmony)
        {
            _harmony = harmony;

            if (TryApply())
                return;

            // Types not found yet — ToasterPerformance hasn't loaded. Retry when the
            // level spawns, by which point all mod assemblies are in the AppDomain.
            Debug.Log($"[{Plugin.MOD_NAME}] ToasterPerformanceCompat: ToasterPerformance not loaded yet, deferring to level spawn");
            EventManager.AddEventListener("Event_Everyone_OnLevelSpawned", OnLevelSpawned);
        }

        private static void OnLevelSpawned(Dictionary<string, object> _)
        {
            EventManager.RemoveEventListener("Event_Everyone_OnLevelSpawned", OnLevelSpawned);
            TryApply();
        }

        private static bool TryApply()
        {
            if (_applied) return true;

            var serverGatherT = AccessTools.TypeByName(ServerGatherType);
            var clientSyncT   = AccessTools.TypeByName(ClientSyncType);

            if (serverGatherT == null && clientSyncT == null)
                return false;

            Debug.Log($"[{Plugin.MOD_NAME}] ToasterPerformanceCompat: ToasterPerformance detected, applying precision compat");

            var transpiler = new HarmonyMethod(typeof(ToasterPerformanceCompat), nameof(Replace655Transpiler));

            // Server-side: PatchServerGather.Prefix inlines pos * 655f directly.
            if (serverGatherT != null)
            {
                var prefix = AccessTools.Method(serverGatherT, "Prefix");
                if (prefix != null)
                {
                    _harmony.Patch(prefix, transpiler: transpiler);
                    Debug.Log($"[{Plugin.MOD_NAME}] ToasterPerformanceCompat: patched PatchServerGather.Prefix");
                }
                else
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] ToasterPerformanceCompat: PatchServerGather.Prefix not found — server encode not patched");
                }
            }

            // Client-side: 655f lives in the private Decode helper. Also patch Prefix as
            // a safety net in case the JIT inlines Decode into Prefix at runtime.
            if (clientSyncT != null)
            {
                var decode = AccessTools.Method(clientSyncT, "Decode");
                if (decode != null)
                {
                    _harmony.Patch(decode, transpiler: transpiler);
                    Debug.Log($"[{Plugin.MOD_NAME}] ToasterPerformanceCompat: patched PatchClientSync.Decode");
                }
                else
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] ToasterPerformanceCompat: PatchClientSync.Decode not found — falling back to Prefix only");
                }

                var prefix = AccessTools.Method(clientSyncT, "Prefix");
                if (prefix != null)
                {
                    _harmony.Patch(prefix, transpiler: transpiler);
                    Debug.Log($"[{Plugin.MOD_NAME}] ToasterPerformanceCompat: patched PatchClientSync.Prefix");
                }
            }

            _applied = true;
            return true;
        }

        private static IEnumerable<CodeInstruction> Replace655Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Ldc_R4 && (float)instruction.operand == 655f)
                {
                    instruction.operand = 300f;
                    Debug.Log($"[{Plugin.MOD_NAME}] ToasterPerformanceCompat: replaced 655f -> 300f");
                }
                yield return instruction;
            }
        }
    }
}

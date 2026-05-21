using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    // The vanilla encoder uses 655f precision (~50m range).
    // The baseball field extends to ~61m (left field), which causes integer overflow
    // in position encoding — objects appear to "reflect" to wrong coordinates.
    // Lowering to 300f gives ~109m range at ~3.3mm resolution, which covers the full field.
    [HarmonyPatch(typeof(SynchronizedObjectManager))]
    public static class NetworkBoundsPatches
    {
        const float VANILLA_PRECISION = 655f;
        const float MODDED_PRECISION  = 300f;

        [HarmonyPatch("EncodeSynchronizedObject")]
        [HarmonyTranspiler]
        static IEnumerable<CodeInstruction> EncodeTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Ldc_R4 && (float)instruction.operand == VANILLA_PRECISION)
                {
                    instruction.operand = MODDED_PRECISION;
                    Debug.Log($"[{Plugin.MOD_NAME}] NetworkBoundsPatches: encode precision {VANILLA_PRECISION} -> {MODDED_PRECISION}");
                }
                yield return instruction;
            }
        }

        [HarmonyPatch("DecodeSynchronizedObjectData")]
        [HarmonyTranspiler]
        static IEnumerable<CodeInstruction> DecodeTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Ldc_R4 && (float)instruction.operand == VANILLA_PRECISION)
                {
                    instruction.operand = MODDED_PRECISION;
                    Debug.Log($"[{Plugin.MOD_NAME}] NetworkBoundsPatches: decode precision {VANILLA_PRECISION} -> {MODDED_PRECISION}");
                }
                yield return instruction;
            }
        }
    }

    // Raise the position-change threshold to just above the new resolution
    // so floating-point noise doesn't spam unnecessary network updates.
    [HarmonyPatch(typeof(SynchronizedObject), "Awake")]
    public static class SynchronizedObjectThresholdPatch
    {
        [HarmonyPostfix]
        static void Postfix(SynchronizedObject __instance)
        {
            var field = typeof(SynchronizedObject).GetField(
                "positionThreshold",
                BindingFlags.NonPublic | BindingFlags.Instance);

            if (field != null)
            {
                float current = (float)field.GetValue(__instance);
                if (current < 0.005f)
                    field.SetValue(__instance, 0.005f);
            }
        }
    }
}

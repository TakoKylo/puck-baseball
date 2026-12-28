using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    // The game sends positions as 16-bit numbers that cover the rink: x within 25 m of the centre,
    // y and z within 50 m. The baseball field reaches about 61 m on both axes, so out there objects
    // would stop at the edge of that range. This widens it to 100 m on every axis, at about 3 mm
    // resolution. Server and client must agree on it: see ModeSync for how they switch together.
    //
    // Packing happens in SynchronizedObjectData's constructor, whose limits are changed. Unpacking is
    // its GetPosition, which must not be patched itself: Harmony mixes up the arguments of a struct's
    // method that returns a struct, so it would give (0, 0, 0). Its callers use Unpack instead.
    [HarmonyPatch]
    public static class NetworkBoundsPatches
    {
        private const float RANGE = 100f;
        private const int LIMITS = 6; // lowest and highest, for three axes

        private static readonly MethodInfo GetPosition =
            AccessTools.Method(typeof(SynchronizedObjectData), nameof(SynchronizedObjectData.GetPosition));

        private static MethodBase Packing =>
            AccessTools.GetDeclaredConstructors(typeof(SynchronizedObjectData)).Single(c => c.GetParameters().Length == 5);

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return Packing;
            yield return AccessTools.GetDeclaredConstructors(typeof(SynchronizedObjectDecodedData)).Single(c => c.GetParameters().Length == 1);
            yield return AccessTools.Method(typeof(SynchronizedObjectClientReceiver), "BufferObjects");
            yield return AccessTools.Method(typeof(SynchronizedObjectClientReceiver), "ReceiveReliable");
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            bool packing = original.DeclaringType == typeof(SynchronizedObjectData);
            int expected = packing ? LIMITS : 1;
            int replaced = 0;
            foreach (var instruction in instructions)
            {
                // The velocities in the same constructor use 100 already.
                if (packing && instruction.opcode == OpCodes.Ldc_R4 && Mathf.Abs((float)instruction.operand) is 25f or 50f)
                {
                    instruction.operand = Mathf.Sign((float)instruction.operand) * RANGE;
                    replaced++;
                }
                else if (!packing && instruction.Calls(GetPosition))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(NetworkBoundsPatches), nameof(Unpack));
                    replaced++;
                }
                yield return instruction;
            }
            if (replaced != expected)
                Debug.LogError($"[{Plugin.MOD_NAME}] NetworkBoundsPatches: changed {replaced} places in {original.DeclaringType.Name}.{original.Name}, expected {expected}; positions will be wrong");
        }

        public static Vector3 Unpack(ref SynchronizedObjectData data) => new Vector3(
            NetworkUtils.DecompressShortToFloat(data.X, -RANGE, RANGE),
            NetworkUtils.DecompressShortToFloat(data.Y, -RANGE, RANGE),
            NetworkUtils.DecompressShortToFloat(data.Z, -RANGE, RANGE));
    }
}

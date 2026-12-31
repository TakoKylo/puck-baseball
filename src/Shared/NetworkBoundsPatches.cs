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
    //
    // CompetitiveAdjustments changes the same places when it makes the arena larger, with limits that
    // are too small for the field. So ours always come after its own, also if it does that during
    // baseball, and they are found by what they are for: its calls are there then, not the game's numbers.
    // Older versions of this mod left the limits to it, so a client of such a server has to as well.
    [HarmonyPatch]
    public static class NetworkBoundsPatches
    {
        private const float RANGE = 100f;
        private const int AXES = 3;
        private const string OTHER_RANGE = "compadjust.syncrange"; // CompetitiveAdjustments' name for its patches of these

        private static readonly MethodInfo Compress =
            AccessTools.Method(typeof(NetworkUtils), nameof(NetworkUtils.CompressFloatToShort));

        private static readonly MethodInfo GetPosition =
            AccessTools.Method(typeof(SynchronizedObjectData), nameof(SynchronizedObjectData.GetPosition));

        private static readonly FieldInfo[] Axes = new[] { nameof(SynchronizedObjectData.X), nameof(SynchronizedObjectData.Y), nameof(SynchronizedObjectData.Z) }
            .Select(axis => AccessTools.Field(typeof(SynchronizedObjectData), axis)).ToArray();

        // Whether that mod has its limits in the packing: an older client reads everybody's position with those.
        public static bool InLargerArena { get; private set; }

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.GetDeclaredConstructors(typeof(SynchronizedObjectData)).Single(c => c.GetParameters().Length == 5);
            yield return AccessTools.GetDeclaredConstructors(typeof(SynchronizedObjectDecodedData)).Single(c => c.GetParameters().Length == 1);
            yield return AccessTools.Method(typeof(SynchronizedObjectClientReceiver), "BufferObjects");
            yield return AccessTools.Method(typeof(SynchronizedObjectClientReceiver), "ReceiveReliable");
        }

        [HarmonyAfter(OTHER_RANGE)]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var codes = instructions.ToList();
            bool packing = original.DeclaringType == typeof(SynchronizedObjectData);
            int expected = packing ? AXES : 1;
            int replaced = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (packing && IsPacked(codes, i))
                {
                    InLargerArena = codes[i - 2].opcode == OpCodes.Call;
                    Set(codes[i - 2], OpCodes.Ldc_R4, -RANGE);
                    Set(codes[i - 1], OpCodes.Ldc_R4, RANGE);
                    replaced++;
                }
                else if (!packing && IsUnpacked(codes[i], out bool anotherMods))
                {
                    if (!anotherMods || ModeSync.ServerHasOwnRange)
                        Set(codes[i], OpCodes.Call, AccessTools.Method(typeof(NetworkBoundsPatches), nameof(Unpack)));
                    replaced++;
                }
            }
            if (replaced != expected)
                Debug.LogError($"[{Plugin.MOD_NAME}] NetworkBoundsPatches: changed {replaced} places in {original.DeclaringType.Name}.{original.Name}, expected {expected}; positions will be wrong");
            return codes;
        }

        // An axis of the position: its lowest and highest value, the packing, and X, Y or Z to keep it in.
        private static bool IsPacked(List<CodeInstruction> codes, int i) =>
            i >= 2 && i + 1 < codes.Count && codes[i].Calls(Compress)
            && codes[i + 1].opcode == OpCodes.Stfld && Axes.Contains(codes[i + 1].operand as FieldInfo)
            && IsLimit(codes[i - 2]) && IsLimit(codes[i - 1]);

        // The game has a number there, another mod may ask a method of its own.
        private static bool IsLimit(CodeInstruction code) =>
            code.opcode == OpCodes.Ldc_R4
            || code.opcode == OpCodes.Call && code.operand is MethodInfo method
                && method.IsStatic && method.ReturnType == typeof(float) && method.GetParameters().Length == 0;

        // The game's GetPosition, or a method another mod uses in its place.
        private static bool IsUnpacked(CodeInstruction code, out bool anotherMods)
        {
            anotherMods = false;
            if (code.Calls(GetPosition)) return true;
            if (code.opcode != OpCodes.Call || !(code.operand is MethodInfo method) || !method.IsStatic || method.ReturnType != typeof(Vector3)) return false;

            var parameters = method.GetParameters();
            return anotherMods = parameters.Length == 1 && parameters[0].ParameterType == typeof(SynchronizedObjectData).MakeByRefType();
        }

        private static void Set(CodeInstruction code, OpCode opcode, object operand)
        {
            code.opcode = opcode;
            code.operand = operand;
        }

        public static Vector3 Unpack(ref SynchronizedObjectData data) => new Vector3(
            NetworkUtils.DecompressShortToFloat(data.X, -RANGE, RANGE),
            NetworkUtils.DecompressShortToFloat(data.Y, -RANGE, RANGE),
            NetworkUtils.DecompressShortToFloat(data.Z, -RANGE, RANGE));
    }
}

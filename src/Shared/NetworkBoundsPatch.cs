using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PuckBaseball
{
    // Extends Puck's network position quantisation so the baseball field
    // (which reaches ~61 m in LF) doesn't wrap at the vanilla ±50 m limit
    // while keeping vanilla 1.5 mm precision.
    //
    // Vanilla Puck quantises positions through SynchronizedObjectManager:
    //     short encoded = (short)(position * 655f);
    // shorts are signed 16-bit so the maximum representable position is
    //     32767 / 655 ≈ 50 m
    // Previous approach: drop 655f to ~300f, doubling the range to ~109 m
    // at the cost of 3.3 mm jitter per object. The chunked approach below
    // keeps 655f (1.5 mm grid) and uses per-object chunk offsets so the
    // wire value never overflows.
    //
    // We Harmony-prefix both EncodeSynchronizedObject and
    // DecodeSynchronizedObjectData, write our own quantisation into
    // __result, and return false to skip the original body entirely. Our
    // prefix calls ChunkRegistry's axis helpers, which subtract / add a
    // per-object chunk offset before / after the 16-bit clamp.
    //
    // CompetitiveAdjustments coexistence: that mod transpiles the same two
    // methods to swap 655f for its own field. Because our prefix returns
    // false, the (transpiled) original body never executes — their IL
    // changes become inert. We still mirror our chosen precision into
    // their DashFallMod.ArenaBoundsHelper.ActivePrecision field so any
    // unrelated code in their mod that reads the constant stays consistent.
    public static class NetworkBoundsPatch
    {
        private const float VANILLA_PRECISION = 655f;

        public static bool ChunksEnabled => ChunkRegistry.ChunksActive;

        private static Harmony _harmony;
        private static bool _patched;

        private static FieldInfo _compAdjustPrecisionField;
        private static bool _compAdjustLookupDone;

        // ── Public API ────────────────────────────────────────────────────

        // Install the Harmony prefixes. Safe to call repeatedly. Runs on both
        // server and client because encode/decode share a single implementation —
        // if either side uses a different quantiser, every networked position
        // would decode at the wrong scale or offset.
        public static void EnsurePatched()
        {
            if (_patched) return;

            try
            {
                if (_harmony == null)
                    _harmony = new Harmony("com.puck.puck-baseball.networkbounds");

                var encode = AccessTools.Method(typeof(SynchronizedObjectManager), "EncodeSynchronizedObject");
                var decode = AccessTools.Method(typeof(SynchronizedObjectManager), "DecodeSynchronizedObjectData");

                if (encode == null || decode == null)
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] NetworkBoundsPatch: could not find SynchronizedObjectManager encode/decode methods — chunked sync disabled.");
                    return;
                }

                _harmony.Patch(encode,
                    prefix: new HarmonyMethod(typeof(NetworkBoundsPatch), nameof(EncodePrefix)));
                _harmony.Patch(decode,
                    prefix: new HarmonyMethod(typeof(NetworkBoundsPatch), nameof(DecodePrefix)));

                _patched = true;
                Debug.Log($"[{Plugin.MOD_NAME}] NetworkBoundsPatch: full-replacement prefixes installed on EncodeSynchronizedObject / DecodeSynchronizedObjectData.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] NetworkBoundsPatch: failed to apply: {ex.Message}");
            }
        }

        // Activate chunked sync mode. Precision stays at 655 (the chunked
        // mode's whole purpose is to keep vanilla precision), per-object
        // offsets become live, and the server-side hysteresis sweep starts
        // announcing chunk changes. Idempotent.
        public static void EnableChunkedPrecision()
        {
            EnsurePatched();

            ChunkRegistry.ActivePrecision = VANILLA_PRECISION;
            ChunkRegistry.ChunksActive = true;
            MirrorIntoCompAdjust(VANILLA_PRECISION);

            ChunkSyncServer.Enable();
            ChunkSyncClient.Enable();

            Debug.Log($"[{Plugin.MOD_NAME}] Chunked network sync ACTIVE — precision {VANILLA_PRECISION} (1.5 mm grid), unlimited range.");
        }

        // Full teardown — unpatches Harmony and clears all state.
        public static void Disable()
        {
            ChunkSyncServer.Disable();
            ChunkSyncClient.Disable();
            ChunkRegistry.ChunksActive = false;
            ChunkRegistry.Clear();
            ChunkRegistry.ActivePrecision = VANILLA_PRECISION;
            MirrorIntoCompAdjust(VANILLA_PRECISION);

            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning($"[{Plugin.MOD_NAME}] NetworkBoundsPatch UnpatchSelf failed: {ex.Message}"); }
                _harmony = null;
            }

            _patched = false;
            Debug.Log($"[{Plugin.MOD_NAME}] NetworkBoundsPatch fully disabled.");
        }

        // ── Harmony prefixes — full-replacement encode / decode ──────────

        // ReSharper disable once UnusedMember.Global
        public static bool EncodePrefix(
            ulong networkObjectId,
            Vector3 position,
            Quaternion rotation,
            ref System.ValueTuple<ushort, short[], short[]> __result)
        {
            ushort id = (ushort)networkObjectId;

            short rx = (short)(rotation.x * 32767f);
            short ry = (short)(rotation.y * 32767f);
            short rz = (short)(rotation.z * 32767f);
            short rw = (short)(rotation.w * 32767f);

            short px = ChunkRegistry.EncodeX(position.x, id);
            short py = ChunkRegistry.EncodeY(position.y);
            short pz = ChunkRegistry.EncodeZ(position.z, id);

            __result = new System.ValueTuple<ushort, short[], short[]>(
                id,
                new short[] { px, py, pz },
                new short[] { rx, ry, rz, rw });

            return false; // skip the original (possibly transpiled) body
        }

        // ReSharper disable once UnusedMember.Global
        public static bool DecodePrefix(
            SynchronizedObjectData synchronizedObjectData,
            ref System.ValueTuple<ushort, Vector3, Quaternion> __result)
        {
            ushort id = synchronizedObjectData.NetworkObjectId;

            float rx = synchronizedObjectData.Rx / 32767f;
            float ry = synchronizedObjectData.Ry / 32767f;
            float rz = synchronizedObjectData.Rz / 32767f;
            float rw = synchronizedObjectData.Rw / 32767f;

            float px = ChunkRegistry.DecodeX(synchronizedObjectData.X, id);
            float py = ChunkRegistry.DecodeY(synchronizedObjectData.Y);
            float pz = ChunkRegistry.DecodeZ(synchronizedObjectData.Z, id);

            __result = new System.ValueTuple<ushort, Vector3, Quaternion>(
                id,
                new Vector3(px, py, pz),
                new Quaternion(rx, ry, rz, rw));

            return false;
        }

        // ── CompetitiveAdjustments interop ────────────────────────────────

        private static void MirrorIntoCompAdjust(float value)
        {
            ResolveCompAdjustField();
            if (_compAdjustPrecisionField == null) return;

            try
            {
                _compAdjustPrecisionField.SetValue(null, value);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] NetworkBoundsPatch: failed to mirror precision into CompetitiveAdjustments: {ex.Message}");
            }
        }

        private static void ResolveCompAdjustField()
        {
            if (_compAdjustLookupDone) return;
            _compAdjustLookupDone = true;

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t;
                try { t = asm.GetType("DashFallMod.ArenaBoundsHelper", false); }
                catch { continue; }

                if (t == null) continue;
                _compAdjustPrecisionField = t.GetField(
                    "ActivePrecision",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (_compAdjustPrecisionField != null)
                {
                    Debug.Log($"[{Plugin.MOD_NAME}] NetworkBoundsPatch: detected CompetitiveAdjustments — will keep its precision in sync.");
                    return;
                }
            }
        }
    }
}

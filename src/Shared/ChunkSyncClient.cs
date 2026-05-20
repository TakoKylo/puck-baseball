using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Client-side half of the chunked-position sync system.
    //
    // Responsibilities:
    //   1. Receive baseball:Chunks reliable messages and apply them to the
    //      ChunkRegistry. Single updates carry a future switch tickId so
    //      the offset doesn't take effect mid-handoff; bulk snapshots (sent
    //      on late join) carry the instant-apply sentinel and overwrite
    //      Current directly.
    //   2. Stash the incoming RPC's tickId on ChunkRegistry.CurrentDecodeTickId
    //      before the original RPC body runs the decode loop.
    //   3. Reject-filter incoming positions whose decoded delta from the
    //      last-known position exceeds the chunk size — safety net for the
    //      rare cross-channel race where an unreliable position packet beats
    //      a reliable chunk announce. At most MaxConsecutiveDrops packets
    //      are dropped before we accept anyway, so legitimate teleports
    //      recover within ~50 ms.
    public static class ChunkSyncClient
    {
        private const float RejectThresholdMeters = 16f;
        private const int MaxConsecutiveDrops = 5;

        private const string HarmonyId = "com.puck.puck-baseball.chunksync.client";

        private static Harmony _harmony;
        private static bool _enabled;
        private static bool _cmmRegistered;

        private struct FilterState
        {
            public Vector3 LastDecoded;
            public int     ConsecutiveDrops;
            public bool    Initialized;
        }
        private static readonly Dictionary<ushort, FilterState> _filter
            = new Dictionary<ushort, FilterState>();

        // ── Lifecycle ─────────────────────────────────────────────────────

        public static void Enable()
        {
            if (_enabled) return;
            _enabled = true;
            _filter.Clear();

            try
            {
                if (_harmony == null) _harmony = new Harmony(HarmonyId);

                var rpc = AccessTools.Method(typeof(SynchronizedObjectManager), "Server_SynchronizeObjectsRpc");
                if (rpc != null)
                    _harmony.Patch(rpc, prefix: new HarmonyMethod(typeof(ChunkSyncClient), nameof(RpcPrefix)));
                else
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncClient: Server_SynchronizeObjectsRpc not found — tickId stash disabled.");

                var tick   = AccessTools.Method(typeof(SynchronizedObject), "OnClientTick");
                var smooth = AccessTools.Method(typeof(SynchronizedObject), "OnClientSmoothTick");
                if (tick != null)
                    _harmony.Patch(tick,   prefix: new HarmonyMethod(typeof(ChunkSyncClient), nameof(OnClientTickPrefix)));
                if (smooth != null)
                    _harmony.Patch(smooth, prefix: new HarmonyMethod(typeof(ChunkSyncClient), nameof(OnClientSmoothTickPrefix)));

                EventManager.AddEventListener("Event_Everyone_OnSynchronizedObjectDespawned", OnDespawnedEvent);
                EventManager.AddEventListener("Event_Everyone_OnLevelSpawned", OnLevelStarted);

                EnsureCmmHandlerRegistered();

                Debug.Log($"[{Plugin.MOD_NAME}] ChunkSyncClient enabled (filter threshold {RejectThresholdMeters} m, max {MaxConsecutiveDrops} consecutive drops).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncClient patch install failed: {ex.Message}");
            }
        }

        public static void Disable()
        {
            if (!_enabled) return;
            _enabled = false;
            _filter.Clear();

            try
            {
                EventManager.RemoveEventListener("Event_Everyone_OnSynchronizedObjectDespawned", OnDespawnedEvent);
                EventManager.RemoveEventListener("Event_Everyone_OnLevelSpawned", OnLevelStarted);
            }
            catch { }

            UnregisterCmmHandler();

            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncClient UnpatchSelf failed: {ex.Message}"); }
                _harmony = null;
            }
        }

        private static void OnLevelStarted(Dictionary<string, object> _)
        {
            EnsureCmmHandlerRegistered();
        }

        private static void EnsureCmmHandlerRegistered()
        {
            if (_cmmRegistered) return;
            var cmm = NetworkManager.Singleton?.CustomMessagingManager;
            if (cmm == null) return;

            try
            {
                cmm.RegisterNamedMessageHandler(ChunkSyncServer.CmmName, OnChunkMessage);
                _cmmRegistered = true;
                Debug.Log($"[{Plugin.MOD_NAME}] ChunkSyncClient: CMM handler registered for '{ChunkSyncServer.CmmName}'.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncClient: CMM register failed: {ex.Message}");
            }
        }

        private static void UnregisterCmmHandler()
        {
            if (!_cmmRegistered) return;
            try
            {
                NetworkManager.Singleton?.CustomMessagingManager
                    ?.UnregisterNamedMessageHandler(ChunkSyncServer.CmmName);
            }
            catch { }
            _cmmRegistered = false;
        }

        private static void OnDespawnedEvent(Dictionary<string, object> msg)
        {
            if (!(msg["synchronizedObject"] is SynchronizedObject obj)) return;
            _filter.Remove((ushort)obj.NetworkObjectId);
        }

        // ── CMM message handler ───────────────────────────────────────────
        // Wire format:
        //   byte type    (0 = single, 1 = bulk)
        //   single:  ushort id, sbyte cx, sbyte cz, ushort switchTickId
        //   bulk:    ushort count, then count × { ushort id, sbyte cx, sbyte cz, ushort switchTickId }
        // switchTickId == ChunkRegistry.NoSwitchTickId (0xFFFF) means "apply
        // immediately" — used by the late-join bulk and the spawn initial
        // state broadcast.

        public static void OnChunkMessage(ulong senderId, FastBufferReader reader)
        {
            // Host doesn't receive its own CMM broadcasts — server-side code
            // (ChunkSyncServer) already updates the registry for us.
            if (NetworkManager.Singleton?.IsServer == true) return;

            try
            {
                reader.ReadValueSafe(out byte type);
                if (type == 0)
                {
                    ReadSingle(reader);
                }
                else if (type == 1)
                {
                    reader.ReadValueSafe(out ushort count);
                    for (int i = 0; i < count; i++)
                        ReadSingle(reader);
                    Debug.Log($"[{Plugin.MOD_NAME}] ChunkSyncClient: applied bulk snapshot ({count} slots).");
                }
                else
                {
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncClient: unknown baseball:Chunks type {type}.");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncClient.OnChunkMessage decode failed: {ex.Message}");
            }
        }

        private static void ReadSingle(FastBufferReader reader)
        {
            reader.ReadValueSafe(out ushort id);
            reader.ReadValueSafe(out sbyte  cx);
            reader.ReadValueSafe(out sbyte  cz);
            reader.ReadValueSafe(out ushort switchTick);
            var chunk = new ChunkCoord(cx, cz);
            ChunkRegistry.ApplyAnnounce(id, chunk, switchTick);
            SeedFilterBaseline(id, chunk);
        }

        private static void SeedFilterBaseline(ushort id, ChunkCoord chunk)
        {
            if (_filter.TryGetValue(id, out var s) && s.Initialized) return;
            s.LastDecoded = new Vector3(
                chunk.X * ChunkRegistry.ChunkSizeMeters,
                0f,
                chunk.Z * ChunkRegistry.ChunkSizeMeters);
            s.Initialized = true;
            s.ConsecutiveDrops = 0;
            _filter[id] = s;
        }

        // ── Harmony patches ───────────────────────────────────────────────

        // ReSharper disable once UnusedMember.Global
        public static void RpcPrefix(ushort tickId)
        {
            ChunkRegistry.CurrentDecodeTickId = tickId;
        }

        // ReSharper disable once UnusedMember.Global
        public static void OnClientTickPrefix(SynchronizedObject __instance, ref Vector3 position)
        {
            if (!_enabled || __instance == null) return;
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer) return;

            FilterAndPossiblyReplace(__instance, ref position);
        }

        // ReSharper disable once UnusedMember.Global
        public static void OnClientSmoothTickPrefix(SynchronizedObject __instance, ref Vector3 position)
        {
            if (!_enabled || __instance == null) return;
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer) return;

            FilterAndPossiblyReplace(__instance, ref position);
        }

        private static void FilterAndPossiblyReplace(SynchronizedObject obj, ref Vector3 position)
        {
            ushort id = (ushort)obj.NetworkObjectId;

            // Case 1: chunks active but no slot yet — refuse to update.
            if (ChunkRegistry.ChunksActive && !ChunkRegistry.TryGet(id, out _))
            {
                position = obj.transform.position;
                return;
            }

            _filter.TryGetValue(id, out var s);

            if (!s.Initialized)
            {
                s.LastDecoded = position;
                s.Initialized = true;
                s.ConsecutiveDrops = 0;
                _filter[id] = s;
                return;
            }

            float dx = Mathf.Abs(position.x - s.LastDecoded.x);
            float dz = Mathf.Abs(position.z - s.LastDecoded.z);

            if ((dx > RejectThresholdMeters || dz > RejectThresholdMeters)
                && s.ConsecutiveDrops < MaxConsecutiveDrops)
            {
                position = s.LastDecoded;
                s.ConsecutiveDrops++;
                _filter[id] = s;
                return;
            }

            s.LastDecoded = position;
            s.ConsecutiveDrops = 0;
            _filter[id] = s;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckBaseball
{
    // Server-side half of the chunked-position sync system. Tracks every
    // SynchronizedObject's world position and, when one crosses a per-axis
    // hysteresis threshold, announces a deferred chunk switch to all clients
    // via the baseball:Chunks CMM reliable message.
    //
    // Hysteresis tuning:
    //   - FlipOutMeters = 20 m. Object must be more than 20 m from its current
    //     chunk's center to trip a new pending switch. Chunk size is 32 m so
    //     chunk-center is 16 m from any wall — there's an 8 m deadband
    //     (12 m..20 m on either side) where neither chunk triggers a flip.
    //     No oscillation under realistic skate/runner motion.
    //   - DeferTicks = 50 ticks (~500 ms @ 100 Hz). Gives the reliable
    //     announce that much time to land before the first packet encoded
    //     with the new chunk goes out. Server keeps encoding with the OLD
    //     chunk for those 50 ticks, so the object's distance from the old
    //     chunk center can grow to 20 m + ~5 m drift = ~25 m, still well
    //     inside the ±50 m wire range.
    public static class ChunkSyncServer
    {
        public const string CmmName = "baseball:Chunks";

        private const float FlipOutMeters = 20f;
        private const int DeferTicks = 50;

        private const string HarmonyId = "com.puck.puck-baseball.chunksync.server";

        private static Harmony _harmony;
        private static bool _enabled;
        private static readonly List<SynchronizedObject> _tracked = new List<SynchronizedObject>();

        private static FieldInfo _serverTickIdField;

        // ── Lifecycle ─────────────────────────────────────────────────────

        public static void Enable()
        {
            if (_enabled) return;
            if (NetworkManager.Singleton?.IsServer != true)
            {
                Debug.Log($"[{Plugin.MOD_NAME}] ChunkSyncServer.Enable: not the server, skipping.");
                return;
            }

            _enabled = true;

            EventManager.AddEventListener("Event_Everyone_OnSynchronizedObjectSpawned", OnSpawnedEvent);
            EventManager.AddEventListener("Event_Everyone_OnSynchronizedObjectDespawned", OnDespawnedEvent);

            // Catch already-spawned synchronized objects via the manager's
            // private list — simpler than re-deriving it.
            var mgr = NetworkBehaviourSingleton<SynchronizedObjectManager>.Instance;
            if (mgr != null)
            {
                var listField = AccessTools.Field(typeof(SynchronizedObjectManager), "synchronizedObjects");
                if (listField?.GetValue(mgr) is System.Collections.IEnumerable list)
                {
                    foreach (var item in list)
                        if (item is SynchronizedObject so && !_tracked.Contains(so))
                        {
                            _tracked.Add(so);
                            InitializeSlotFor(so);
                        }
                }
            }

            _serverTickIdField = AccessTools.Field(typeof(SynchronizedObjectManager), "serverLastSentTickId");

            try
            {
                if (_harmony == null) _harmony = new Harmony(HarmonyId);

                var gather = AccessTools.Method(typeof(SynchronizedObjectManager), "Server_GatherSynchronizedObjectData");
                if (gather != null)
                    _harmony.Patch(gather, prefix: new HarmonyMethod(typeof(ChunkSyncServer), nameof(GatherPrefix)));
                else
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncServer: Server_GatherSynchronizedObjectData not found — hysteresis sweep disabled.");

                var forceSync = AccessTools.Method(typeof(SynchronizedObjectManager), "Server_ForceSynchronizeClientId");
                if (forceSync != null)
                    _harmony.Patch(forceSync, prefix: new HarmonyMethod(typeof(ChunkSyncServer), nameof(ForceSyncPrefix)));
                else
                    Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncServer: Server_ForceSynchronizeClientId not found — late-join snapshot disabled.");

                Debug.Log($"[{Plugin.MOD_NAME}] ChunkSyncServer enabled ({_tracked.Count} already-spawned objects).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncServer patch install failed: {ex.Message}");
            }
        }

        public static void Disable()
        {
            if (!_enabled) return;
            _enabled = false;

            try
            {
                EventManager.RemoveEventListener("Event_Everyone_OnSynchronizedObjectSpawned", OnSpawnedEvent);
                EventManager.RemoveEventListener("Event_Everyone_OnSynchronizedObjectDespawned", OnDespawnedEvent);
            }
            catch { }
            _tracked.Clear();

            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncServer UnpatchSelf failed: {ex.Message}"); }
                _harmony = null;
            }
        }

        // ── Spawn / despawn — keep the tracked list in sync with the game ──

        private static void OnSpawnedEvent(Dictionary<string, object> msg)
        {
            if (!_enabled) return;
            if (!(msg["synchronizedObject"] is SynchronizedObject obj)) return;
            if (_tracked.Contains(obj)) return;
            _tracked.Add(obj);
            InitializeSlotFor(obj);
        }

        private static void OnDespawnedEvent(Dictionary<string, object> msg)
        {
            if (!_enabled) return;
            if (!(msg["synchronizedObject"] is SynchronizedObject obj)) return;
            _tracked.Remove(obj);
            ChunkRegistry.Remove((ushort)obj.NetworkObjectId);
        }

        private static void InitializeSlotFor(SynchronizedObject obj)
        {
            ushort id = (ushort)obj.NetworkObjectId;
            ChunkCoord chunk = WorldToChunk(obj.transform.position);
            ChunkRegistry.ApplyAnnounce(id, chunk, ChunkRegistry.NoSwitchTickId);
            BroadcastInstant(id, chunk);
        }

        // ── Per-tick hysteresis sweep ─────────────────────────────────────
        // Runs AFTER Server_ServerTick incremented serverLastSentTickId, but
        // BEFORE the gather encodes any object.
        //   1. Stash the current tick id for encode helpers to read.
        //   2. For each tracked object, check hysteresis vs. its slot's
        //      resolved chunk at the current tick id.
        //   3. If hysteresis trips, schedule a new pending switch and
        //      broadcast the announce.

        // ReSharper disable once UnusedMember.Global
        public static void GatherPrefix()
        {
            if (!_enabled) return;

            ushort tick = GetCurrentTickId();
            ChunkRegistry.CurrentEncodeTickId = tick;

            for (int i = _tracked.Count - 1; i >= 0; i--)
            {
                var obj = _tracked[i];
                if (obj == null)
                {
                    _tracked.RemoveAt(i);
                    continue;
                }

                ushort id = (ushort)obj.NetworkObjectId;
                Vector3 worldPos = obj.transform.position;

                if (!ChunkRegistry.TryGet(id, out var slot))
                {
                    InitializeSlotFor(obj);
                    continue;
                }

                ChunkCoord active = slot.ResolveAt(tick);
                ChunkCoord target = HysteresisCheck(worldPos, active);

                if (target == active) continue;
                if (slot.HasPending && slot.Pending == target && !TickGE(tick, slot.PendingTickId)) continue;

                ushort switchTick = (ushort)((tick + DeferTicks) % ushort.MaxValue);
                ChunkRegistry.ApplyAnnounce(id, target, switchTick);
                BroadcastSwitch(id, target, switchTick);
            }
        }

        // ── Late-join snapshot ────────────────────────────────────────────
        // Fired when a client finishes scene sync. We push the full chunk
        // table to the joining client; the reliable channel guarantees
        // delivery, and the client-side reject filter covers the ~RTT window
        // where unreliable position packets may decode wrong.

        // ReSharper disable once UnusedMember.Global
        public static void ForceSyncPrefix(ulong clientId)
        {
            if (!_enabled) return;
            if (ChunkRegistry.Count == 0) return;

            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;
            if (nm.IsHost && clientId == nm.LocalClientId) return;

            try
            {
                int est = 3 + ChunkRegistry.Count * 6 + 64;
                var writer = new FastBufferWriter(est, Allocator.Temp, est * 4);
                try
                {
                    writer.WriteValueSafe((byte)1); // bulk marker
                    writer.WriteValueSafe((ushort)ChunkRegistry.Count);
                    foreach (var kvp in ChunkRegistry.Snapshot())
                    {
                        writer.WriteValueSafe(kvp.Key);
                        writer.WriteValueSafe(kvp.Value.Current.X);
                        writer.WriteValueSafe(kvp.Value.Current.Z);
                        writer.WriteValueSafe(ChunkRegistry.NoSwitchTickId);
                    }
                    cmm.SendNamedMessage(CmmName, clientId, writer, NetworkDelivery.Reliable);
                }
                finally { writer.Dispose(); }
                Debug.Log($"[{Plugin.MOD_NAME}] ChunkSyncServer: sent bulk snapshot ({ChunkRegistry.Count} slots) to client {clientId}.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncServer.ForceSync failed: {ex.Message}");
            }
        }

        // ── CMM senders ───────────────────────────────────────────────────

        private static void BroadcastInstant(ushort id, ChunkCoord chunk)
        {
            BroadcastSingle(id, chunk, ChunkRegistry.NoSwitchTickId);
        }

        private static void BroadcastSwitch(ushort id, ChunkCoord chunk, ushort switchTickId)
        {
            BroadcastSingle(id, chunk, switchTickId);
        }

        private static void BroadcastSingle(ushort id, ChunkCoord chunk, ushort switchTickId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            int remote = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remote <= 0) return;

            try
            {
                var writer = new FastBufferWriter(8, Allocator.Temp, 32);
                try
                {
                    writer.WriteValueSafe((byte)0); // single
                    writer.WriteValueSafe(id);
                    writer.WriteValueSafe(chunk.X);
                    writer.WriteValueSafe(chunk.Z);
                    writer.WriteValueSafe(switchTickId);
                    cmm.SendNamedMessageToAll(CmmName, writer, NetworkDelivery.Reliable);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Plugin.MOD_NAME}] ChunkSyncServer.BroadcastSingle failed: {ex.Message}");
            }
        }

        // ── Math helpers ──────────────────────────────────────────────────

        private static ChunkCoord WorldToChunk(Vector3 pos)
        {
            int cx = Mathf.RoundToInt(pos.x / ChunkRegistry.ChunkSizeMeters);
            int cz = Mathf.RoundToInt(pos.z / ChunkRegistry.ChunkSizeMeters);
            cx = Mathf.Clamp(cx, sbyte.MinValue, sbyte.MaxValue);
            cz = Mathf.Clamp(cz, sbyte.MinValue, sbyte.MaxValue);
            return new ChunkCoord((sbyte)cx, (sbyte)cz);
        }

        private static ChunkCoord HysteresisCheck(Vector3 worldPos, ChunkCoord current)
        {
            float cx = current.X * ChunkRegistry.ChunkSizeMeters;
            float cz = current.Z * ChunkRegistry.ChunkSizeMeters;
            float dx = worldPos.x - cx;
            float dz = worldPos.z - cz;

            int nx = current.X;
            int nz = current.Z;
            if      (dx >  FlipOutMeters) nx = Mathf.Clamp(current.X + 1, sbyte.MinValue, sbyte.MaxValue);
            else if (dx < -FlipOutMeters) nx = Mathf.Clamp(current.X - 1, sbyte.MinValue, sbyte.MaxValue);
            if      (dz >  FlipOutMeters) nz = Mathf.Clamp(current.Z + 1, sbyte.MinValue, sbyte.MaxValue);
            else if (dz < -FlipOutMeters) nz = Mathf.Clamp(current.Z - 1, sbyte.MinValue, sbyte.MaxValue);
            return new ChunkCoord((sbyte)nx, (sbyte)nz);
        }

        private static ushort GetCurrentTickId()
        {
            var mgr = NetworkBehaviourSingleton<SynchronizedObjectManager>.Instance;
            if (mgr == null || _serverTickIdField == null) return 0;
            try { return (ushort)_serverTickIdField.GetValue(mgr); }
            catch { return 0; }
        }

        private static bool TickGE(ushort a, ushort b) => (ushort)(a - b) < 32768;
    }
}

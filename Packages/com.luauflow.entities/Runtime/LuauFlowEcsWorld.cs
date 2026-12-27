// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using LuauFlow.ECS;
using LuauFlow.Protocol;
using LuauFlow.Runtime;
using LuauFlow.Unity.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine;

namespace LuauFlow.Unity.Entities
{
    public struct LuauFlowPendingSpawn : IComponentData
    {
        public FixedString128Bytes ScriptName;
        public uint Flags, RuntimeKey;
        public int ExecutorIndex;
    }
    public struct LuauFlowEntityId : IComponentData
    {
        public LfHandle Value;
        public uint RuntimeKey;
        public ulong RuntimeId;
    }
    public struct LuauFlowCleanup : ICleanupComponentData
    {
        public LfHandle Value;
        public ulong RuntimeId;
        public LuauFlowPendingSpawn Registration;
    }

    // Flat command plus a slice of a frame-owned NativeList. Never contains a borrowed pointer.
    public struct IntentCommand
    {
        public EcsEntityKey Key;
        public uint Sequence, Token;
        public LfHandle Target, PayloadTarget;
        public ushort MessageId;
        public int Offset, Size;
        public LuauFlowActionTicket Ticket;
    }

    public sealed class LuauFlowEcsWorld : IEcsEntityKeyMap, IEcsIntentBatchExecutor, IDisposable
    {
        private static readonly SortedList<uint, LuauFlowEcsWorld> Worlds = new();
        public static LuauFlowEcsWorld Active => Worlds.TryGetValue(0, out var value) ? value : null;
        public static LuauFlowEcsWorld Find(EntityManager manager, uint key) =>
            Worlds.TryGetValue(key, out var value) && value.Manager.Equals(manager) ? value : null;
        internal static int Count => Worlds.Count;
        internal static LuauFlowEcsWorld At(int i) => Worlds.Values[i];
        public uint RuntimeKey { get; }
        public LuauFlowRuntime Runtime => _runtime;
        public readonly LuauFlowEcsHost Host;
        public readonly EntityManager Manager;
        public NativeList<IntentCommand> Commands;
        public NativeList<byte> Payloads;
        private byte[] _payloadBytes;
        private int _usedBytes;
        public NativeQueue<EcsReceiptCandidate> Receipts;
        public uint Frame { get; internal set; }
        public int Accepted, Dropped, RefusedSpawns;
        public int BindingCount => _bindings.Count;
        public long LastDrainTicks, LastAllocated, LastWaitTicks;
        // Optional cumulative byte counter for verification. No dependency on a profiling backend.
        public Func<long> AllocationCounter { get; set; }
        internal long AllocationStart;
        private readonly Dictionary<EcsEntityKey, LfHandle> _bindings;
        private readonly ushort[] _intents;
        private JobHandle _dependencies;
        private ComponentLookup<LuauFlowEntityId> _receiptIds;
        private bool _draining;
        private bool _disposed;
        private readonly LuauFlowRuntime _runtime;
        private readonly Func<uint,double,LfStepStatus> _drive;
        internal bool Running => !_disposed && _runtime.State == LfRuntimeState.Running;
#if UNITY_EDITOR
        private readonly LuauFlowWorldContext _world;
        // Only the Step system may resume. Cleanup, spawn and receipt drain
        // must still see Running == false for the suspended logical frame.
        internal bool ResumePending => !_disposed && _world.Current == _runtime && _world.DebugResumePending;
#endif
        internal LfStepStatus Advance(double dt)
        {
            ulong id = _runtime.RuntimeId;
            var result = _drive(Frame + 1, dt);
            if (result == LfStepStatus.Ok && Running && _runtime.RuntimeId == id) ++Frame;
            return result;
        }

        public LuauFlowEcsWorld(LuauFlowRuntime runtime, EntityManager manager, ushort[] supported, int capacity = 4096)
        {
            var world = LuauFlowWorld.ContextFor(runtime);
            RuntimeKey = world.RuntimeKey;
#if UNITY_EDITOR
            _world = world;
#endif
            if (Worlds.ContainsKey(RuntimeKey) || runtime.DriverMode != LuauFlowStepDriverMode.EcsSystemGroup)
                throw new InvalidOperationException("Expected one ECS bridge for this runtime");
            _runtime = runtime;
            _drive = LuauFlowWorld.ClaimDriver(runtime);
            Manager = manager;
            _bindings = new Dictionary<EcsEntityKey,LfHandle>(capacity);
            _intents = supported;
            Host = new LuauFlowEcsHost(runtime, this, this);
            Commands = new NativeList<IntentCommand>(capacity, Allocator.Persistent);
            _payloadBytes = new byte[capacity * 32];
            Payloads = new NativeList<byte>(_payloadBytes.Length, Allocator.Persistent);
            Receipts = new NativeQueue<EcsReceiptCandidate>(Allocator.Persistent);
            runtime.OnRuntimeUnavailable += Unavailable;
            runtime.OnDisposed += Dispose;
            Worlds.Add(RuntimeKey, this);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset() => DisposeWorlds(null);

        internal static void DisposeWorlds(EntityManager? manager)
        {
            // OnDisposed can synchronously remove sibling runtimes from the live registry.
            var owned = new LuauFlowEcsWorld[Worlds.Count];
            Worlds.Values.CopyTo(owned, 0);
            for (int i = owned.Length - 1; i >= 0; --i)
                if (!manager.HasValue || owned[i].Manager.Equals(manager.Value)) owned[i].Dispose();
        }
        private void Unavailable(ulong id, LfUnavailableReason reason)
        {
            _draining = false;
            _receiptIds = default;
            Complete();
            Commands.Clear();
            Payloads.Clear();
            _usedBytes = 0;
            Receipts.Clear();
            Frame = 0;
            if (Manager.World == null || !Manager.World.IsCreated) return;
            using var query = Manager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<LuauFlowCleanup>() },
                Options = EntityQueryOptions.IncludeDisabledEntities
            });
            using var entities = query.ToEntityArray(Allocator.Temp);
            foreach (var e in entities)
            {
                var saved = Manager.GetComponentData<LuauFlowCleanup>(e);
                if (saved.RuntimeId != id || saved.Registration.RuntimeKey != RuntimeKey) continue;
                if (Manager.HasComponent<LuauFlowEntityId>(e))
                {
                    Manager.RemoveComponent<LuauFlowEntityId>(e);
                    Manager.AddComponentData(e, saved.Registration);
                }
                Manager.RemoveComponent<LuauFlowCleanup>(e);
            }
        }
        public void Register(JobHandle handle) => _dependencies = JobHandle.CombineDependencies(_dependencies, handle);
        public void Complete()
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            _dependencies.Complete();
            _dependencies = default;
            LastWaitTicks = System.Diagnostics.Stopwatch.GetTimestamp() - start;
        }

        internal static EcsEntityKey Key(Entity entity) => new EcsEntityKey(entity.Index, entity.Version);
        public static Entity EntityOf(EcsEntityKey key) => new Entity { Index = key.Index, Version = key.Version };
        public bool IsAlive(EcsEntityKey key) => Manager.Exists(EntityOf(key));
        public bool TryBind(EcsEntityKey key, LfHandle h)
        {
            if (!IsAlive(key) || _bindings.ContainsKey(key) || Manager.HasComponent<LuauFlowEntityId>(EntityOf(key))) return false;
            for (int i = 0; i < Worlds.Count; ++i)
            {
                var other = At(i);
                if (other != this && other.Manager.Equals(Manager) && other._bindings.ContainsKey(key)) return false;
            }
            _bindings.Add(key, h);
            return true;
        }
        // One read dependency per queue drain. Never carry a lookup across the
        // project's BeforeStep hooks, dispatchers or the next structural change.
        internal void DrainReceipts(ComponentLookup<LuauFlowEntityId> ids)
        {
            _receiptIds = ids;
            _draining = true;
            try
            {
                while (Running && Receipts.TryDequeue(out var receipt))
                {
                    if (Host.Submit(receipt)) ++Accepted;
                    else ++Dropped;
                }
                if (Running) Host.Drain();
            }
            finally
            {
                _draining = false;
                _receiptIds = default;
            }
        }
        public bool TryResolve(EcsEntityKey key, out LfHandle h)
        {
            var entity = EntityOf(key);
            if (!_bindings.TryGetValue(key, out h)) return false;
            LuauFlowEntityId id;
            if (_draining)
            {
                if (!_receiptIds.TryGetComponent(entity, out id)) return false;
            }
            else
            {
                if (!Manager.HasComponent<LuauFlowEntityId>(entity)) return false;
                id = Manager.GetComponentData<LuauFlowEntityId>(entity);
            }
            return id.RuntimeKey == RuntimeKey && id.RuntimeId == _runtime.RuntimeId && id.Value.Raw == h.Raw;
        }
        public void Unbind(EcsEntityKey key, LfHandle h)
        {
            if (_bindings.TryGetValue(key, out var bound) && bound.Raw == h.Raw) _bindings.Remove(key);
        }
        public void GetSupportedIntents(List<ushort> ids) => ids.AddRange(_intents);
        public bool TryEnqueue(EcsEntityKey key, uint sequence, in LfMessageView msg, in LuauFlowActionTicket ticket, bool hasTicket)
        {
            var command = new IntentCommand
            {
                Key = key, Sequence = sequence, Target = msg.Target, PayloadTarget = msg.PayloadTarget,
                MessageId = msg.MessageId, Token = msg.AsyncToken, Offset = _usedBytes,
                Size = msg.Payload.Length, Ticket = ticket
            };
            int end = checked(_usedBytes + msg.Payload.Length);
            if (end > _payloadBytes.Length) Array.Resize(ref _payloadBytes, Math.Max(end, _payloadBytes.Length * 2));
            msg.Payload.CopyTo(_payloadBytes.AsSpan(_usedBytes));
            _usedBytes = end;
            Commands.Add(command);
            return true;
        }
        public void FlushFrame()
        {
            Payloads.ResizeUninitialized(_usedBytes);
            if (_usedBytes > 0) NativeArray<byte>.Copy(_payloadBytes, Payloads.AsArray(), _usedBytes);
            _usedBytes = 0;
        }
        public void OnEntitiesUnbinding(ReadOnlySpan<EcsEntityKey> keys)
        {
            Complete();
            for (int i=0; i<keys.Length; i++)
                for (int j=Commands.Length-1; j>=0; --j)
                    if (Commands[j].Key.Equals(keys[i])) Commands.RemoveAt(j);
        }
        public void Dispose()
        {
            if (_disposed) return;
            if (_runtime.State != LfRuntimeState.Disposed)
            {
                _runtime.Dispose();
                return;
            }
            _disposed = true;
            _runtime.OnDisposed -= Dispose;
            _runtime.OnRuntimeUnavailable -= Unavailable;
            Complete();
            if (Commands.IsCreated) Commands.Dispose();
            if (Payloads.IsCreated) Payloads.Dispose();
            if (Receipts.IsCreated) Receipts.Dispose();
            Worlds.Remove(RuntimeKey);
        }
    }
}

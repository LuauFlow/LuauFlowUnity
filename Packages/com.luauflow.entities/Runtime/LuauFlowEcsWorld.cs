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
        public uint Flags;
        public int ExecutorIndex;
    }
    public struct LuauFlowEntityId : IComponentData { public LfHandle Value; }
    public struct LuauFlowCleanup : ICleanupComponentData
    {
        public LfHandle Value;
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
        public static LuauFlowEcsWorld Active { get; private set; }
        public readonly LuauFlowEcsHost Host;
        public readonly EntityManager Manager;
        public NativeList<IntentCommand> Commands;
        public NativeList<byte> Payloads;
        private byte[] _payloadBytes;
        private int _usedBytes;
        public NativeQueue<EcsReceiptCandidate> Receipts;
        public uint Frame { get; internal set; }
        public int Accepted, Dropped;
        public int BindingCount => _bindings.Count;
        public long LastDrainTicks, LastAllocated;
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
        internal LfStepStatus Advance(double dt)
        {
            ulong id = _runtime.RuntimeId;
            var result = _drive(Frame + 1, dt);
            if (result == LfStepStatus.Ok && _runtime.RuntimeId == id) ++Frame;
            return result;
        }

        public LuauFlowEcsWorld(LuauFlowRuntime runtime, EntityManager manager, ushort[] supported, int capacity = 4096)
        {
            if (Active != null || runtime.DriverMode != LuauFlowStepDriverMode.EcsSystemGroup)
                throw new InvalidOperationException("Expected a single ECS-driven world");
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
            Active = this;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset() => Active?.Dispose();
        private void Unavailable(ulong id, LfUnavailableReason reason)
        {
            _draining = false;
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
                if (Manager.HasComponent<LuauFlowEntityId>(e))
                {
                    Manager.RemoveComponent<LuauFlowEntityId>(e);
                    Manager.AddComponentData(e, saved.Registration);
                }
                Manager.RemoveComponent<LuauFlowCleanup>(e);
            }
        }
        public void Register(JobHandle handle) => _dependencies = JobHandle.CombineDependencies(_dependencies, handle);
        public void Complete() { _dependencies.Complete(); _dependencies = default; }

        internal static EcsEntityKey Key(Entity entity) => new EcsEntityKey(entity.Index, entity.Version);
        public static Entity EntityOf(EcsEntityKey key) => new Entity { Index = key.Index, Version = key.Version };
        public bool IsAlive(EcsEntityKey key) => Manager.Exists(EntityOf(key));
        public bool TryBind(EcsEntityKey key, LfHandle h)
        {
            if (!IsAlive(key) || _bindings.ContainsKey(key)) return false;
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
            if (_draining)
                return _receiptIds.TryGetComponent(entity, out var id) && id.Value.Raw == h.Raw;
            return Manager.HasComponent<LuauFlowEntityId>(entity) &&
                Manager.GetComponentData<LuauFlowEntityId>(entity).Value.Raw == h.Raw;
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
            if (Active == this) Active = null;
        }
    }
}

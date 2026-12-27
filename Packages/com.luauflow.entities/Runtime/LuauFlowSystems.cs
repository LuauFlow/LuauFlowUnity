// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Diagnostics;
using LuauFlow.Runtime;
using LuauFlow.Unity.Core;
using Unity.Collections;
using Unity.Entities;

namespace LuauFlow.Unity.Entities
{
    [UpdateInGroup(typeof(FixedStepSimulationSystemGroup))]
    public partial class LuauFlowCleanupSystem : SystemBase
    {
        private EntityQuery _dead;
        protected override void OnCreate()
        {
            _dead = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<LuauFlowCleanup>() },
                None = new[] { ComponentType.ReadOnly<LuauFlowEntityId>() },
                Options = EntityQueryOptions.IncludeDisabledEntities
            });
        }
        protected override void OnUpdate()
        {
            for (int i = 0; i < LuauFlowEcsWorld.Count; ++i)
            {
                var active = LuauFlowEcsWorld.At(i);
                if (!active.Running || !active.Manager.Equals(EntityManager)) continue;
                active.Complete();
                active.Commands.Clear();
                active.Payloads.Clear();
            }
            if (_dead.IsEmptyIgnoreFilter) return;
            using var array = _dead.ToEntityArray(Allocator.Temp);
            foreach (var e in array)
            {
                if (!EntityManager.HasComponent<LuauFlowCleanup>(e)) continue;
                var cleanup = EntityManager.GetComponentData<LuauFlowCleanup>(e);
                var bridge = LuauFlowEcsWorld.Find(EntityManager, cleanup.Registration.RuntimeKey);
                if (bridge == null || !bridge.Running || bridge.Runtime.RuntimeId != cleanup.RuntimeId) continue;
                if (!bridge.Host.Destroy(LuauFlowEcsWorld.Key(e), cleanup.Value))
                {
                    bridge.Runtime.Fault(new InvalidOperationException("ECS cleanup failed"));
                    continue;
                }
                if (EntityManager.HasComponent<LuauFlowCleanup>(e) &&
                    EntityManager.GetComponentData<LuauFlowCleanup>(e).RuntimeId == cleanup.RuntimeId)
                    EntityManager.RemoveComponent<LuauFlowCleanup>(e);
            }
        }
        protected override void OnDestroy()
        {
            LuauFlowEcsWorld.DisposeWorlds(EntityManager);
        }
    }

    [UpdateInGroup(typeof(FixedStepSimulationSystemGroup)), UpdateAfter(typeof(LuauFlowCleanupSystem))]
    public partial class LuauFlowSpawnSystem : SystemBase
    {
        private EntityQuery _pending;
        protected override void OnCreate() => _pending = GetEntityQuery(ComponentType.ReadOnly<LuauFlowPendingSpawn>(),
            ComponentType.Exclude<LuauFlowCleanup>());
        protected override void OnUpdate()
        {
            if (_pending.IsEmptyIgnoreFilter) return;
            using var array = _pending.ToEntityArray(Allocator.Temp);
            foreach (var e in array)
            {
                if (!EntityManager.HasComponent<LuauFlowPendingSpawn>(e)) continue;
                var request = EntityManager.GetComponentData<LuauFlowPendingSpawn>(e);
                var bridge = LuauFlowEcsWorld.Find(EntityManager, request.RuntimeKey);
                if (bridge == null || !bridge.Running || EntityManager.HasComponent<LuauFlowEntityId>(e)) continue;
                try
                {
                    uint script = bridge.Runtime.InternName(request.ScriptName.ToString());
                    var h = bridge.Host.Spawn(LuauFlowEcsWorld.Key(e), script, request.Flags, request.ExecutorIndex);
                    if (h.Raw == 0)
                    {
                        ++bridge.RefusedSpawns;
                    }
                    else
                    {
                        EntityManager.AddComponentData(e, new LuauFlowEntityId { Value = h,
                            RuntimeId = bridge.Runtime.RuntimeId, RuntimeKey = request.RuntimeKey });
                        EntityManager.AddComponentData(e, new LuauFlowCleanup { Value = h,
                            RuntimeId = bridge.Runtime.RuntimeId, Registration = request });
                    }
                }
                catch (ArgumentException)
                {
                    ++bridge.RefusedSpawns;
                }
                catch (Exception error)
                {
                    bridge.Runtime.Fault(error);
                }
                if (!EntityManager.HasComponent<LuauFlowPendingSpawn>(e)) continue;
                EntityManager.RemoveComponent<LuauFlowPendingSpawn>(e);
            }
        }
    }

    [UpdateInGroup(typeof(FixedStepSimulationSystemGroup)), UpdateAfter(typeof(LuauFlowSpawnSystem))]
    public partial class LuauFlowReceiptDrainSystem : SystemBase
    {
        protected override void OnUpdate()
        {
            if (LuauFlowEcsWorld.Count == 0) return;
            for (int i = 0; i < LuauFlowEcsWorld.Count; ++i)
            {
                var bridge = LuauFlowEcsWorld.At(i);
                if (!bridge.Running || !bridge.Manager.Equals(EntityManager)) continue;
                bridge.AllocationStart = bridge.AllocationCounter?.Invoke() ?? 0;
                long start = Stopwatch.GetTimestamp();
                EntityManager.CompleteDependencyBeforeRO<LuauFlowEntityId>();
                bridge.DrainReceipts(GetComponentLookup<LuauFlowEntityId>(true));
                bridge.LastAllocated = (bridge.AllocationCounter?.Invoke() ?? 0) - bridge.AllocationStart;
                bridge.LastDrainTicks = Stopwatch.GetTimestamp() - start;
            }
        }
    }

    [UpdateInGroup(typeof(FixedStepSimulationSystemGroup)), UpdateAfter(typeof(LuauFlowReceiptDrainSystem))]
    public partial class LuauFlowStepSystem : SystemBase
    {
        protected override void OnUpdate()
        {
            for (int i = 0; i < LuauFlowEcsWorld.Count;)
            {
                var bridge = LuauFlowEcsWorld.At(i);
                if (!bridge.Manager.Equals(EntityManager)) { ++i; continue; }
#if UNITY_EDITOR
                if (bridge.ResumePending)
                {
                    // Jobs may have been registered since the last stop. Do not
                    // reuse the drain lookup or touch the queued receipts. The
                    // host checks each binding through the current EntityManager.
                    bridge.Complete();
                    EntityManager.CompleteDependencyBeforeRO<LuauFlowEntityId>();
                }
                else
#endif
                if (!bridge.Running) { ++i; continue; }
                bridge.AllocationStart = bridge.AllocationCounter?.Invoke() ?? 0;
                var status = bridge.Advance(SystemAPI.Time.DeltaTime);
                bridge.LastAllocated += (bridge.AllocationCounter?.Invoke() ?? 0) - bridge.AllocationStart;
                if (status != LfStepStatus.Ok && status != LfStepStatus.Busy && status != LfStepStatus.DebugPaused)
                    UnityEngine.Debug.LogError("LuauFlow ECS step failed " + bridge.RuntimeKey + " " + status);
                while (i > 0 && (i >= LuauFlowEcsWorld.Count || LuauFlowEcsWorld.At(i-1).RuntimeKey > bridge.RuntimeKey)) --i;
                while (i < LuauFlowEcsWorld.Count && LuauFlowEcsWorld.At(i).RuntimeKey <= bridge.RuntimeKey) ++i;
            }
        }
    }
}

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
            var bridge = LuauFlowEcsWorld.Active;
            if (bridge == null || !bridge.Running || !bridge.Manager.Equals(EntityManager)) return;
            bridge.Complete();
            bridge.Commands.Clear();
            bridge.Payloads.Clear();
            if (_dead.IsEmptyIgnoreFilter) return;
            using var array = _dead.ToEntityArray(Allocator.Temp);
            foreach (var e in array)
            {
                var h = EntityManager.GetComponentData<LuauFlowCleanup>(e).Value;
                if (!bridge.Host.Destroy(LuauFlowEcsWorld.Key(e), h))
                {
                    LuauFlowWorld.Current.Fault(new InvalidOperationException("ECS cleanup failed"));
                    return;
                }
                EntityManager.RemoveComponent<LuauFlowCleanup>(e);
            }
        }
        protected override void OnDestroy()
        {
            var bridge = LuauFlowEcsWorld.Active;
            if (bridge != null && bridge.Manager.Equals(EntityManager))
            {
                bridge.Complete();
                LuauFlowWorld.Shutdown();
            }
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
            var bridge = LuauFlowEcsWorld.Active;
            if (bridge == null || !bridge.Running || !bridge.Manager.Equals(EntityManager) || _pending.IsEmptyIgnoreFilter) return;
            using var array = _pending.ToEntityArray(Allocator.Temp);
            foreach (var e in array)
            {
                var request = EntityManager.GetComponentData<LuauFlowPendingSpawn>(e);
                uint script = LuauFlowWorld.Current.InternName(request.ScriptName.ToString());
                var h = bridge.Host.Spawn(LuauFlowEcsWorld.Key(e), script, request.Flags, request.ExecutorIndex);
                if (h.Raw == 0)
                {
                    LuauFlowWorld.Current.Fault(new InvalidOperationException("ECS spawn failed"));
                    return;
                }
                EntityManager.AddComponentData(e, new LuauFlowEntityId { Value = h });
                EntityManager.AddComponentData(e, new LuauFlowCleanup { Value = h, Registration = request });
                EntityManager.RemoveComponent<LuauFlowPendingSpawn>(e);
            }
        }
    }

    [UpdateInGroup(typeof(FixedStepSimulationSystemGroup)), UpdateAfter(typeof(LuauFlowSpawnSystem))]
    public partial class LuauFlowReceiptDrainSystem : SystemBase
    {
        protected override void OnUpdate()
        {
            var bridge = LuauFlowEcsWorld.Active;
            if (bridge == null || !bridge.Running || !bridge.Manager.Equals(EntityManager)) return;
            bridge.AllocationStart = bridge.AllocationCounter?.Invoke() ?? 0;
            long start = Stopwatch.GetTimestamp();
            EntityManager.CompleteDependencyBeforeRO<LuauFlowEntityId>();
            bridge.DrainReceipts(GetComponentLookup<LuauFlowEntityId>(true));
            bridge.LastDrainTicks = Stopwatch.GetTimestamp() - start;
        }
    }

    [UpdateInGroup(typeof(FixedStepSimulationSystemGroup)), UpdateAfter(typeof(LuauFlowReceiptDrainSystem))]
    public partial class LuauFlowStepSystem : SystemBase
    {
        protected override void OnUpdate()
        {
            var bridge = LuauFlowEcsWorld.Active;
            if (bridge == null || !bridge.Running || !bridge.Manager.Equals(EntityManager)) return;
            var status = bridge.Advance(SystemAPI.Time.DeltaTime);
            bridge.LastAllocated = (bridge.AllocationCounter?.Invoke() ?? 0) - bridge.AllocationStart;
            if (status != LfStepStatus.Ok && status != LfStepStatus.Busy) UnityEngine.Debug.LogError("LuauFlow ECS step failed " + status);
        }
    }
}

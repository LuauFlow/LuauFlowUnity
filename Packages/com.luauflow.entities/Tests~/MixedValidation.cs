// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using LuauFlow.ECS;
using LuauFlow.Object;
using LuauFlow.Protocol;
using LuauFlow.Protocol.Core;
using LuauFlow.Protocol.CoreRealtime;
using LuauFlow.Runtime;
using LuauFlow.Unity.Core;
using LuauFlow.Unity.Entities;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine;
using Debug = UnityEngine.Debug;

// This sample only accepts one active movement per entity per step. The job
// preserves enqueue order. Projects may partition work by entity, not command type.
[BurstCompile]
public struct ReceiptJob : IJob
{
    [ReadOnly] public NativeArray<IntentCommand> Commands;
    public NativeQueue<EcsReceiptCandidate>.ParallelWriter Output;
    public void Execute()
    {
        for (int i=0; i<Commands.Length; ++i)
        {
            var entry = Commands[i];
            if (entry.Ticket.Token != 0)
                Output.Enqueue(new EcsReceiptCandidate(entry.Key, entry.Ticket, ActionResult.Succeeded));
        }
    }
}

[UpdateInGroup(typeof(FixedStepSimulationSystemGroup)), UpdateAfter(typeof(LuauFlowStepSystem))]
public partial class ValidationExecutionSystem : SystemBase
{
    protected override void OnUpdate()
    {
        var bridge = LuauFlowEcsWorld.Active;
        if (bridge == null || !bridge.Manager.Equals(EntityManager) || MixedValidation.Instance == null) return;
        MixedValidation.Instance.Record(bridge);
        var job = new ReceiptJob { Commands = bridge.Commands.AsArray(), Output = bridge.Receipts.AsParallelWriter() };
        var handle = job.Schedule(Dependency);
        Dependency = handle;
        bridge.Register(handle);
    }
}

public sealed class MixedValidation : MonoBehaviour
{
    public static MixedValidation Instance;
    // Measure 200 independent commands and 200 terminal receipts per fixed step.
    private const int Active = 150; // The other 50 are Object executors.
    private sealed class Agent : ILuauFlowObjectBinding, ILuauFlowIntentExecutor
    {
        internal int Count;
        internal LuauFlowObjectHost Host;
        public string Script => "Agent";
        public uint SpawnFlags => 1;
        public void OnBound(LfHandle handle) { }
        public void OnUnbound(LfHandle handle) { }
        public void CollectExecutors(List<ILuauFlowIntentExecutor> e) => e.Add(this);
        public void GetSupportedIntents(List<ushort> ids) => ids.Add(MoveTo.MessageId);
        public bool Execute(ulong h, ILuauFlowObjectBinding b, in LfMessageView msg, in LuauFlowActionTicket t, bool hasTicket)
        {
            if (!hasTicket || Host.Submit(t,ActionResult.Succeeded) != LfSubmitStatus.Ok)
                throw new InvalidOperationException("Object receipt lost");
            ++Count;
            return true;
        }
        public void CancelAction(ulong h, ILuauFlowObjectBinding b, uint t) { }
        public void OnEntityUnbinding(ulong h, ILuauFlowObjectBinding b) { }
        public void HandleRequestDespawn(ulong h, ILuauFlowObjectBinding b, byte reason) { }
    }

    private LuauFlowEcsWorld _world;
    private LuauFlowObjectHost _objects;
    private readonly Agent[] _agents = new Agent[50];
    private readonly double[] _samples = new double[15000];
    private int _count, _lastRender = -1, _multi, _min = int.MaxValue;
    private long _gc;
    private double _start, _total, _max, _measuredSeconds;
    private Entity _race;
    private bool _failed, _raced;

    // The Win64 IL2CPP build statically links BDWGC. Its process-wide
    // cumulative counter also observes allocations from any other threads.
    // This import belongs only to the pinned validation Player.
#if UNITY_STANDALONE_WIN && ENABLE_IL2CPP && !UNITY_EDITOR
    [System.Runtime.InteropServices.DllImport("__Internal", EntryPoint = "GC_get_total_bytes",
        CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private static extern long AllocatedBytes();
#else
    private static long AllocatedBytes() => GC.GetAllocatedBytesForCurrentThread();
#endif
    private static volatile byte[] _probe;
    private static long CheckAllocationCounter(int size)
    {
        long before = AllocatedBytes();
        _probe = new byte[size];
        long delta = AllocatedBytes() - before;
        GC.KeepAlive(_probe);
        if (delta < size) throw new InvalidOperationException("Allocation counter failed probe " + size + ", observed " + delta);
        return delta;
    }

    private void Start()
    {
        try
        {
            if (Application.isBatchMode)
            {
                long small = CheckAllocationCounter(1);
                long large = CheckAllocationCounter(512);
                Debug.Log("LF_GC_PROBE tiny=" + small + " large=" + large);
            }
            var manager = World.DefaultGameObjectInjectionWorld.EntityManager;
            var options = new LuauFlowOptions(LuauFlowWorld.CreateScriptSource(), "@game/load")
                { Driver = LuauFlowStepDriverMode.EcsSystemGroup, WatchdogMs = 0, Log = LuauFlowWorld.Log };
            var rt = LuauFlowWorld.Start(options, runtime =>
            {
                _objects = new LuauFlowObjectHost(runtime);
                _world = new LuauFlowEcsWorld(runtime, manager, new ushort[]{MoveTo.MessageId});
            });
            if (Application.isBatchMode) _world.AllocationCounter = AllocatedBytes;
            var script = new FixedString128Bytes("Agent");
            for (int i=0; i<=2000; ++i)
            {
                var e = manager.CreateEntity(typeof(LuauFlowPendingSpawn));
                if (i == 2000) _race = e;
                manager.SetComponentData(e, new LuauFlowPendingSpawn { ScriptName = script, Flags = (uint)(i<Active || i==2000 ? 1 : 0) });
            }
            for (int i=0; i<_agents.Length; i++)
            {
                _agents[i] = new Agent { Host = _objects };
                _objects.Bind(_agents[i]);
            }
            Instance = this;
            Application.targetFrameRate = 30;
            _start = Time.realtimeSinceStartupAsDouble;
        }
        catch (Exception e) { Debug.LogException(e); Fail("start"); }
    }

    public void Record(LuauFlowEcsWorld bridge)
    {
        if (_failed) return;
        if (_lastRender == Time.frameCount) ++_multi;
        _lastRender = Time.frameCount;
        if (bridge.BindingCount != (bridge.Frame == 1 ? 2001 : 2000)) { Fail("live ECS count"); return; }
        int active = bridge.Commands.Length;
        if (bridge.Frame == 1)
        {
            if (active != Active+1) { Fail("first frame " + active); return; }
            // Replay an ECB destroy while the first frame's receipt is still outstanding.
            using var ecb = new EntityCommandBuffer(Allocator.Temp);
            ecb.DestroyEntity(_race);
            ecb.Playback(bridge.Manager);
            _raced = true;
        }
        if (bridge.Frame >= 2 && (active != Active || bridge.Dropped != 1 ||
            bridge.Accepted != (int)(bridge.Frame-1)*Active)) { Fail("receipt accounting frame " + bridge.Frame); return; }
        if (bridge.Frame <= 120) return;
        if (_count == 0) _start = Time.realtimeSinceStartupAsDouble;
        _measuredSeconds = Time.realtimeSinceStartupAsDouble - _start;
        if (_count >= _samples.Length) { Fail("sample capacity"); return; }
        for (int j = 0; j < _agents.Length; ++j)
            if (_agents[j].Count != bridge.Frame) { Fail("object step accounting"); return; }
        _min = Math.Min(_min,active + _agents.Length);
        if (bridge.LastAllocated < 0) { Fail("allocation counter decreased"); return; }
        _gc += bridge.LastAllocated;
        double ms = (bridge.LastDrainTicks + LuauFlowWorld.Current.LastManagedStepTicks)*1000.0/Stopwatch.Frequency;
        _samples[_count++] = ms;
        _total += ms;
        _max = Math.Max(_max,ms);
    }

    private void Update()
    {
        if (_failed) return;
        double elapsed = Time.realtimeSinceStartupAsDouble - _start;
        if (LuauFlowWorld.Current?.State != LfRuntimeState.Running || elapsed > 100) { Fail("world or timeout"); return; }
        if (_count == 0 || _measuredSeconds < 60) return;
        if (_count != (int)_world.Frame - 120 || _count < 3000) { Fail("fixed step continuity"); return; }
        foreach (var agent in _agents) if (agent.Count != _world.Frame) { Fail("object receipts"); return; }
        _world.Complete();
        while (_world.Receipts.TryDequeue(out var receipt))
        {
            if (_world.Host.Submit(receipt)) ++_world.Accepted;
            else ++_world.Dropped;
        }
        if (_world.Accepted != (int)_world.Frame * Active || _world.Dropped != 1 || !_world.Receipts.IsEmpty())
        { Fail("final receipt drain"); return; }
        Array.Sort(_samples,0,_count);
        double p95 = _samples[(int)(_count*0.95)], avg = _total/_count;
        if (!Application.isBatchMode)
        {
            Debug.Log("LuauFlow interactive run complete, frames=" + _count + " p95Ms=" + p95 + ". Run the Release validation Player for GC and performance gates.");
            Instance = null;
            _failed = true;
            LuauFlowWorld.Shutdown();
            return;
        }
        try { Debug.Log("LF_GC_POST tiny=" + CheckAllocationCounter(1) + " large=" + CheckAllocationCounter(512)); }
        catch (Exception e) { Debug.LogException(e); Fail("final allocation probe"); return; }
        Debug.Log("LF_MIXED seconds=" + _measuredSeconds + " frames=" + _count + " avgMs=" + avg +
            " p95Ms=" + p95 + " maxMs=" + _max + " gcBytes=" + _gc + " minIntents=" + _min +
            " ecs=" + _world.BindingCount + " objects=" + _agents.Length + " steps=" + _world.Frame + " objectReceipts=" + (_world.Frame * _agents.Length) +
            " receipts=" + _world.Accepted + " stale=" + _world.Dropped + " multiStep=" + _multi);
        if (_max > .5 || p95 > .5 || avg > .5 || _gc != 0 || _multi == 0 || !_raced || _min < 200) { Fail("performance gate"); return; }
        Instance = null;
        LuauFlowWorld.Shutdown();
        Debug.Log("LF_PLAYER_PASS mixed");
        Application.Quit(0);
    }

    private void Fail(string error)
    {
        if (_failed) return;
        _failed = true;
        Debug.LogError("LF_PLAYER_FAIL mixed " + error);
        Application.Quit(2);
    }
}

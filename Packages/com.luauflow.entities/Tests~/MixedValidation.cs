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
        Schedule(bridge);
        var other = LuauFlowEcsWorld.Find(EntityManager, 1);
        if (other != null) Schedule(other);
    }
    private void Schedule(LuauFlowEcsWorld bridge)
    {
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
    private int Active => _second == null ? 150 : 75;
    private int Population => _second == null ? 2000 : 1000;
    private LuauFlowEcsWorld _second;
    private string _mode;
    private sealed class Timings
    {
        public readonly double[] Managed = new double[15000], Native = new double[15000], Wait = new double[15000];
        public ulong VM;
        public long GC;
        public void Sample(LuauFlowEcsWorld world, int index)
        {
            if (!world.Runtime.TryGetStats(out var stats)) throw new InvalidOperationException("Stats missing");
            VM = stats.VMBytes;
            Native[index] = stats.NativeStepNanoseconds / 1000000.0;
            Managed[index] = (world.LastDrainTicks + world.Runtime.LastManagedStepTicks)*1000.0/Stopwatch.Frequency;
            Wait[index] = world.LastWaitTicks*1000.0/Stopwatch.Frequency;
            GC += world.LastAllocated;
        }
        internal static string Summary(double[] samples, int count)
        {
            Array.Sort(samples, 0, count);
            double sum = 0;
            for (int i=0; i<count; ++i) sum += samples[i];
            return $"{sum/count:F6}/{samples[(int)(count*.95)]:F6}/{samples[(int)(count*.99)]:F6}/{samples[count-1]:F6}";
        }
        public void Print(int key, int count)
        {
            Debug.Log($"LF_TIMING key={key} vmBytes={VM} gcBytes={GC} managed={Summary(Managed,count)} native={Summary(Native,count)} wait={Summary(Wait,count)}");
        }
    }
    private readonly Timings _a = new Timings(), _b = new Timings();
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

    private static void CheckWorldDisposal()
    {
        using (var temp = new World("LuauFlow disposal fence"))
        {
            temp.GetOrCreateSystemManaged<LuauFlowCleanupSystem>();
            var manager = temp.EntityManager;
            var options = new LuauFlowOptions(LuauFlowWorld.CreateScriptSource(), "@game/load")
                { Driver = LuauFlowStepDriverMode.EcsSystemGroup, WatchdogMs = 0 };
            for (uint key = 0; key < 3; ++key)
                LuauFlowWorld.Create(key, options, r =>
                {
                    new LuauFlowEcsWorld(r, manager, new ushort[] { MoveTo.MessageId }, 16);
                });
            LuauFlowWorld.Get(2).Current.OnDisposed += () => LuauFlowWorld.Destroy(1);
        }
        if (LuauFlowEcsWorld.Active != null || LuauFlowWorld.Get(0) != null ||
            LuauFlowWorld.Get(1) != null || LuauFlowWorld.Get(2) != null)
            throw new InvalidOperationException("ECS disposal left a live world");
        Debug.Log("LF_ECS_DISPOSAL_PASS");
    }

    private void Start()
    {
        try
        {
            if (Application.isBatchMode)
            {
                CheckWorldDisposal();
                long small = CheckAllocationCounter(1);
                long large = CheckAllocationCounter(512);
                Debug.Log("LF_GC_PROBE tiny=" + small + " large=" + large);
            }
            var manager = World.DefaultGameObjectInjectionWorld.EntityManager;
            var options = new LuauFlowOptions(LuauFlowWorld.CreateScriptSource(), "@game/load")
                { Driver = LuauFlowStepDriverMode.EcsSystemGroup, WatchdogMs = 0, Log = LuauFlowWorld.Log };
            string[] args = Environment.GetCommandLineArgs();
            int arg = Array.IndexOf(args, "-lfDual");
            if (arg >= 0)
            {
                _mode = args[arg+1];
                if (_mode == "static") options.Policy = new LfRuntimePolicy { Intents = new[] { MoveTo.MessageId } };
                if (_mode == "dynamic") options.Policy = new LfRuntimePolicy
                {
                    AuthorizeIntent = (id, frame, message, subject, bytes, token) => message == MoveTo.MessageId
                };
            }
            var rt = LuauFlowWorld.Start(options, runtime =>
            {
                _objects = new LuauFlowObjectHost(runtime);
                _world = new LuauFlowEcsWorld(runtime, manager, new ushort[]{MoveTo.MessageId});
            });
            if (Application.isBatchMode) _world.AllocationCounter = AllocatedBytes;
            LuauFlowObjectHost secondObjects = null;
            if (_mode != null)
            {
                LuauFlowWorld.Create(1, options, runtime =>
                {
                    secondObjects = new LuauFlowObjectHost(runtime);
                    _second = new LuauFlowEcsWorld(runtime, manager, new ushort[]{MoveTo.MessageId});
                });
                _second.AllocationCounter = AllocatedBytes;
            }
            var script = new FixedString128Bytes("Agent");
            for (int i=0; i<=2000; ++i)
            {
                var e = manager.CreateEntity(typeof(LuauFlowPendingSpawn));
                if (i == 2000) _race = e;
                bool secondary = _second != null && i >= 1000 && i < 2000;
                manager.SetComponentData(e, new LuauFlowPendingSpawn { ScriptName = script,
                    RuntimeKey = secondary ? 1u : 0u, Flags = (uint)(i % Population < Active ? 1 : 0) });
            }
            for (int i=0; i<_agents.Length; i++)
            {
                var host = _second != null && i >= 25 ? secondObjects : _objects;
                _agents[i] = new Agent { Host = host };
                host.Bind(_agents[i]);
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
        if (_second != null && (_second.Frame != bridge.Frame || _second.BindingCount != 1000 ||
            _second.Commands.Length != 75 || _second.Accepted != (int)(_second.Frame - 1)*75 || _second.Dropped != 0))
        { Fail("second runtime receipt or frame mismatch"); return; }
        if (bridge.BindingCount != (bridge.Frame == 1 ? Population+1 : Population)) { Fail("live ECS count"); return; }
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
        _min = Math.Min(_min,active + (_second == null ? 0 : _second.Commands.Length) + _agents.Length);
        _a.Sample(bridge, _count);
        if (_second != null) _b.Sample(_second, _count);
        if (bridge.LastAllocated < 0) { Fail("allocation counter decreased"); return; }
        _gc += bridge.LastAllocated;
        double ms = (bridge.LastDrainTicks + LuauFlowWorld.Current.LastManagedStepTicks)*1000.0/Stopwatch.Frequency;
        if (_second != null) ms += _b.Managed[_count];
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
        if (_second != null)
        {
            _second.Complete();
            while (_second.Receipts.TryDequeue(out var receipt))
                if (_second.Host.Submit(receipt)) ++_second.Accepted;
            if (_second.Accepted != (int)_second.Frame * Active || _b.GC != 0) { Fail("secondary receipts or GC"); return; }
            _b.Print(1, _count);
        }
        _a.Print(0, _count);
        Debug.Log("LF_TOTAL mode=" + (_mode ?? "single") + " managed=" + Timings.Summary(_samples, _count));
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
        if ((_second == null && (_max > .5 || p95 > .5 || avg > .5)) || _gc != 0 || _multi == 0 || !_raced || _min < 200) { Fail("performance gate"); return; }
        Instance = null;
        LuauFlowWorld.ShutdownAll();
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

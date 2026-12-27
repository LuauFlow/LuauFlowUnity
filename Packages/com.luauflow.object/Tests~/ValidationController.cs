// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.IO;
using LuauFlow.Runtime;
using LuauFlow.Unity.Core;
using LuauFlow.Unity.Object;
using LuauFlow.Validation;
using UnityEngine;

public sealed class ValidationController : MonoBehaviour
{
    private PatrolExecutor _runner;
    private bool _finished;
    private void Start()
    {
        try
        {
#if !UNITY_EDITOR
            CheckEditorIsolation();
#endif
            Debug.Log("LF_LOCKSTEP " + Lockstep.Run(Path.Combine(Application.streamingAssetsPath, "LuauFlow"), LuauFlowWorld.CreateScriptSource()));
            QuerySmoke();
            LifecycleSmoke();
            var options = new LuauFlowOptions(LuauFlowWorld.CreateScriptSource(),"@game/patrol")
                { Log = LuauFlowWorld.Log, WatchdogMs = 0 };
            LuauFlowWorld.Start(options, LuauFlowAgent.Configure);
            var target = Spawn("Target", new Vector3(-2,0,0), 1);
            _runner = Spawn("Patrol", Vector3.zero, 0);
            _runner.Target = target.transform;
        }
        catch (Exception e) { Fail(e); }
    }
#if !UNITY_EDITOR
    private static void CheckEditorIsolation()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            if (assembly.GetName().Name == "LuauFlow.Unity.Core.Editor" ||
                assembly.GetType("LuauFlow.Unity.Core.Editor.LuauFlowDap", false) != null)
                throw new InvalidOperationException("Editor DAP adapter found in Player");
        var options = new LuauFlowOptions(LuauFlowWorld.CreateScriptSource(), "@game/patrol") { EnableDebugger = true };
        bool rejected = false;
        try { using var unexpected = LuauFlowWorld.Create(7, options); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Editor Play Mode")) { rejected = true; }
        if (!rejected || LuauFlowWorld.Get(7) != null) throw new InvalidOperationException("Player accepted a debugger");
        Debug.Log("LF_EDITOR_ISOLATION_PASS " + (Debug.isDebugBuild ? "Development" : "Release"));
    }
#endif
    private static void LifecycleSmoke()
    {
        var options = new LuauFlowOptions(LuauFlowWorld.CreateScriptSource(), "@game/patrol");
        var expected = new InvalidOperationException("Intentional configuration failure");
        try
        {
            LuauFlowWorld.Start(options, runtime =>
            {
                LuauFlowWorld.BeforeStep += () => throw new Exception("Stale startup handler");
                try { LuauFlowWorld.Start(options, null); }
                catch (InvalidOperationException) { throw expected; }
                throw new Exception("Nested startup allowed");
            });
            throw new Exception("Configuration exception lost");
        }
        catch (InvalidOperationException e) when (e == expected) { }
        options.Driver = LuauFlowStepDriverMode.ExternalLogicFrame;
        options.Authority = CompletionAuthority.ProjectSimulation;
        options.SpawnPolicy = EntitySpawnPolicy.ExternalCommandOnly;
        Func<uint, double, LfStepStatus> advance = null;
        var first = LuauFlowWorld.Start(options, runtime =>
        {
            advance = LuauFlowWorld.ClaimDriver(runtime);
            LuauFlowAgent.Configure(runtime);
        });
        if (advance(1, .02) != LfStepStatus.Ok) throw new Exception("Failed to restart after configuration error");
        Func<uint, double, LfStepStatus> driveOther = null;
        options.Policy = new LfRuntimePolicy
        {
            Load = LfScriptLoadPolicy.SourceOnly,
            CheckModule = (from, path, entry, reload) => path.Length > 0,
            ValidateScript = (path, bytes, format, reload) => bytes.Length > 0 && format == LfScriptFormat.Source,
            AuthorizeIntent = (id, frame, message, subject, bytes, asyncToken) => true,
            Limits = new LfRuntimeLimits { MaxEntities = 4 }
        };
        using var second = LuauFlowWorld.Create(9, options, runtime =>
        {
            driveOther = LuauFlowWorld.ClaimDriver(runtime);
            LuauFlowAgent.Configure(runtime);
        });
        if (LuauFlowWorld.Get(8) != null || LuauFlowAgent.GetHost(9) == LuauFlowAgent.Host ||
            driveOther(7, .04) != LfStepStatus.Ok || second.Current.PolicyHash == 0 ||
            !second.Current.TryGetResourceStats(out var stats) || stats.LoadedModules.Current == 0)
            throw new Exception("Instance configuration or isolation failed");
        ulong generation = second.Current.RuntimeId;
        second.Reboot();
        if (generation == second.Current.RuntimeId || driveOther(1, .01) != LfStepStatus.Ok ||
            advance(2, .02) != LfStepStatus.Ok) throw new Exception("Reboot changed another clock");
        first.Dispose();
        if (driveOther(2, .01) != LfStepStatus.Ok) throw new Exception("Default shutdown affected second instance");
        Debug.Log("LF_ISOLATION_PASS");
        if (LuauFlowWorld.Current != null || LuauFlowAgent.Host != null)
            throw new Exception("Direct disposal left the world active");
        Debug.Log("LF_LIFECYCLE_PASS");
    }

    private static void QuerySmoke()
    {
        var options = new LuauFlowOptions(LuauFlowWorld.CreateScriptSource(),"@game/query_smoke");
        options.PerformanceConfig = new LfRuntimePerformanceConfig
            { GarbageCollection = LfGCMode.Fixed, WatchdogClockInterval = 16 };
        using var runtime = LuauFlowRuntime.Create(options);
        if ((runtime.Features & LfRuntimeFeatures.PerformanceConfig) == 0)
            throw new InvalidOperationException("Missing native performance extension");
        var token = runtime.RegisterDriver(options.Driver);
        int count = 0;
        runtime.RegisterQuery("playerSample", new[] { LfQueryKind.Number, LfQueryKind.Bool, LfQueryKind.Vec3 },
            LfQueryKind.Number, args =>
            {
                if (args[0].Number == 42 && args[1].Boolean == 1 && args[2].Vector.Z == 3 &&
                    runtime.ExecuteStep(token,2,.02) == LfStepStatus.Busy) ++count;
                return default;
            }, nullable:true);
        if (!runtime.Boot() || runtime.ExecuteStep(token,1,.02) != LfStepStatus.Ok || count != 1)
            throw new InvalidOperationException("Native query callback failed", runtime.LastError);
        Debug.Log("LF_PERFORMANCE_CONFIG_PASS");
        Debug.Log("LF_QUERY_PASS");
    }
    private static PatrolExecutor Spawn(string label, Vector3 position, uint flags)
    {
        var go = Application.isBatchMode ? new GameObject() : GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.SetActive(false);
        go.name = label;
        go.transform.position = position;
        var executor = go.AddComponent<PatrolExecutor>();
        go.AddComponent<LuauFlowAgent>().Flags = flags;
        go.SetActive(true);
        return executor;
    }
    private void Update()
    {
        if (_finished) return;
        try
        {
            var rt = LuauFlowWorld.Current;
            if (rt == null || rt.State != LfRuntimeState.Running || Time.realtimeSinceStartup > 60)
                throw new Exception("World stopped or timed out", rt?.LastError);
            if (_runner.gameObject.activeSelf) return;
            if (_runner.Patrols != 1 || _runner.Chases != 1 || _runner.Moves != 3 || _runner.Receipts != 2 || _runner.Stops != 1 || _runner.Unbinds != 1)
                throw new InvalidOperationException("Patrol lifecycle mismatch");
            _finished = true;
            LuauFlowWorld.Shutdown();
            Debug.Log("LF_PLAYER_PASS patrol=" + _runner.Patrols + " chase=" + _runner.Chases +
                " receipts=" + _runner.Receipts + " cancel=" + _runner.Stops + " unbound=" + _runner.Unbinds);
            if (Application.isBatchMode) Application.Quit(0);
        }
        catch (Exception e) { Fail(e); }
    }
    private void Fail(Exception e)
    {
        _finished = true;
        Debug.LogException(e);
        Debug.LogError("LF_PLAYER_FAIL");
        if (Application.isBatchMode) Application.Quit(2);
    }
}

// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.IO;
using System.Collections.Generic;
using LuauFlow.Runtime;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;
#if UNITY_EDITOR
using UnityEditor;
using System.Collections.Concurrent;
#endif

namespace LuauFlow.Unity.Core
{
    public static class LuauFlowWorld
    {
        public static string ScriptRoot => Path.Combine(Application.streamingAssetsPath, "LuauFlow", "Scripts");
        public static ILuauFlowScriptSource CreateScriptSource() => new UnityScriptSource();
        public static LuauFlowRuntime Current { get; private set; }
        public static event Action BeforeStep;
        public static event Action AfterStep;
        private static LuauFlowStepDriverToken _driver;
        private static uint _frame;
        private static ulong _runtimeId;
        private static bool _driving, _hasFrame, _claimed, _starting;
        private static LuauFlowRuntime _configuring;
        public static Func<uint, double, LfStepStatus> ClaimDriver(LuauFlowRuntime runtime)
        {
            if (runtime == null || _configuring != runtime || !runtime.IsOwner || _claimed ||
                runtime.DriverMode == LuauFlowStepDriverMode.EnginePlayerLoop)
                throw new InvalidOperationException("Driver must be claimed once by the configured host");
            _claimed = true;
            return (frame, dt) => Step(runtime, frame, dt);
        }
#if UNITY_EDITOR
        private static FileSystemWatcher _watcher;
        private static readonly ConcurrentQueue<(object Source, string Path)> Changes = new();
#endif

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            Shutdown();
            Application.quitting -= Shutdown;
            Application.quitting += Shutdown;
#if UNITY_EDITOR
            AssemblyReloadEvents.beforeAssemblyReload -= Shutdown;
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            EditorApplication.playModeStateChanged -= PlayModeChanged;
            EditorApplication.playModeStateChanged += PlayModeChanged;
#endif
        }

        public static void Log(byte level, string message)
        {
            if (level >= 3) Debug.LogError(message);
            else if (level >= 2) Debug.LogWarning(message);
        }

        public static LuauFlowRuntime Start(LuauFlowOptions options, Action<LuauFlowRuntime> configure)
        {
            if (Current != null || _starting || _driving)
                throw new InvalidOperationException("World already started or transitioning");
            _starting = true;
            LuauFlowRuntime runtime = null;
            try
            {
                runtime = LuauFlowRuntime.Create(options);
                _driver = runtime.RegisterDriver(options.Driver);
                _claimed = false;
                _configuring = runtime;
                try { configure?.Invoke(runtime); }
                finally { _configuring = null; }
                if (!_claimed && options.Driver != LuauFlowStepDriverMode.EnginePlayerLoop)
                    throw new InvalidOperationException("No ECS or external driver claimed");
                if (!runtime.Boot()) throw new InvalidOperationException("LuauFlow Boot failed", runtime.LastError);
                // A host may dispose the runtime directly or request deferred disposal during dispatch.
                runtime.OnDisposed += () =>
                {
                    if (Current == runtime) Detach();
                };
                Current = runtime;
                _runtimeId = runtime.RuntimeId;
                _frame = 0;
                _hasFrame = false;
                if (runtime.DriverMode == LuauFlowStepDriverMode.EnginePlayerLoop) Install(true);
#if UNITY_EDITOR
                var watchRoot = options.Source is UnityScriptSource ? Path.Combine(ScriptRoot, "Game") : ScriptRoot;
                if (!options.Deterministic && Directory.Exists(watchRoot))
                {
                    _watcher = new FileSystemWatcher(watchRoot, "*.luau") { IncludeSubdirectories = true };
                    _watcher.Changed += Changed;
                    _watcher.Created += Changed;
                    _watcher.Renamed += Changed;
                    _watcher.EnableRaisingEvents = true;
                }
#endif
                return runtime;
            }
            catch
            {
                try { runtime?.Dispose(); }
                finally { Detach(); }
                throw;
            }
            finally { _starting = false; }
        }

        private static void Install(bool enable)
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            for (int i = 0; i < loop.subSystemList.Length; ++i)
            {
                if (loop.subSystemList[i].type != typeof(FixedUpdate)) continue;
                var list = new List<PlayerLoopSystem>(loop.subSystemList[i].subSystemList);
                list.RemoveAll(item => item.type == typeof(LuauFlowWorld));
                if (enable) list.Add(new PlayerLoopSystem { type = typeof(LuauFlowWorld), updateDelegate = Tick });
                loop.subSystemList[i].subSystemList = list.ToArray();
                PlayerLoop.SetPlayerLoop(loop);
                return;
            }
            if (enable) throw new InvalidOperationException("Unity FixedUpdate not found");
        }

        private static void Tick()
        {
            if (Current == null || Current.DriverMode != LuauFlowStepDriverMode.EnginePlayerLoop) return;
            Step(Current, _frame + 1, Time.fixedDeltaTime);
        }

        private static LfStepStatus Step(LuauFlowRuntime runtime, uint frame, double dt)
        {
            if (!runtime.IsOwner || _driving) return LfStepStatus.Busy;
            if (runtime != Current || !runtime.CanUse) return LfStepStatus.InvalidState;
            if (_runtimeId != runtime.RuntimeId) { _hasFrame = false; _runtimeId = runtime.RuntimeId; }
            if (_hasFrame && unchecked((int)(frame - _frame)) <= 0) return LfStepStatus.InvalidArgument;
            _driving = true;
            try
            {
#if UNITY_EDITOR
                while (Changes.TryDequeue(out var change))
                {
                    if (change.Source != _watcher || !change.Path.EndsWith(".luau", StringComparison.Ordinal) ||
                        Path.GetFileName(change.Path).Length <= 5) continue;
                    var name = Path.GetRelativePath(ScriptRoot, change.Path).Replace('\\','/');
                    var prefix = name.StartsWith("Game/") ? "@game/" : name.StartsWith("Generated/") ? "@luauflow-gen/" : "@luauflow/";
                    var module = name.Substring(name.IndexOf('/')+1);
                    var result = runtime.HotReload(prefix + module.Substring(0, module.Length-5));
                    if (result.Status != 0) Debug.LogWarning(result.Diagnostic);
                }
#endif
                BeforeStep?.Invoke();
                if (Current != runtime || _runtimeId != runtime.RuntimeId) return LfStepStatus.Busy;
                var status = runtime.ExecuteStep(_driver, frame, dt);
                if (status == LfStepStatus.Ok && Current == runtime && _runtimeId == runtime.RuntimeId)
                { _frame = frame; _hasFrame = true; AfterStep?.Invoke(); }
                return status;
            }
            catch (Exception e) { runtime.Fault(e); Debug.LogException(e); return LfStepStatus.Faulted; }
            finally { _driving = false; }
        }

#if UNITY_EDITOR
        private static void PlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingPlayMode) Shutdown();
        }
        private static void Changed(object sender, FileSystemEventArgs args) => Changes.Enqueue((sender, args.FullPath));
#endif
        public static void Shutdown()
        {
            if (_starting) throw new InvalidOperationException("Cannot shut down during startup");
            if (Current == null) Detach();
            else Current.Dispose();
        }

        private static void Detach()
        {
#if UNITY_EDITOR
            _watcher?.Dispose();
            _watcher = null;
            while (Changes.TryDequeue(out _)) { }
#endif
            var runtime = Current;
            Current = null;
            BeforeStep = AfterStep = null;
            _driver = default;
            _claimed = false;
            if (runtime?.DriverMode == LuauFlowStepDriverMode.EnginePlayerLoop) Install(false);
        }
    }
}

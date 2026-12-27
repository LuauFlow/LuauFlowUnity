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
    public static partial class LuauFlowWorld
    {
        public static string ScriptRoot => UnityScriptSource.DefaultRoot;
        public static ILuauFlowScriptSource CreateScriptSource() => new UnityScriptSource(ScriptRoot);
        public static ILuauFlowScriptSource CreateScriptSource(string scriptsRoot) => new UnityScriptSource(scriptsRoot);
        private static readonly SortedList<uint, LuauFlowWorldContext> Worlds = new();
        private static bool _installed, _starting, _closing;
        internal static bool Driving;
        public static LuauFlowRuntime Current => Get(0)?.Current;
        public static event Action BeforeStep;
        public static event Action AfterStep;
        internal static void RaiseBefore() => BeforeStep?.Invoke();
        internal static void RaiseAfter() => AfterStep?.Invoke();

        public static LuauFlowWorldContext Get(uint runtimeKey) =>
            Worlds.TryGetValue(runtimeKey, out var world) ? world : null;

        public static LuauFlowWorldContext ContextFor(LuauFlowRuntime runtime)
        {
            if (runtime != null)
                for (int i = 0; i < Worlds.Count; ++i)
                    if (Worlds.Values[i].Current == runtime) return Worlds.Values[i];
            throw new InvalidOperationException("Runtime is not owned by this Unity session");
        }

        public static Func<uint, double, LfStepStatus> ClaimDriver(LuauFlowRuntime runtime) =>
            ContextFor(runtime).ClaimDriver(runtime);

        public static LuauFlowRuntime Start(LuauFlowOptions options, Action<LuauFlowRuntime> configure = null) =>
            Create(0, options, configure).Current;

        public static LuauFlowWorldContext Create(uint runtimeKey, LuauFlowOptions options,
            Action<LuauFlowRuntime> configure = null)
        {
            if (Driving || _closing || _starting || Worlds.ContainsKey(runtimeKey) || LuauFlowRuntime.InRuntimeCallback)
                throw new InvalidOperationException("World already started or transitioning");
            _starting = true;
            var world = new LuauFlowWorldContext(runtimeKey);
            Worlds.Add(runtimeKey, world);
            try
            {
                world.Start(options, configure);
                if (!_installed && options.Driver == LuauFlowStepDriverMode.EnginePlayerLoop)
                {
                    Install(true);
                    _installed = true;
                }
                return world;
            }
            catch { world.Dispose(); throw; }
            finally { _starting = false; }
        }

        internal static void Remove(LuauFlowWorldContext world)
        {
            if (Get(world.RuntimeKey) != world) return;
            Worlds.Remove(world.RuntimeKey);
            if (world.RuntimeKey == 0) BeforeStep = AfterStep = null;
            if (_installed && Worlds.Count == 0) { Install(false); _installed = false; }
        }

        public static bool Destroy(uint runtimeKey)
        {
            var world = Get(runtimeKey);
            if (world == null) return false;
            world.Shutdown();
            return true;
        }
        public static void Shutdown() => Destroy(0);
        public static void ShutdownAll()
        {
            if (_closing) return;
            _closing = true;
            try
            {
                var snapshot = new List<LuauFlowWorldContext>(Worlds.Values);
                foreach (var world in snapshot) world.Dispose();
                BeforeStep = AfterStep = null;
            }
            finally { _closing = false; }
        }
        private static void Tick()
        {
            // A hook may dispose any context. Continue at the next greater key.
            for (int i = 0; i < Worlds.Count;)
            {
                var world = Worlds.Values[i];
                world.Tick();
                while (i > 0 && (i >= Worlds.Count || Worlds.Keys[i - 1] > world.RuntimeKey)) --i;
                while (i < Worlds.Count && Worlds.Keys[i] <= world.RuntimeKey) ++i;
            }
        }
#if UNITY_EDITOR
        [InitializeOnLoadMethod]
        private static void InstallEditorHooks()
        {
            // Script reload during Play can install a new domain without
            // repeating SubsystemRegistration. Restore ownership and cleanup.
            _diagnosticThread = Environment.CurrentManagedThreadId;
            AssemblyReloadEvents.beforeAssemblyReload -= ShutdownAll;
            AssemblyReloadEvents.beforeAssemblyReload += ShutdownAll;
            EditorApplication.playModeStateChanged -= PlayModeChanged;
            EditorApplication.playModeStateChanged += PlayModeChanged;
        }

        private static void PlayModeChanged(PlayModeStateChange state)
        {
            if (state != PlayModeStateChange.ExitingPlayMode) return;
            _diagnosticThread = 0;
            ShutdownAll();
        }
#endif
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            ShutdownAll();
            Application.quitting -= ShutdownAll;
            Application.quitting += ShutdownAll;
#if UNITY_EDITOR
            InstallEditorHooks();
#endif
        }

        public static void Log(byte level, string message)
        {
            if (level >= 3) Debug.LogError(message);
            else if (level >= 2) Debug.LogWarning(message);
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

    }

    public sealed class LuauFlowWorldContext : IDisposable
    {
        public uint RuntimeKey { get; }
        internal LuauFlowWorldContext(uint key) { RuntimeKey = key; }
        public void Reboot()
        {
            if (_starting || Current == null) throw new InvalidOperationException("World unavailable");
            Current.Reboot();
        }
        public LuauFlowRuntime Current { get; private set; }
        public event Action BeforeStep;
        public event Action AfterStep;
        private LuauFlowStepDriverToken _driver;
        private uint _frame;
        private ulong _runtimeId;
        private bool _driving, _hasFrame, _claimed, _starting;
        private LuauFlowRuntime _configuring;
        internal Func<uint, double, LfStepStatus> ClaimDriver(LuauFlowRuntime runtime)
        {
            if (runtime == null || _configuring != runtime || !runtime.IsOwner || _claimed ||
                runtime.DriverMode == LuauFlowStepDriverMode.EnginePlayerLoop)
                throw new InvalidOperationException("Driver must be claimed once by the configured host");
            _claimed = true;
            return (frame, dt) => Step(runtime, frame, dt);
        }
#if UNITY_EDITOR
        private FileSystemWatcher _watcher;
        private string _scriptRoot;
        private LfDebugStop _paused;
        private bool _resumeRequested;
        private LfDebugResumeMode _resumeMode;

        private bool HasPausedFrame => Current != null && Current.IsOwner &&
            Current.State == LfRuntimeState.DebugPaused && _paused.PauseId != 0 &&
            _paused.RuntimeId == Current.RuntimeId && _runtimeId == Current.RuntimeId;

        // The debugger can request continuation, but cannot advance a world.
        // Detach cancels any pending single-step and permits an ordinary continue.
        public bool DebugResumePending => HasPausedFrame && (_resumeRequested || !Current.DebuggerAttached);

        public bool RequestDebugResume(in LfDebugStop stop, LfDebugResumeMode mode = LfDebugResumeMode.Continue)
        {
            if (!HasPausedFrame || _resumeRequested || LuauFlowWorld.Driving || _driving ||
                (uint)mode > (uint)LfDebugResumeMode.StepOut || !Current.TryGetDebugStop(out var active) ||
                active.PauseId != _paused.PauseId || stop.PauseId != active.PauseId ||
                stop.RuntimeId != active.RuntimeId || stop.FrameIndex != active.FrameIndex ||
                stop.DeltaTime != active.DeltaTime || stop.Reason != active.Reason) return false;
            _resumeMode = mode;
            _resumeRequested = true;
            return true;
        }

        private void CancelContinuation()
        {
            _paused = default;
            _resumeRequested = false;
        }

        internal string EditorScriptRoot => _scriptRoot;
        internal bool EditorPackageScripts { get; private set; }
        internal LfRuntimeLimits EditorLimits { get; private set; }
        internal ulong EditorVMByteLimit { get; private set; }
        private readonly ConcurrentQueue<(object Source, ulong Generation, string Path)> Changes = new();
#endif

        internal LuauFlowRuntime Start(LuauFlowOptions options, Action<LuauFlowRuntime> configure)
        {
            if (Current != null || _starting || _driving)
                throw new InvalidOperationException("World already started or transitioning");
            _starting = true;
            LuauFlowRuntime runtime = null;
            try
            {
#if UNITY_EDITOR
                if (options?.EnableDebugger == true && !EditorApplication.isPlaying)
                    throw new InvalidOperationException("LuauFlow debugging requires Editor Play Mode.");
                // Capture the same value as Runtime.Create before any query
                // provider or configure callback can change the caller's options.
                EditorLimits = options?.Policy?.Limits ?? default;
                EditorVMByteLimit = (options?.MaxVMMemoryMB ?? 0u) * 1024UL * 1024UL;
#else
                if (options?.EnableDebugger == true)
                    throw new InvalidOperationException("LuauFlow debugging requires Editor Play Mode.");
#endif
                options = LuauFlowWorld.PrepareOptions(options);
                runtime = LuauFlowRuntime.Create(options);
                _driver = runtime.RegisterDriver(options.Driver);
                _claimed = false;
                Current = runtime;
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

#if UNITY_EDITOR
                if (runtime.DebuggerEnabled) runtime.OnRuntimeUnavailable += (_, _) => CancelContinuation();
                _scriptRoot = (options.Source as UnityScriptSource)?.Root ?? (options.Source as DirectoryScriptSource)?.Root;
                EditorPackageScripts = options.Source is UnityScriptSource;
                var watchRoot = EditorPackageScripts ? Path.Combine(_scriptRoot, "Game") : _scriptRoot;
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

        internal void Tick()
        {
            if (Current == null || Current.DriverMode != LuauFlowStepDriverMode.EnginePlayerLoop) return;
            Step(Current, _runtimeId == Current.RuntimeId ? _frame + 1 : 1, Time.fixedDeltaTime);
        }

        private LfStepStatus Step(LuauFlowRuntime runtime, uint frame, double dt)
        {
            if (LuauFlowRuntime.InRuntimeCallback || !runtime.IsOwner || _driving || LuauFlowWorld.Driving) return LfStepStatus.Busy;
            if (runtime != Current) return LfStepStatus.InvalidState;
#if UNITY_EDITOR
            bool resume = HasPausedFrame;
            if (resume)
            {
                if (frame != _paused.FrameIndex ||
                    (runtime.DriverMode == LuauFlowStepDriverMode.ExternalLogicFrame && dt != _paused.DeltaTime))
                    return LfStepStatus.InvalidArgument;
                if (!DebugResumePending) return LfStepStatus.DebugPaused;
            }
            else
#endif
            if (!runtime.CanUse) return LfStepStatus.InvalidState;
            if (_runtimeId != runtime.RuntimeId) { _hasFrame = false; _frame = 0; _runtimeId = runtime.RuntimeId; }
            if (_hasFrame && unchecked((int)(frame - _frame)) <= 0) return LfStepStatus.InvalidArgument;
            LuauFlowWorld.Driving = _driving = true;
            try
            {
                LfStepStatus status;
#if UNITY_EDITOR
                if (resume)
                {
                    var mode = runtime.DebuggerAttached ? _resumeMode : LfDebugResumeMode.Continue;
                    status = runtime.ResumeStep(_driver, _paused, mode);
                    if (status != LfStepStatus.Busy) CancelContinuation();
                }
                else
#endif
                {
#if UNITY_EDITOR
                    if (!ApplyChanges(runtime)) return LfStepStatus.Busy;
#endif
                    if (runtime != Current || _runtimeId != runtime.RuntimeId || !runtime.CanUse)
                        return LfStepStatus.Busy;
                    BeforeStep?.Invoke();
                    if (RuntimeKey == 0) LuauFlowWorld.RaiseBefore();
                    if (Current != runtime || _runtimeId != runtime.RuntimeId) return LfStepStatus.Busy;
                    status = runtime.ExecuteStep(_driver, frame, dt);
                }
#if UNITY_EDITOR
                if (status == LfStepStatus.DebugPaused && !runtime.TryGetDebugStop(out _paused))
                    throw new InvalidOperationException("Missing LuauFlow paused frame.");
#endif
                if (status == LfStepStatus.Ok && Current == runtime && _runtimeId == runtime.RuntimeId)
                { _frame = frame; _hasFrame = true; AfterStep?.Invoke(); if (RuntimeKey == 0) LuauFlowWorld.RaiseAfter(); }
                return status;
            }
            catch (Exception e) { runtime.Fault(e); Debug.LogException(e); return LfStepStatus.Faulted; }
            finally { LuauFlowWorld.Driving = _driving = false; }
        }

#if UNITY_EDITOR
        private bool ApplyChanges(LuauFlowRuntime runtime)
        {
            while (Changes.TryDequeue(out var change))
            {
                if (change.Source != _watcher || change.Generation != runtime.RuntimeId || !change.Path.EndsWith(".luau", StringComparison.Ordinal) ||
                    Path.GetFileName(change.Path).Length <= 5) continue;
                var name = Path.GetRelativePath(_scriptRoot, change.Path).Replace('\\','/');
                var prefix = name.StartsWith("Game/") ? "@game/" : name.StartsWith("Generated/") ? "@luauflow-gen/" : "@luauflow/";
                var module = name.Substring(name.IndexOf('/')+1);
                var result = runtime.HotReload(prefix + module.Substring(0, module.Length-5));
                if (runtime != Current || _runtimeId != runtime.RuntimeId || !runtime.CanUse) return false;
                if (result.Status != 0) Debug.LogWarning(result.Diagnostic);
            }
            return true;
        }

        private void Changed(object sender, FileSystemEventArgs args) => Changes.Enqueue((sender, Current?.RuntimeId ?? 0UL, args.FullPath));
#endif
        public void Dispose() => Shutdown();
        public void Shutdown()
        {
            if (_starting) throw new InvalidOperationException("Cannot shut down during startup");
            if (Current == null) Detach();
            else Current.Dispose();
        }

        private void Detach()
        {
#if UNITY_EDITOR
            _watcher?.Dispose();
            _watcher = null;
            while (Changes.TryDequeue(out _)) { }
#endif
            Current = null;
            BeforeStep = AfterStep = null;
            _driver = default;
            _claimed = false;
            LuauFlowWorld.Remove(this);
        }
    }
}

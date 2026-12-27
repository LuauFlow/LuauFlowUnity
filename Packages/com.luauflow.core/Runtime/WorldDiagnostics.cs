// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using LuauFlow.Runtime;
using UnityEditor;

namespace LuauFlow.Unity.Core
{
    /// <summary>One observation of a specific Play Mode runtime generation.</summary>
    public readonly struct LuauFlowWorldSnapshot
    {
        public readonly uint Key;
        public readonly ulong RuntimeId;
        public readonly LfRuntimeState State;
        public readonly LuauFlowStepDriverMode Driver;
        public readonly LfRuntimeStats Stats;
        public readonly LfRuntimeResourceStats Resources;
        public readonly LfRuntimeLimits Limits;
        public readonly ulong VMByteLimit; // Zero when the SDK default was requested.
        public readonly LfRuntimeFaultInfo Fault;
        public readonly bool HasStats, HasResources, HasFault;
        public readonly long ManagedTicks, DispatchTicks;
        public readonly string LastError;

        internal LuauFlowWorldSnapshot(LuauFlowWorldContext world, LuauFlowRuntime runtime)
        {
            Key = world.RuntimeKey;
            RuntimeId = runtime.RuntimeId;
            State = runtime.State;
            Driver = runtime.DriverMode;
            Limits = world.EditorLimits;
            VMByteLimit = world.EditorVMByteLimit;
            ManagedTicks = runtime.LastManagedStepTicks;
            DispatchTicks = runtime.LastDispatchTicks;
            HasStats = runtime.TryGetStats(out Stats);
            HasResources = runtime.TryGetResourceStats(out Resources);
            HasFault = runtime.TryGetFaultInfo(out Fault);
            LastError = runtime.LastError?.Message ?? string.Empty;
        }
    }

    public static partial class LuauFlowWorld
    {
        // Capture from Unity callbacks, never from the first caller of the API.
        // SubsystemRegistration also runs when domain reload is disabled.
        private static volatile int _diagnosticThread;

        private static bool CanInspectWorlds => Environment.CurrentManagedThreadId == _diagnosticThread &&
            !Driving && !_starting && !_closing && !LuauFlowRuntime.InRuntimeCallback &&
            EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode;

        private static bool CanInspectRuntime(LuauFlowRuntime runtime)
        {
            if (runtime == null || !runtime.IsOwner || runtime.RuntimeId == 0) return false;
            if (runtime.State == LfRuntimeState.Running) return runtime.CanUse;
            if (runtime.State != LfRuntimeState.Faulted && runtime.State != LfRuntimeState.DebugPaused) return false;
            // Faulted instances remain inspectable after the unavailable
            // notifications finish. CanUse alone would reject every fault.
            try { runtime.RequireOwner(); return true; }
            catch (InvalidOperationException) { return false; }
        }

        /// <summary>Replace the caller's list with sorted inspectable keys.
        /// A single transitioning instance does not hide the other worlds.</summary>
        public static bool CopyRuntimeKeys(List<uint> keys)
        {
            if (keys == null) return false;
            keys.Clear();
            if (!CanInspectWorlds) return false;
            for (int i = 0; i < Worlds.Count; ++i)
            {
                if (CanInspectRuntime(Worlds.Values[i].Current)) keys.Add(Worlds.Keys[i]);
            }
            return true;
        }

        /// <summary>Sample on demand between frames. Neither zero nor a stale
        /// generation selects an alternative instance.</summary>
        public static bool TrySample(uint key, ulong runtimeId, out LuauFlowWorldSnapshot snapshot)
        {
            snapshot = default;
            if (!CanInspectWorlds || runtimeId == 0 || !Worlds.TryGetValue(key, out var world)) return false;
            var runtime = world.Current;
            if (!CanInspectRuntime(runtime) || runtime.RuntimeId != runtimeId) return false;
            var sample = new LuauFlowWorldSnapshot(world, runtime);
            // Native inspection can also reject a borrowed window. Publish
            // nothing if the instance transitioned while formatting an error.
            if ((!sample.HasStats && !sample.HasResources) || (sample.HasFault && sample.Fault.RuntimeId != runtimeId) ||
                !CanInspectWorlds || !ReferenceEquals(Get(key), world) || !ReferenceEquals(world.Current, runtime) ||
                runtime.RuntimeId != runtimeId || runtime.State != sample.State)
                return false;
            snapshot = sample;
            return true;
        }
    }
}
#endif

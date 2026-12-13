// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System.Collections.Generic;
using System.Collections.Concurrent;
using LuauFlow.Object;
using LuauFlow.Protocol;
using LuauFlow.Protocol.Core;
using LuauFlow.Runtime;
using LuauFlow.Unity.Core;
using UnityEngine;

namespace LuauFlow.Unity.Object
{
    public sealed class LuauFlowAgent : MonoBehaviour, ILuauFlowObjectBinding
    {
        public string ScriptName = "Agent";
        public uint Flags;
        public bool AutoRegister = true;
        public string Script => ScriptName;
        public uint SpawnFlags => Flags;
        public LfHandle Handle { get; private set; }
        public static LuauFlowObjectHost Host { get; private set; }
        private static readonly List<LuauFlowAgent> Enabled = new List<LuauFlowAgent>();
        private static bool _bindPending;
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            Enabled.Clear();
            Host = null;
            _bindPending = false;
            while (Receipts.TryDequeue(out _)) { }
        }
        private static readonly ConcurrentQueue<(LuauFlowActionTicket Ticket, ActionResult Result)> Receipts = new();
        public static void Configure(LuauFlowRuntime runtime)
        {
            Host = new LuauFlowObjectHost(runtime);
            LuauFlowWorld.BeforeStep += Drain;
            _bindPending = true;
            runtime.OnRuntimeUnavailable += Clear;
            runtime.OnDisposed += Disposed;
        }
        private static void Clear(ulong id, LfUnavailableReason reason)
        {
            while (Receipts.TryDequeue(out _)) { }
            _bindPending = true;
        }
        private static void Disposed()
        {
            LuauFlowWorld.BeforeStep -= Drain;
            Host = null;
        }
        public static void Complete(LuauFlowActionTicket ticket, ActionResult result) => Receipts.Enqueue((ticket,result));
        private static void Drain()
        {
            if (_bindPending && LuauFlowWorld.Current?.SpawnPolicy == EntitySpawnPolicy.HostLifecycleAuto)
            {
                _bindPending = false;
                for (int i=Enabled.Count-1; i>=0; i--)
                {
                    var agent = Enabled[i];
                    if (agent != null && agent.isActiveAndEnabled && agent.AutoRegister && agent.Handle.Raw == 0)
                        Host.Bind(agent);
                }
            }
            Host?.Drain();
            while (Receipts.TryDequeue(out var receipt)) Host?.Submit(receipt.Ticket,receipt.Result);
        }
        private void OnEnable()
        {
            Enabled.Add(this);
            if (AutoRegister && Handle.Raw == 0 && LuauFlowWorld.Current?.SpawnPolicy == EntitySpawnPolicy.HostLifecycleAuto)
                Host?.Bind(this);
        }
        private void OnDisable()
        {
            Enabled.Remove(this);
            if (Handle.Raw != 0) Host?.Unbind(Handle, this);
        }
        public void CollectExecutors(List<ILuauFlowIntentExecutor> executors) => GetComponents(executors);
        public void OnBound(LfHandle handle) => Handle = handle;
        public void OnUnbound(LfHandle handle) { if (Handle.Raw == handle.Raw) Handle = default; }
    }
}

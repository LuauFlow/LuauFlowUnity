// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System.Collections.Generic;
using LuauFlow.Object;
using LuauFlow.Protocol;
using LuauFlow.Protocol.Core;
using LuauFlow.Runtime;
using LuauFlow.Unity.Core;
using UnityEngine;

namespace LuauFlow.Unity.Object
{
    [DisallowMultipleComponent]
    public sealed class LuauFlowAgent : MonoBehaviour, ILuauFlowObjectBinding, ILuauFlowBindingOwner
    {
        public string ScriptName = "Agent";
        public uint Flags;
        public bool AutoRegister = true;
        public string Script => ScriptName;
        public uint SpawnFlags => Flags;
        public LfHandle Handle { get; private set; }
        public uint RuntimeKey;
        private uint _enabledKey;
        public static LuauFlowObjectHost Host => GetHost(0);
        public static LuauFlowObjectHost GetHost(uint key) => Hosts.TryGetValue(key, out var h) ? h.Host : null;
        private static readonly Dictionary<uint, Router> Hosts = new();
        private static readonly Dictionary<uint, List<LuauFlowAgent>> Enabled = new();
        private static readonly Dictionary<ulong, Router> Generations = new();
        private sealed class Router
        {
            internal readonly LuauFlowObjectHost Host;
            private readonly LuauFlowWorldContext _world;
            private bool _pending = true;
            internal Router(LuauFlowRuntime runtime, LuauFlowWorldContext world)
            {
                _world = world;
                Host = new LuauFlowObjectHost(runtime);
                world.BeforeStep += Drain;
                runtime.OnRuntimeUnavailable += Clear;
                runtime.OnDisposed += Disposed;
            }
            private void Clear(ulong id, LfUnavailableReason reason)
            {
                lock (Generations) Generations.Remove(id);
                _pending = true;
            }
            private void Disposed()
            {
                _world.BeforeStep -= Drain;
                Hosts.Remove(_world.RuntimeKey);
            }
            private void Drain()
            {
                var runtime = _world.Current;
                if (_pending && runtime != null && runtime.CanUse)
                {
                    _pending = false;
                    lock (Generations) Generations[runtime.RuntimeId] = this;
                    if (runtime.SpawnPolicy == EntitySpawnPolicy.HostLifecycleAuto &&
                        Enabled.TryGetValue(_world.RuntimeKey, out var agents))
                    {
                        foreach (var agent in agents.ToArray())
                            if (agent != null && agent.isActiveAndEnabled && agent.AutoRegister &&
                                agent.Handle.Raw == 0 && agent._enabledKey == _world.RuntimeKey)
                                agent.TryBind(runtime, Host);
                    }
                }
                Host.Drain();
            }
        }
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            Enabled.Clear();
            Hosts.Clear();
            lock (Generations) Generations.Clear();
        }
        public static void Configure(LuauFlowRuntime runtime)
        {
            var world = LuauFlowWorld.ContextFor(runtime);
            Hosts.Add(world.RuntimeKey, new Router(runtime, world));
        }
        public static void Complete(LuauFlowActionTicket ticket, ActionResult result)
        {
            lock (Generations)
                if (Generations.TryGetValue(ticket.RuntimeId, out var router))
                    router.Host.EnqueueCompletion(ticket, result);
        }
        public bool AcceptsRuntime(LuauFlowRuntime runtime) =>
            RuntimeKey == _enabledKey && LuauFlowWorld.Get(_enabledKey)?.Current == runtime;

        private void TryBind(LuauFlowRuntime runtime, LuauFlowObjectHost host)
        {
            if (host == null || !AcceptsRuntime(runtime)) return;
            if (runtime.InternName(ScriptName) == 0)
            {
                Debug.LogWarning("LuauFlow script name rejected for RuntimeKey " + _enabledKey, this);
                return;
            }
            try { host.Bind(this); }
            catch (LuauFlowEntityLimitException)
            {
                Debug.LogWarning("LuauFlow entity limit reached for RuntimeKey " + _enabledKey, this);
            }
        }
        private void OnEnable()
        {
            _enabledKey = RuntimeKey;
            if (!Enabled.TryGetValue(_enabledKey, out var agents))
                Enabled.Add(_enabledKey, agents = new List<LuauFlowAgent>());
            agents.Add(this);
            var runtime = LuauFlowWorld.Get(_enabledKey)?.Current;
            if (AutoRegister && Handle.Raw == 0 && runtime != null && runtime.CanUse &&
                runtime.SpawnPolicy == EntitySpawnPolicy.HostLifecycleAuto) TryBind(runtime, GetHost(_enabledKey));
        }
        private void OnDisable()
        {
            if (Enabled.TryGetValue(_enabledKey, out var agents))
            {
                agents.Remove(this);
                if (agents.Count == 0) Enabled.Remove(_enabledKey);
            }
            if (Handle.Raw != 0) GetHost(_enabledKey)?.Unbind(Handle, this);
        }
        public void CollectExecutors(List<ILuauFlowIntentExecutor> executors) => GetComponents(executors);
        public void OnBound(LfHandle handle) => Handle = handle;
        public void OnUnbound(LfHandle handle) { if (Handle.Raw == handle.Raw) Handle = default; }
    }
}

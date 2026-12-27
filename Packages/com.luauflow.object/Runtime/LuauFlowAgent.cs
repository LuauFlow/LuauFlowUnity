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
#if UNITY_EDITOR
        // Hide a disabled shell's old handle immediately. The original host
        // retains its exclusive binding until the suspended VM can release it.
        private LfHandle _retiring;
#endif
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
#if UNITY_EDITOR
            private readonly List<(ulong Generation, LfHandle Handle, LuauFlowAgent Agent)> _unbind = new();
            private readonly List<LuauFlowAgent> _bind = new();
#endif
            internal Router(LuauFlowRuntime runtime, LuauFlowWorldContext world)
            {
                _world = world;
                Host = new LuauFlowObjectHost(runtime);
                world.BeforeStep += Drain;
#if UNITY_EDITOR
                if (runtime.DebuggerEnabled) runtime.Outbound += BeforeDispatch;
#endif
                runtime.OnRuntimeUnavailable += Clear;
                runtime.OnDisposed += Disposed;
            }
#if UNITY_EDITOR
            internal bool DeferUnbind(LuauFlowAgent agent)
            {
                var runtime = _world.Current;
                if (runtime == null || runtime.State != LfRuntimeState.DebugPaused ||
                    runtime.SpawnPolicy != EntitySpawnPolicy.HostLifecycleAuto) return false;
                _unbind.Add((runtime.RuntimeId, agent.Handle, agent));
                agent._retiring = agent.Handle;
                agent.Handle = default;
                return true;
            }

            private void BeforeDispatch(in LfOutboundFrame frame)
            {
                var runtime = _world.Current;
                foreach (var change in _unbind)
                {
                    // A destroyed Unity object compares equal to null. Its managed
                    // identity is still required to release this exact binding.
                    if (runtime.RuntimeId != change.Generation || !runtime.CanUse) break;
                    if (change.Agent._retiring.Raw != change.Handle.Raw) continue;
                    if (!Host.Unbind(change.Handle, change.Agent))
                        throw new System.InvalidOperationException("Failed to release a suspended LuauFlow agent");
                }
                _unbind.Clear();
            }

            internal void ScheduleBinding(LuauFlowAgent agent)
            {
                // Startup and reboot already visit all enabled agents. Otherwise
                // bind only the affected shells at this world's next BeforeStep.
                if (!_pending && _world.Current?.SpawnPolicy == EntitySpawnPolicy.HostLifecycleAuto &&
                    !_bind.Contains(agent)) _bind.Add(agent);
            }
#endif
            private void Clear(ulong id, LfUnavailableReason reason)
            {
                lock (Generations) Generations.Remove(id);
#if UNITY_EDITOR
                _unbind.Clear();
                _bind.Clear();
#endif
                _pending = true;
            }
            private void Disposed()
            {
                _world.BeforeStep -= Drain;
#if UNITY_EDITOR
                if (_world.Current != null) _world.Current.Outbound -= BeforeDispatch;
#endif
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
#if UNITY_EDITOR
                if (_bind.Count != 0 && runtime != null && runtime.CanUse)
                {
                    var generation = runtime.RuntimeId;
                    for (int i = 0; i < _bind.Count; ++i)
                    {
                        var agent = _bind[i];
                        if (agent != null && agent.isActiveAndEnabled && agent.AutoRegister &&
                            agent.Handle.Raw == 0 && agent._enabledKey == _world.RuntimeKey)
                            agent.TryBind(runtime, Host);
                        if (runtime.RuntimeId != generation || !runtime.CanUse) return;
                    }
                    _bind.Clear();
                }
#endif
                Host.Drain();
            }
        }
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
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
#if UNITY_EDITOR
            if (_retiring.Raw != 0) return;
#endif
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
#if UNITY_EDITOR
            if (AutoRegister && runtime?.State == LfRuntimeState.DebugPaused &&
                Hosts.TryGetValue(_enabledKey, out var router)) router.ScheduleBinding(this);
#endif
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
            if (Handle.Raw == 0 || !Hosts.TryGetValue(_enabledKey, out var router)) return;
#if UNITY_EDITOR
            if (router.DeferUnbind(this)) return;
#endif
            router.Host.Unbind(Handle, this);
        }
        public void CollectExecutors(List<ILuauFlowIntentExecutor> executors) => GetComponents(executors);
        public void OnBound(LfHandle handle) => Handle = handle;
        public void OnUnbound(LfHandle handle)
        {
            if (Handle.Raw == handle.Raw) Handle = default;
#if UNITY_EDITOR
            if (_retiring.Raw != 0 && _retiring.Raw == handle.Raw)
            {
                _retiring = default;
                // OnEnable may already have selected another runtime. Never
                // create a binding in it from the old world's dispatch callback.
                if (this != null && isActiveAndEnabled && AutoRegister &&
                    Hosts.TryGetValue(_enabledKey, out var router)) router.ScheduleBinding(this);
            }
#endif
        }
    }
}

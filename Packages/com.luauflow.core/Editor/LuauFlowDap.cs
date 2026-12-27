// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.IO;
using LuauFlow.Runtime;
using UnityEditor;

namespace LuauFlow.Unity.Core.Editor
{
    /// <summary>Opt-in Play Mode server for one explicitly selected Runtime generation.</summary>
    [InitializeOnLoad]
    public static class LuauFlowDap
    {
        private static readonly int Owner = Environment.CurrentManagedThreadId;
        private static DapTransport _listener;
        private static DapSession _client;
        private static long _connection;
        private static LuauFlowWorldContext _world;
        private static LuauFlowRuntime _runtime;
        private static ulong _generation;
        private static DapPaths _paths;
        private static bool _stopping;
        private static string _detail = "Stopped";

        static LuauFlowDap() { }
        public static bool Listening => _listener != null;
        public static int Port => _listener?.Port ?? 0;
        public static bool Attached => _client?.Attached == true;
        public static string Status
        {
            get
            {
                if (!Listening) return _detail;
                var label = $"127.0.0.1:{Port}   Key {_world.RuntimeKey}   Runtime {_generation}";
                if (_world.DebugResumePending && _runtime.DriverMode == LuauFlowStepDriverMode.ExternalLogicFrame)
                    return label + "\nWaiting for the external driver to repeat the suspended frame and delta time.";
                if (!Attached) return label + "\n" + _detail;
                return label + "\n" + (_runtime.State == LfRuntimeState.DebugPaused ? "Paused" : "Attached");
            }
        }

        public static bool Start(uint key, ulong runtimeId, int port, string clientScriptRoot = null)
        {
            if (Environment.CurrentManagedThreadId != Owner || Listening || _stopping) return false;
            if (!LuauFlowWorld.TrySample(key, runtimeId, out var state) || state.State != LfRuntimeState.Running)
            {
                _detail = "Select a running instance in Play Mode.";
                return false;
            }
            var world = LuauFlowWorld.Get(key);
            var runtime = world.Current;
            if (!runtime.DebuggerEnabled || runtime.DebuggerAttached)
            {
                _detail = runtime.DebuggerAttached ? "Another debugger is attached." :
                    "Set EnableDebugger before starting a non-deterministic Runtime in Play Mode.";
                return false;
            }
            try
            {
                var paths = new DapPaths(world, clientScriptRoot);
                _listener = new DapTransport(port);
                _world = world;
                _runtime = runtime;
                _generation = runtimeId;
                _paths = paths;
                _detail = "Waiting for a client";
                runtime.OnRuntimeUnavailable += Unavailable;
                EditorApplication.update += Pump;
                AssemblyReloadEvents.beforeAssemblyReload += Stop;
                EditorApplication.playModeStateChanged += ModeChanged;
                EditorApplication.quitting += Stop;
                return true;
            }
            catch (Exception e)
            {
                Close($"Unable to listen on 127.0.0.1:{port}. {e.Message}");
                return false;
            }
        }

        private static void ModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingPlayMode || state == PlayModeStateChange.EnteredEditMode) Stop();
        }

        private static void Unavailable(ulong id, LfUnavailableReason reason)
        {
            if (_generation == id) Close($"Runtime {id} ended ({reason}). Select a new instance to reconnect.");
        }

        public static void Stop()
        {
            if (Environment.CurrentManagedThreadId != Owner || !Listening) return;
            // A project hook may stop the server during dispatch. Detach at the
            // next safe point so no debugger remains armed without a client.
            if (LuauFlowWorld.Driving || LuauFlowRuntime.InRuntimeCallback) { _stopping = true; return; }
            Close("Stopped");
        }

        private static void Close(string detail)
        {
            _stopping = true;
            // Entity lifecycle hooks can also run between steps inside a
            // managed Runtime call. Keep the listener and pump until detach succeeds.
            if (_client != null && !_client.TryDetach()) return;
            EditorApplication.update -= Pump;
            AssemblyReloadEvents.beforeAssemblyReload -= Stop;
            EditorApplication.playModeStateChanged -= ModeChanged;
            EditorApplication.quitting -= Stop;
            if (_runtime != null) _runtime.OnRuntimeUnavailable -= Unavailable;
            try { DropClient(false); }
            finally
            {
                _listener?.Dispose();
                _listener = null;
                _world = null;
                _runtime = null;
                _paths = null;
                _generation = 0;
                _detail = detail;
                _stopping = false;
            }
        }

        private static bool DropClient(bool close)
        {
            if (_client != null && !_client.TryDetach())
            {
                _stopping = true;
                return false;
            }
            long connection = _connection;
            _client = null;
            _connection = 0;
            if (close && connection != 0) _listener?.CloseClient(connection);
            _detail = "Waiting for a client";
            return true;
        }

        private static void Send(string json)
        {
            if (_listener == null || !_listener.Send(_connection, json))
                throw new IOException("DAP client disconnected or exceeded its queue limit.");
        }

        private static void Pump()
        {
            if (!Listening || LuauFlowWorld.Driving || LuauFlowRuntime.InRuntimeCallback) return;
            if (_stopping || !EditorApplication.isPlayingOrWillChangePlaymode) { Stop(); return; }
            if (_world.Current != _runtime || _runtime.RuntimeId != _generation ||
                LuauFlowWorld.Get(_world.RuntimeKey) != _world)
            {
                Close("The selected Runtime was replaced.");
                return;
            }
            try
            {
                // Leave time for the other instances and for the original driver.
                for (int n = 0; n < 32 && _listener != null &&
                    _listener.TryRead(out long connection, out string json); ++n)
                {
                    if (json == null)
                    {
                        if (connection == _connection && !DropClient(false)) return;
                        continue;
                    }
                    if (_connection != connection)
                    {
                        if (!DropClient(true)) return;
                        _connection = connection;
                        _client = new DapSession(_world, Send, _paths.ToModule, _paths.ToFile);
                    }
                    if (!_client.Handle(json) && !DropClient(true)) return;
                }
                _client?.Poll();
            }
            catch (Exception error)
            {
                DropClient(true);
                _detail = error.Message;
            }
        }
    }
}

// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace LuauFlow.Unity.Core.Editor
{
    public sealed class DapDebuggerWindow : EditorWindow
    {
        private const string Menu = LuauFlowTools.Menu + "Runtime/DAP Debugger";
        private readonly List<uint> _keys = new();
        [SerializeField] private int _port = 4711;
        [SerializeField] private string _clientRoot = "";
        [NonSerialized] private uint _key;
        [NonSerialized] private ulong _id;
        [NonSerialized] private Vector2 _scroll;
        private double _next;

        [MenuItem(Menu, priority = 31)]
        private static void ShowDebugger()
        {
            var window = GetWindow<DapDebuggerWindow>("LuauFlow DAP");
            window.minSize = new Vector2(450, 290);
            window.Show();
        }

        [MenuItem(Menu, true)]
        private static bool CanOpen() => EditorApplication.isPlaying;

        private void OnEnable() => EditorApplication.update += Refresh;
        private void OnDisable()
        {
            EditorApplication.update -= Refresh;
            LuauFlowDap.Stop();
            _id = 0;
        }

        private void Refresh()
        {
            if (EditorApplication.timeSinceStartup < _next) return;
            _next = EditorApplication.timeSinceStartup + .25;
            if (!EditorApplication.isPlaying) _id = 0;
            Repaint();
        }

        private void OnGUI()
        {
            if (!EditorApplication.isPlaying)
            {
                EditorGUILayout.HelpBox("Enter Play Mode to attach a debugger.", MessageType.Info);
                return;
            }
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.LabelField("Local debug adapter", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(LuauFlowDap.Status, MessageType.Info);
            if (LuauFlowDap.Listening)
            {
                if (GUILayout.Button("Stop listening and detach")) LuauFlowDap.Stop();
            }
            else
            {
                EditorGUILayout.LabelField("Select a Runtime", EditorStyles.boldLabel);
                LuauFlowWorld.CopyRuntimeKeys(_keys);
                bool selected = false;
                foreach (var key in _keys)
                {
                    var runtime = LuauFlowWorld.Get(key).Current;
                    bool available = runtime.DebuggerEnabled && !runtime.DebuggerAttached && runtime.CanUse;
                    bool active = available && _key == key && _id == runtime.RuntimeId;
                    selected |= active;
                    string state = runtime.DebuggerEnabled ? runtime.State.ToString() : "Debugging disabled";
                    using (new EditorGUI.DisabledScope(!available))
                    {
                        if (GUILayout.Toggle(active, $"Key {key}    Runtime {runtime.RuntimeId}    {runtime.DriverMode}    {state}",
                            EditorStyles.radioButton) && !active)
                        {
                            _key = key;
                            _id = runtime.RuntimeId;
                            selected = true;
                        }
                    }
                }
                if (!selected)
                    EditorGUILayout.HelpBox("Choose a running non-deterministic instance created with EnableDebugger = true.", MessageType.Info);
                _port = EditorGUILayout.IntField("Loopback port", _port);
                _clientRoot = EditorGUILayout.TextField(new GUIContent("Client Scripts root",
                    "Optional absolute path on the client, containing Game. Leave empty for the running project."), _clientRoot);
                using (new EditorGUI.DisabledScope(!selected || _port < 1 || _port > 65535))
                    if (GUILayout.Button("Start listening")) LuauFlowDap.Start(_key, _id, _port, _clientRoot);
            }
            EditorGUILayout.EndScrollView();
        }
    }
}

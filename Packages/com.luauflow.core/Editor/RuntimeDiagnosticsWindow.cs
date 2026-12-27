// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using LuauFlow.Runtime;
using UnityEditor;
using UnityEngine;

namespace LuauFlow.Unity.Core.Editor
{
    public sealed class RuntimeDiagnosticsWindow : EditorWindow
    {
        private const string MenuPath = LuauFlowTools.Menu + "Runtime/Diagnostics";
        private const double Period = 0.25;
        [NonSerialized] private readonly List<uint> _keys = new List<uint>(8);
        [NonSerialized] private bool _listening, _selected, _expired, _showBudgets = true;
        [NonSerialized] private uint _key;
        [NonSerialized] private ulong _generation;
        [NonSerialized] private double _next;
        [NonSerialized] private Vector2 _scroll;
        public static long SampleCount { get; private set; }
        public bool HasSample { get; private set; }
        public LuauFlowWorldSnapshot Snapshot { get; private set; }
        public string FaultSummary
        {
            get
            {
                if (!HasSample) return string.Empty;
                var sample = Snapshot;
                if (!sample.HasFault) return sample.LastError;
                var f = sample.Fault;
                string native = $"Frame {f.FrameIndex}   {f.Kind} / {f.Phase}   Entity {f.EntityId}\n" +
                    $"{f.Module}  {f.Text}" + (f.Limit == LfResource.None ? "" : $"\n{f.Limit} usage {f.Usage}");
                return string.IsNullOrEmpty(sample.LastError) || sample.LastError == f.Text
                    ? native : native + "\n" + sample.LastError;
            }
        }

        [MenuItem(MenuPath, priority = 30)]
        private static void ShowDiagnostics() => Open();

        [MenuItem(MenuPath, true)]
        private static bool CanOpen() => EditorApplication.isPlaying;

        public static RuntimeDiagnosticsWindow Open()
        {
            if (!EditorApplication.isPlaying) throw new InvalidOperationException("Enter Play Mode to inspect a Runtime.");
            var window = GetWindow<RuntimeDiagnosticsWindow>("LuauFlow");
            window.minSize = new Vector2(530, 360);
            window.Show();
            return window;
        }

        private void OnEnable()
        {
            if (_listening) return;
            _listening = true;
            EditorApplication.playModeStateChanged += ModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            if (EditorApplication.isPlaying) StartSampling();
        }

        private void OnDisable() => Stop();

        private void Stop()
        {
            _listening = false;
            EditorApplication.playModeStateChanged -= ModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= Stop;
            StopSampling();
        }

        private void ModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredPlayMode) StartSampling();
            else if (state == PlayModeStateChange.ExitingPlayMode || state == PlayModeStateChange.EnteredEditMode)
                StopSampling();
            Repaint();
        }

        private void StartSampling()
        {
            _next = 0;
            EditorApplication.update -= Refresh;
            EditorApplication.update += Refresh;
        }

        private void StopSampling()
        {
            EditorApplication.update -= Refresh;
            ClearSelection();
            _keys.Clear();
        }

        private void ClearSelection(bool expired = false)
        {
            _selected = HasSample = false;
            _expired = expired;
            Snapshot = default;
        }

        public bool Select(uint key)
        {
            ClearSelection();
            if (!_listening || !EditorApplication.isPlaying || !LuauFlowWorld.CopyRuntimeKeys(_keys) ||
                !_keys.Contains(key)) return false;
            var runtime = LuauFlowWorld.Get(key)?.Current;
            if (runtime == null || runtime.RuntimeId == 0) return false;
            _key = key;
            _generation = runtime.RuntimeId;
            _selected = true;
            return SampleNow();
        }

        public bool SampleNow()
        {
            if (!_selected || !_listening || !EditorApplication.isPlaying) return false;
            if (!LuauFlowWorld.TrySample(_key, _generation, out var sample))
            {
                // A busy owner can be retried at the next frame boundary.
                // A removed or replaced generation requires explicit selection.
                if (!LuauFlowRuntime.InRuntimeCallback && !LuauFlowWorld.Driving &&
                    LuauFlowWorld.Get(_key)?.Current?.RuntimeId != _generation)
                    ClearSelection(true);
                return false;
            }
            Snapshot = sample;
            HasSample = true;
            ++SampleCount;
            return true;
        }

        private void Refresh()
        {
            if (!_listening || !EditorApplication.isPlaying || EditorApplication.timeSinceStartup < _next) return;
            _next = EditorApplication.timeSinceStartup + Period;
            if (!LuauFlowWorld.CopyRuntimeKeys(_keys)) return;
            if (_selected) SampleNow();
            Repaint();
        }

        private void OnGUI()
        {
            if (!EditorApplication.isPlaying)
            {
                EditorGUILayout.HelpBox("Enter Play Mode to inspect a LuauFlow Runtime.", MessageType.Info);
                return;
            }
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            string label = _selected ? $"RuntimeKey  {_key}     RuntimeId  {_generation}" : "Select Runtime";
            if (GUILayout.Button(label, EditorStyles.toolbarDropDown, GUILayout.ExpandWidth(true)))
            {
                var menu = new GenericMenu();
                foreach (var key in _keys)
                {
                    var current = LuauFlowWorld.Get(key)?.Current;
                    if (current == null || current.RuntimeId == 0) continue;
                    ulong id = current.RuntimeId;
                    menu.AddItem(new GUIContent($"Key {key}    ·    ID {id}    ·    {current.State}"),
                        _selected && key == _key && id == _generation, () =>
                        {
                            if (LuauFlowWorld.Get(key)?.Current?.RuntimeId == id) Select(key);
                            else ClearSelection(true);
                            Repaint();
                        });
                }
                if (menu.GetItemCount() == 0) menu.AddDisabledItem(new GUIContent("No active instances"));
                menu.ShowAsContext();
            }
            using (new EditorGUI.DisabledScope(!_selected))
                if (GUILayout.Button("Refresh", EditorStyles.toolbarButton, GUILayout.Width(64))) SampleNow();
            EditorGUILayout.EndHorizontal();

            if (!HasSample)
            {
                EditorGUILayout.HelpBox(_expired ? $"Key {_key}, ID {_generation} ended. Select a current instance." :
                    "Select a Runtime in the toolbar. Statistics refresh four times per second.", MessageType.Info);
                return;
            }

            var s = Snapshot;
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(s.State.ToString(), s.Driver.ToString(), EditorStyles.boldLabel);
            string fault = FaultSummary;
            if (!string.IsNullOrEmpty(fault)) EditorGUILayout.HelpBox(fault, MessageType.Error);
            if (s.HasStats)
            {
                var stats = s.Stats;
                Pair("Logical frame", stats.FrameIndex.ToString(), "VM step", $"{stats.NativeStepNanoseconds / 1e6:F3} ms");
                Pair("Managed step", Milliseconds(s.ManagedTicks), "Dispatch", Milliseconds(s.DispatchTicks));
                Pair("VM memory", Bytes(stats.VMBytes), "Peak", Bytes(stats.PeakVMBytes));
                Pair("Buffer overflows", stats.OverflowCount.ToString(), "Ghost drops", stats.GhostDrops.ToString());
            }
            else EditorGUILayout.HelpBox("The linked runtime does not expose frame statistics.", MessageType.Info);
            EditorGUILayout.Space();
            if (s.HasResources)
            {
                var r = s.Resources;
                var limits = s.Limits;
                Pair("Entities", r.Entities.Current.ToString(), "Peak", r.Entities.Peak.ToString());
                EditorGUILayout.LabelField("Policy denials", $"Modules {r.ModuleDenials}    Scripts {r.ScriptDenials}    Intents {r.IntentDenials}");
                _showBudgets = EditorGUILayout.Foldout(_showBudgets, "Resource budgets", true);
                if (_showBudgets)
                {
                    var header = GUILayoutUtility.GetRect(480, EditorGUIUtility.singleLineHeight, GUILayout.ExpandWidth(true));
                    GUI.Box(header, GUIContent.none, EditorStyles.toolbar);
                    var column = new Rect(header.x + 2, header.y, 116, header.height);
                    GUI.Label(column, "Resource", EditorStyles.miniBoldLabel);
                    column.x += column.width;
                    column.width = (header.width - column.width) / 5;
                    foreach (var title in Columns)
                    {
                        GUI.Label(column, title, EditorStyles.miniBoldLabel);
                        column.x += column.width;
                    }
                    Budget("Entities", r.Entities, limits.MaxEntities);
                    Budget("Queries", r.Queries, limits.MaxQueriesPerStep);
                    Budget("Inbound", r.Inbound, limits.MaxInboundMessagesPerStep);
                    Budget("Outbound", r.Outbound, limits.MaxOutboundMessagesPerStep);
                    Budget("Safepoints", r.Safepoints, limits.MaxExecutionSafepoints);
                    Budget("Module bytes", r.ModuleBytes, limits.MaxModuleBytes);
                    Budget("Modules", r.LoadedModules, limits.MaxLoadedModules);
                    Budget("Require depth", r.RequireDepth, limits.MaxRequireDepth);
                    Budget("Names", r.Names, limits.MaxInternedNames);
                    Budget("VM bytes", r.VMBytes, s.VMByteLimit);
                    EditorGUILayout.LabelField("—  No explicit limit or rejection recorded", EditorStyles.miniLabel);
                }
            }
            else EditorGUILayout.HelpBox("Resource statistics unavailable.", MessageType.Info);
            EditorGUILayout.EndScrollView();
        }

        private static readonly string[] Columns = { "Current", "Peak", "Limit", "Rejected", "First frame" };
        private static string Milliseconds(long ticks) => $"{ticks * 1000.0 / Stopwatch.Frequency:F3} ms";
        private static string Bytes(ulong value) => $"{value / 1048576.0:F2} MiB";

        private static void Pair(string label, string value, string other, string second)
        {
            using var row = new EditorGUILayout.HorizontalScope();
            GUILayout.Label(label, GUILayout.Width(112));
            GUILayout.Label(value, EditorStyles.boldLabel);
            GUILayout.Label(other, GUILayout.Width(92));
            GUILayout.Label(second, EditorStyles.boldLabel);
        }

        private static void Budget(string title, LfResourceUsage resource, ulong limit)
        {
            using var row = new EditorGUILayout.HorizontalScope();
            var rect = GUILayoutUtility.GetRect(410, EditorGUIUtility.singleLineHeight, GUILayout.ExpandWidth(true));
            if (resource.Rejections > 0)
                EditorGUI.DrawRect(rect, new Color(1f, 0.49f, 0.08f, 0.17f));
            else if (limit > 0)
                EditorGUI.DrawRect(new Rect(rect.x, rect.y, rect.width * Mathf.Clamp01((float)resource.Current / limit), rect.height),
                    new Color(0.15f, 0.6f, 0.9f, 0.18f));
            var cell = new Rect(rect.x + 2, rect.y, 116, rect.height);
            GUI.Label(cell, title);
            cell.x += cell.width;
            cell.width = (rect.width - cell.width) / 5;
            GUI.Label(cell, resource.Current.ToString());
            cell.x += cell.width;
            GUI.Label(cell, resource.Peak.ToString());
            cell.x += cell.width;
            GUI.Label(cell, limit == 0 ? "—" : limit.ToString());
            cell.x += cell.width;
            GUI.Label(cell, resource.Rejections.ToString(), resource.Rejections == 0 ? EditorStyles.label : EditorStyles.boldLabel);
            cell.x += cell.width;
            GUI.Label(cell, resource.Rejections == 0 ? "—" : resource.FirstFrame.ToString());
        }
    }
}

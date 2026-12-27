// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using LuauFlow.Runtime;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace LuauFlow.Unity.Core.Editor
{
    public static partial class LuauFlowTools
    {
        private static readonly Regex Diagnostic = new Regex(@"^(?<file>.+)\((?<line>[0-9]+),(?<col>[0-9]+)\):\s*(?<msg>.+)$");
        private static string RuntimeKeySetting => Key("QueryRuntime");
        private static string ProfileSetting => Key("QueryProfile");

        private static void AnalysisSettings(ToolSettings settings)
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Luau types", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("An empty list analyzes every declared profile on the project script root. " +
                "To select profiles, add one entry per profile. An empty script root inherits Scripts.", MessageType.Info);
            using var serialized = new SerializedObject(settings);
            EditorGUILayout.PropertyField(serialized.FindProperty("Analysis"), new GUIContent("Analysis targets"), true);
            if (serialized.ApplyModifiedProperties()) settings.SaveSettings();
            EditorGUILayout.LabelField("Compare with Play Mode", EditorStyles.miniBoldLabel);
            PathPreference("Runtime key", RuntimeKeySetting, "0");
            PathPreference("Declared profile", ProfileSetting, "Default");
        }

        private static void PathPreference(string label, string key, string fallback)
        {
            string old = EditorPrefs.GetString(key, fallback);
            string value = EditorGUILayout.TextField(label, old);
            if (value != old) EditorPrefs.SetString(key, value);
        }

        [MenuItem(Menu + "Luau/Export Types", priority = 20)]
        public static void ExportTypes() => RunAnalysis(true);

        [MenuItem(Menu + "Luau/Analyze", priority = 21)]
        public static void Analyze() => RunAnalysis(false);

        private static IEnumerable<(string Name, string Root, LuauFlowQueryCatalog Catalog)> AnalysisTargets()
        {
            var settings = ToolSettings.instance;
            var profiles = DiscoverQueryProfiles();
            var targets = settings.Analysis;
            if (targets == null || targets.Length == 0)
            {
                foreach (var pair in profiles)
                    yield return (pair.Key, settings.ScriptRoot, pair.Value);
                yield break;
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in targets)
            {
                if (target == null || string.IsNullOrWhiteSpace(target.Profile) ||
                    !profiles.TryGetValue(target.Profile, out var catalog))
                    throw new BuildFailedException($"Unknown Luau query profile '{target?.Profile}'. Check Project Settings > LuauFlow.");
                if (!seen.Add(target.Profile))
                    throw new BuildFailedException("Duplicate Luau analysis target " + target.Profile);
                if (target.Deterministic)
                    catalog = new LuauFlowQueryCatalog(catalog.Where(q => q.DeterministicAllowed).ToArray());
                yield return (target.Profile, string.IsNullOrWhiteSpace(target.ScriptRoot) ?
                    settings.ScriptRoot : target.ScriptRoot, catalog);
            }
        }

        private static void RunAnalysis(bool exportOnly)
        {
            var manifest = ReadManifest();
            if (!exportOnly) CheckLsp(manifest);
            var targets = AnalysisTargets().ToArray();
            var checkedRoots = new HashSet<string>(StringComparer.Ordinal);
            var failures = new List<string>();
            foreach (var target in targets)
            {
                if (checkedRoots.Add(target.Root))
                    CheckProjectProtocols(target.Root);
                try
                {
                    AnalyzeTarget(target.Name, target.Root, target.Catalog, exportOnly);
                }
                catch (BuildFailedException e)
                {
                    ReportDiagnostics(target.Name, e.Message);
                    failures.Add($"[{target.Name}] {e.Message}");
                }
            }
            if (failures.Count != 0)
                throw new BuildFailedException(string.Join("\n", failures));
            Debug.Log("LF_TYPES_STATIC_ONLY Dynamic query registrations are excluded. " +
                "Use Luau/Export Runtime Types in Play Mode to compare a specific world with its declaration.");
            Debug.Log((exportOnly ? "LF_TYPES_EXPORTED" : "LF_LUAU_ANALYZE_OK") +
                " profiles=" + string.Join(",", targets.Select(t => t.Name)));
        }

        private static void CheckProjectProtocols(string root)
        {
            var s = ToolSettings.instance;
            // A README or an empty protocol directory is common in Core-only
            // projects. Existing output still needs its original sources.
            string generated = Path.Combine(Project, root, "Game", "Generated");
            if (File.Exists(Path.Combine(generated, "_manifest.gen.luau")) ||
                ContainsProtocol(Path.Combine(Project, s.ProtocolRoot), "*.buffer.yaml") ||
                ContainsProtocol(generated, "*.buffer.gen.luau") ||
                ContainsProtocol(Path.Combine(Project, s.CSharpRoot), "*.buffer.gen.cs"))
                RunProtocols(true, root);
        }

        private static bool ContainsProtocol(string directory, string pattern)
        {
            if (!Directory.Exists(directory)) return false;
            // Delegate linked roots to the generator's path checks. Never
            // descend through a directory link just to decide whether to scan.
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return true;
            return Directory.EnumerateFiles(directory, pattern).Any() ||
                Directory.EnumerateDirectories(directory).Any(child => ContainsProtocol(child, pattern));
        }

        private static void AnalyzeTarget(string profile, string root, LuauFlowQueryCatalog catalog, bool exportOnly)
        {
            string file = Path.GetTempFileName();
            try
            {
                File.WriteAllText(file, CatalogJson(catalog), new UTF8Encoding(false));
                var args = new List<string>
                {
                    "-B", Path.Combine(Tools, "AnalyzeLuau.py"), "--project", Project,
                    "--scripts=" + root, "--package", Package, "--profile=" + profile, "--catalog", file
                };
                if (exportOnly) args.Add("--export-only");
                else { args.Add("--lsp"); args.Add(FindOnPath(Lsp)); }
                var output = Run("Luau analysis [" + profile + "]", Python, args);
                ReportDiagnostics(profile, output, true);
                Debug.Log($"LuauFlow [{profile}] Library/LuauFlow/Types/{profile}/luauflow.d.luau\n{output}");
            }
            finally { File.Delete(file); }
        }

        private static void ReportDiagnostics(string profile, string output, bool succeeded = false)
        {
            foreach (var line in output.Split('\n'))
            {
                var match = Diagnostic.Match(line.TrimEnd('\r'));
                if (!match.Success) continue;
                string path = match.Groups["file"].Value.Replace('\\', '/');
                string row = match.Groups["line"].Value;
                string link = Path.GetFullPath(Path.Combine(Project, path)).Replace('\\', '/');
                if (link.IndexOfAny(new[] { '"', '<', '>' }) >= 0) continue;
                string text = $"LF_LUAU_DIAGNOSTIC [{profile}] {line}\n<a href=\"{link}\" line=\"{row}\">{path}:{row}</a>";
                if (succeeded || match.Groups["msg"].Value.StartsWith("Warning:", StringComparison.Ordinal)) Debug.LogWarning(text);
                else Debug.LogError(text);
            }
        }

        [MenuItem(Menu + "Luau/Export Runtime Types", priority = 22)]
        public static void ExportRuntimeTypes()
        {
            if (!EditorApplication.isPlaying ||
                !uint.TryParse(EditorPrefs.GetString(RuntimeKeySetting, "0"), out var key))
                throw new BuildFailedException("Enter Play Mode and select a Runtime key under Project Settings > LuauFlow.");
            var world = LuauFlowWorld.Get(key);
            var runtime = world?.Current;
            if (runtime == null || !runtime.CanUse || runtime.QuerySignatures.RuntimeId != runtime.RuntimeId)
                throw new BuildFailedException($"No active LuauFlow Runtime for key {key}.");
            string profile = EditorPrefs.GetString(ProfileSetting, "Default");
            var target = AnalysisTargets().FirstOrDefault(t => t.Name == profile);
            if (target.Catalog == null)
                throw new BuildFailedException($"Select an analysis profile under Project Settings > LuauFlow. Unknown '{profile}'.");
            var actual = runtime.QuerySignatures;
            string name = $"Runtime-{key}-{actual.RuntimeId}";
            if (DiscoverQueryProfiles().Keys.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new BuildFailedException("Runtime export would overwrite a declared profile " + name);
            ReadManifest();
            var root = world.EditorScriptRoot;
            if (string.IsNullOrEmpty(root))
                throw new BuildFailedException("Runtime type export requires a directory script source.");
            AnalyzeTarget(name, Path.GetRelativePath(Project, root), actual, true);
            foreach (var item in actual)
                if (!target.Catalog.TryGet(item.Name, out _))
                    Debug.LogWarning($"LF_DYNAMIC_QUERY [{profile}] {item} is only registered in Runtime {key}/{actual.RuntimeId}.");
            var mismatches = target.Catalog.Where(q => !actual.TryGet(q.Name, out var live) || !q.Equals(live)).ToArray();
            if (mismatches.Length != 0)
                throw new BuildFailedException($"Missing or conflicting queries in Runtime {key}/{actual.RuntimeId}: " +
                    string.Join(", ", mismatches.Select(q => q.Name)));
            Debug.Log($"LF_RUNTIME_TYPES_EXPORTED {name} compared with {profile}");
        }
    }
}

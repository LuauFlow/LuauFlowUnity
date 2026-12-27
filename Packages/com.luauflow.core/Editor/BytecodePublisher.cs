// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LuauFlow.Runtime;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace LuauFlow.Unity.Core.Editor
{
    public static partial class LuauFlowTools
    {
        static partial void AdditionalSettings(ToolSettings settings)
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Player scripts", EditorStyles.boldLabel);
            settings.BytecodeEnabled = EditorGUILayout.Toggle("Publish bytecode only", settings.BytecodeEnabled);
            if (!settings.BytecodeEnabled)
            {
                EditorGUILayout.HelpBox("Players use source scripts. The Editor always uses source scripts.", MessageType.Info);
                return;
            }
            EditorGUILayout.HelpBox("Move Game outside StreamingAssets and Resources before building a Player. " +
                "Leave a query profile blank only if the project has one catalog profile.", MessageType.Info);
            settings.PublishOrdinary = EditorGUILayout.Toggle("Ordinary", settings.PublishOrdinary);
            if (settings.PublishOrdinary)
                settings.OrdinaryProfile = EditorGUILayout.TextField("Query profile", settings.OrdinaryProfile);
            settings.PublishDeterministic = EditorGUILayout.Toggle("Deterministic", settings.PublishDeterministic);
            if (settings.PublishDeterministic)
            {
                settings.DeterministicRoot = EditorGUILayout.TextField(new GUIContent("Deterministic scripts",
                    "Project-relative Scripts root containing Game. Leave empty to share the Scripts root."),
                    settings.DeterministicRoot);
                settings.DeterministicProfile = EditorGUILayout.TextField("Deterministic profile", settings.DeterministicProfile);
            }
            if (!settings.PublishOrdinary && !settings.PublishDeterministic)
                EditorGUILayout.HelpBox("Select at least one compilation profile.", MessageType.Error);
        }

        [MenuItem(Menu + "Build/Publish Bytecode", priority = 40)]
        public static void PublishBytecode() => StageBytecode();

        // Always run preflight, even if a previous manual publication exists. A
        // failed invocation cannot return an earlier staging path to the build.
        internal static string StageBytecode()
        {
            var s = ToolSettings.instance;
            if (!s.BytecodeEnabled) throw new BuildFailedException(
                "Enable Publish bytecode only in Project Settings > LuauFlow first.");
            if (!s.PublishOrdinary && !s.PublishDeterministic)
                throw new BuildFailedException("Select an ordinary or deterministic bytecode profile.");
            if (string.IsNullOrWhiteSpace(s.ScriptRoot) || string.IsNullOrWhiteSpace(s.ProtocolRoot) ||
                string.IsNullOrWhiteSpace(s.CSharpRoot)) throw new BuildFailedException("Configure the LuauFlow project paths first.");
            var manifest = ReadManifest();
            CheckCompiler(manifest);
            CheckLsp(manifest);
            var catalogs = DiscoverQueryProfiles();
            var args = new List<string> {
                "-B", Path.Combine(Tools, "PublishBytecode.py"), "--project", Project, "--package", Package,
                "--compiler", Compiler, "--lsp", FindOnPath(Lsp), "--protocols=" + s.ProtocolRoot,
                "--csharp-root=" + s.CSharpRoot
            };
            var temps = new List<string>();
            var profiles = new List<string>();
            void Add(string name, string profile, string root, bool deterministic)
            {
                if (string.IsNullOrWhiteSpace(profile) && catalogs.Count == 1) profile = catalogs.Keys.First();
                if (string.IsNullOrWhiteSpace(profile) || !catalogs.TryGetValue(profile, out var catalog))
                    throw new BuildFailedException($"Select a declared query profile for {name}. Available profiles: " +
                        string.Join(", ", catalogs.Keys));
                if (deterministic)
                    catalog = new LuauFlowQueryCatalog(catalog.Where(q => q.DeterministicAllowed).ToArray());
                string temp = Path.GetTempFileName();
                temps.Add(temp);
                File.WriteAllText(temp, CatalogJson(catalog), new UTF8Encoding(false));
                args.Add("--" + name + "-root=" + root);
                args.Add("--" + name + "-catalog=" + temp);
                profiles.Add(name);
            }

            try
            {
                if (s.PublishOrdinary) Add("ordinary", s.OrdinaryProfile, s.ScriptRoot, false);
                if (s.PublishDeterministic) Add("deterministic", s.DeterministicProfile,
                    string.IsNullOrWhiteSpace(s.DeterministicRoot) ? s.ScriptRoot : s.DeterministicRoot, true);
                string output = Run("LuauFlow bytecode publication", Python, args, 600000);
                string directory = Path.Combine(Project, "Library", "LuauFlow", "Bytecode");
                if (!output.Split('\n').Any(line => line.TrimEnd('\r') == "LF_BYTECODE_STAGED") ||
                    profiles.Any(profile => !File.Exists(Path.Combine(directory, profile, "manifest.json"))))
                    throw new BuildFailedException("Bytecode publication returned no verified staging directory.\n" + output);
                ReportDiagnostics("Bytecode", output, true);
                Debug.Log(output + $"\nLF_BYTECODE_PUBLISHED {string.Join(",", profiles)} {directory}");
                return directory;
            }
            catch (BuildFailedException ex)
            {
                ReportDiagnostics("Bytecode", ex.Message);
                throw;
            }
            finally { foreach (string temp in temps) File.Delete(temp); }
        }
    }
}

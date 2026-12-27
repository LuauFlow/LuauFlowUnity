// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace LuauFlow.Unity.Core.Editor
{
    public static partial class LuauFlowTools
    {
        [MenuItem(Menu + "Protocols/Generate", priority = 10)]
        public static void GenerateProtocols()
        {
            RunProtocols(false);
            AssetDatabase.Refresh();
        }

        [MenuItem(Menu + "Protocols/Check", priority = 11)]
        public static void CheckProtocols() => RunProtocols(true);

        private static void RunProtocols(bool check, string scriptRoot = null)
        {
            ReadManifest();
            var settings = ToolSettings.instance;
            if (string.IsNullOrWhiteSpace(settings.ProtocolRoot) ||
                string.IsNullOrWhiteSpace(settings.CSharpRoot) ||
                string.IsNullOrWhiteSpace(settings.ScriptRoot))
                throw new BuildFailedException("Set all project paths under Project Settings > LuauFlow.");
            var args = new List<string>
            {
                "-B", Generator, "--unity-project", Project,
                "--scan", settings.ProtocolRoot,
                "--import-root", Path.Combine(Tools, "Protocols"),
                "--luau-out", Path.Combine(scriptRoot ?? settings.ScriptRoot, "Game", "Generated"),
                "--csharp-out", settings.CSharpRoot, "--verbose"
            };
            if (check) args.Add("--check");
            var report = Run("LuauFlowBufferGen", Python, args);
            Debug.Log((check ? "LF_PROTOCOLS_CHECK_OK" : "LF_PROTOCOLS_GENERATED") + "\n" + report);
        }
    }
}

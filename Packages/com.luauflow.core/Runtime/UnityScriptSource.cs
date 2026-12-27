// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.IO;
using LuauFlow.Runtime;
using UnityEngine;

namespace LuauFlow.Unity.Core
{
    internal sealed class UnityScriptSource : ILuauFlowScriptSource
    {
        // Editor and the generator share one project root. Player paths are independent
        // of the working directory and of any workstation-specific Editor settings.
        internal static string DefaultRoot
        {
            get
            {
#if UNITY_EDITOR
                var root = ToolSettings.instance.ScriptRoot;
                if (string.IsNullOrWhiteSpace(root))
                    throw new InvalidOperationException("Set Scripts under Project Settings > LuauFlow.");
                return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Application.dataPath), root));
#else
                return Path.Combine(Application.streamingAssetsPath, "LuauFlow", "Scripts");
#endif
            }
        }
#if !UNITY_EDITOR
        private readonly bool _bytecode;
#endif
        private readonly DirectoryScriptSource _game;
        internal string Root { get; }
        private readonly DirectoryScriptSource _package;

        internal UnityScriptSource(string root)
        {
            Root = Path.GetFullPath(root);
            _game = new DirectoryScriptSource(Root);
#if UNITY_EDITOR
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(LuauFlowWorld).Assembly);
            if (package == null) throw new DirectoryNotFoundException("Install com.luauflow.core through Package Manager");
            _package = new DirectoryScriptSource(Path.Combine(package.resolvedPath, "Scripts~"));
#else
            _bytecode = LuauFlowWorld.BytecodeEnabled;
            _package = new DirectoryScriptSource(Path.Combine(Application.streamingAssetsPath, "LuauFlow", "PackageScripts"));
#endif
        }

        public bool TryRead(string virtualPath, out byte[] utf8Source)
        {
#if !UNITY_EDITOR
            if (_bytecode)
                throw new InvalidOperationException("Source reads disabled. Call LuauFlowWorld.PrepareOptions before LuauFlowRuntime.Create.");
#endif
            return (virtualPath.StartsWith("@game/", StringComparison.Ordinal) ? _game : _package)
                .TryRead(virtualPath, out utf8Source);
        }
    }
}

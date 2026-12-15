// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.IO;
using LuauFlow.Runtime;
using UnityEngine;

namespace LuauFlow.Unity.Core
{
    internal sealed class UnityScriptSource : ILuauFlowScriptSource
    {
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
            _package = new DirectoryScriptSource(Path.Combine(Application.streamingAssetsPath, "LuauFlow", "PackageScripts"));
#endif
        }

        public bool TryRead(string virtualPath, out byte[] utf8Source) =>
            (virtualPath.StartsWith("@game/", StringComparison.Ordinal) ? _game : _package)
                .TryRead(virtualPath, out utf8Source);
    }
}

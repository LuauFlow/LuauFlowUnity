// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System.IO;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.PackageManager;
using UnityEditor.UnityLinker;

namespace LuauFlow.Unity.Core.Editor
{
    public sealed class LuauFlowBuildProcessor : BuildPlayerProcessor, IUnityLinkerProcessor
    {
        private static string PackageRoot =>
            PackageInfo.FindForAssembly(typeof(LuauFlowWorld).Assembly)?.resolvedPath ??
            throw new BuildFailedException("Cannot locate com.luauflow.core");

        public override void PrepareForBuild(BuildPlayerContext context)
        {
            var root = Path.Combine(PackageRoot, "Scripts~");
            foreach (var name in new[] { "LuauFlow", "Generated" })
            {
                var directory = Path.Combine(root, name);
                if (!Directory.Exists(directory))
                    throw new BuildFailedException("Missing LuauFlow package scripts in " + directory);
                foreach (var file in Directory.EnumerateFiles(directory, "*.luau", SearchOption.AllDirectories))
                    context.AddAdditionalPathToStreamingAssets(file,
                        "LuauFlow/PackageScripts/" + Path.GetRelativePath(root, file).Replace('\\', '/'));
            }
        }

        public override int callbackOrder => 0;

        public string GenerateAdditionalLinkXmlFile(BuildReport report, UnityLinkerBuildPipelineData data)
        {
            var path = Path.Combine(PackageRoot, "Linker~", "link.xml");
            if (!File.Exists(path)) throw new BuildFailedException("Missing " + path);
            return path;
        }
    }
}

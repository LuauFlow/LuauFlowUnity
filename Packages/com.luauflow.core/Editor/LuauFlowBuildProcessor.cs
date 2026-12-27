// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;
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
            var s = ToolSettings.instance;
            var assets = Path.Combine(LuauFlowTools.Project, "Assets");
            string streaming = Path.Combine(assets, "StreamingAssets");
            string directory = Path.Combine(streaming, "LuauFlow");
            foreach (string reserved in new[] { "script-mode.txt", "Bytecode", "PackageScripts" })
            {
                string path = Path.Combine(directory, reserved);
                if (Directory.Exists(path) || File.Exists(path))
                    throw new BuildFailedException("Reserved LuauFlow build destination already exists: " + path);
            }
            string mode = LuauFlowWorld.SourceMode;
            if (s.BytecodeEnabled)
            {
                CheckSourceRoot(s.ScriptRoot);
                if (s.PublishDeterministic && !string.IsNullOrWhiteSpace(s.DeterministicRoot))
                    CheckSourceRoot(s.DeterministicRoot);
                CheckAutomaticAssets(assets, false);
                foreach (var path in AssetDatabase.GetAllAssetPaths())
                    if (path.StartsWith("Packages/", StringComparison.Ordinal) &&
                        path.IndexOf("/Resources/", StringComparison.OrdinalIgnoreCase) >= 0 && ScriptFile(path))
                        throw SourceLeak(path);
                string stage = LuauFlowTools.StageBytecode();
                string ordinary = s.PublishOrdinary ? AddProfile(context, stage, "ordinary") : "-";
                string deterministic = s.PublishDeterministic ? AddProfile(context, stage, "deterministic") : "-";
                mode = $"{LuauFlowWorld.BytecodeMode}\n{ordinary}\n{deterministic}\n";
            }
            else
            {
                AddSourceScripts(context, s, directory);
            }
            var marker = Path.Combine(LuauFlowTools.Project, "Library", "LuauFlow", "Build", "script-mode.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(marker));
            File.WriteAllText(marker, mode, new UTF8Encoding(false));
            context.AddAdditionalPathToStreamingAssets(marker, LuauFlowWorld.ModeFile);
        }

        private static bool ScriptFile(string path)
        {
            path = path.ToLowerInvariant();
            if (path.EndsWith(".bytes", StringComparison.Ordinal) || path.EndsWith(".txt", StringComparison.Ordinal))
                path = Path.ChangeExtension(path, null);
            string name = Path.GetFileName(path);
            return path.EndsWith(".luau", StringComparison.Ordinal) || path.EndsWith(".lua", StringComparison.Ordinal) ||
                path.EndsWith(".luauc", StringComparison.Ordinal) || path.EndsWith(".buffer.yaml", StringComparison.Ordinal) ||
                name == "luauflowcompiler.exe" || name == "luauflowcompiler" || name == "luauflowbuffergen.py" ||
                name == "analyzeluau.py" || name == "publishbytecode.py" || name == "luau_version.json";
        }

        private static BuildFailedException SourceLeak(string path) => new BuildFailedException(
            "LuauFlow bytecode build found an automatically packaged script, tool or source root: " + path +
            ". Move Game to LuauFlowScripts/Game outside StreamingAssets and Resources, set Scripts to LuauFlowScripts " +
            "in Project Settings > LuauFlow and remove stale packaged copies before rebuilding.");

        private static void CheckSourceRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new BuildFailedException("Missing LuauFlow script root");
            string full = Path.GetFullPath(Path.Combine(LuauFlowTools.Project, root));
            string path = "/" + Path.GetRelativePath(LuauFlowTools.Project, full).Replace('\\', '/') + "/";
            if (path.StartsWith("/Assets/", StringComparison.OrdinalIgnoreCase) &&
                (path.StartsWith("/Assets/StreamingAssets/", StringComparison.OrdinalIgnoreCase) ||
                 path.IndexOf("/Resources/", StringComparison.OrdinalIgnoreCase) >= 0)) throw SourceLeak(full);
        }

        private static void CheckAutomaticAssets(string directory, bool packaged)
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    if (packaged && ScriptFile(path)) throw SourceLeak(path);
                    continue;
                }
                var name = Path.GetFileName(path);
                bool next = packaged || name.Equals("StreamingAssets", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Resources", StringComparison.OrdinalIgnoreCase);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new BuildFailedException("Cannot verify linked Unity asset directory in bytecode mode: " + path);
                CheckAutomaticAssets(path, next);
            }
        }

        private static string AddProfile(BuildPlayerContext context, string stage, string profile)
        {
            var folder = Path.Combine(stage, profile);
            string manifest = Path.Combine(folder, "manifest.json");
            string hash;
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(manifest))
                hash = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            // Verify the complete snapshot again using the same rules as a Player.
            _ = new VerifiedBytecodeSource(folder, profile == "deterministic", hash);
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
                if (relative != "manifest.json" && !relative.EndsWith(".luauc", StringComparison.Ordinal) &&
                    !(profile == "deterministic" && relative == "luauflow-gen/deterministic_verified.manifest"))
                    throw new BuildFailedException("Unexpected LuauFlow bytecode artifact: " + file);
                context.AddAdditionalPathToStreamingAssets(file, LuauFlowWorld.BytecodeDirectory + "/" + profile + "/" + relative);
            }
            return hash;
        }

        private static void AddSourceScripts(BuildPlayerContext context, ToolSettings settings, string streamingRoot)
        {
            var game = Path.GetFullPath(Path.Combine(LuauFlowTools.Project, settings.ScriptRoot, "Game"));
            var destination = Path.Combine(streamingRoot, "Scripts", "Game");
            if (Path.GetRelativePath(game, destination) != "." && Directory.Exists(game))
            {
                if (Directory.Exists(destination))
                    throw new BuildFailedException("Multiple LuauFlow Game script roots. Remove the old copy in " + destination);
                foreach (string file in Directory.EnumerateFiles(game, "*.luau", SearchOption.AllDirectories))
                    if (!file.EndsWith(".d.luau", StringComparison.OrdinalIgnoreCase))
                        context.AddAdditionalPathToStreamingAssets(file,
                            "LuauFlow/Scripts/Game/" + Path.GetRelativePath(game, file).Replace('\\', '/'));
            }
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

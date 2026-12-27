// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace LuauFlow.Unity.Core.Editor
{
    [Serializable] internal sealed class ToolManifest
    {
#pragma warning disable CS0649 // Populated by JsonUtility.
        [Serializable] internal sealed class Item { public string path, sha256; }
        public int version;
        public string sdkRevision, luauVersion, luauCommit, lspVersion, compilerSha256;
        public Item[] files;
#pragma warning restore CS0649
    }

    public static partial class LuauFlowTools
    {
        internal const string Menu = "Tools/LuauFlow/";
        private const string SettingsPath = "Project/LuauFlow";
        internal static string Project => Path.GetDirectoryName(Application.dataPath);
        internal static string Package => PackageInfo.FindForAssembly(typeof(LuauFlowWorld).Assembly)?.resolvedPath
            ?? throw new BuildFailedException("Install com.luauflow.core using Package Manager.");
        internal static string Tools => Path.Combine(Package, "Tools~");
        internal static string Generator => Path.Combine(Tools, "LuauFlowBufferGen.py");
        internal static string Lsp => Executable("LUAUFLOW_LSP", "luau-lsp");
        private static string CompilerPath => Application.platform == RuntimePlatform.LinuxEditor
            ? "linux-x64/LuauFlowCompiler" : "win-x64/LuauFlowCompiler.exe";
        internal static string Compiler => Executable("LUAUFLOW_COMPILER", Path.Combine(Tools, CompilerPath));
        internal static string Python => Executable("LUAUFLOW_PYTHON",
            Application.platform == RuntimePlatform.WindowsEditor && FindOnPath("py.exe") != null ? "py.exe" : "python");
        private static string Key(string name) => "LuauFlow." + Project + "." + name;
        private static string Executable(string name, string fallback)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value)) value = EditorPrefs.GetString(Key(name), "");
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }

        private static string FindOnPath(string file)
        {
            if (Path.IsPathRooted(file)) return File.Exists(file) ? file : null;
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var part in path.Split(Path.PathSeparator))
            {
                var dir = part.Trim().Trim('"');
                if (!Path.IsPathRooted(dir)) continue;
                var candidate = Path.Combine(dir, file);
                if (File.Exists(candidate)) return candidate;
                if (Application.platform == RuntimePlatform.WindowsEditor && File.Exists(candidate + ".exe"))
                    return candidate + ".exe";
            }
            return null;
        }

        [MenuItem(Menu + "Settings", priority = 1)]
        public static void Settings() => SettingsService.OpenProjectSettings(SettingsPath);

        [SettingsProvider]
        private static SettingsProvider CreateSettings() => new SettingsProvider(SettingsPath, SettingsScope.Project)
        {
            label = "LuauFlow",
            guiHandler = _ =>
            {
                var s = ToolSettings.instance;
                EditorGUILayout.LabelField("Project paths", EditorStyles.boldLabel);
                EditorGUI.BeginChangeCheck();
                s.ProtocolRoot = EditorGUILayout.TextField("Protocols", s.ProtocolRoot);
                s.ScriptRoot = EditorGUILayout.TextField("Scripts (contains Game)", s.ScriptRoot);
                s.CSharpRoot = EditorGUILayout.TextField("Generated C#", s.CSharpRoot);
                AnalysisSettings(s);
                AdditionalSettings(s);
                if (EditorGUI.EndChangeCheck()) s.SaveSettings();
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Local executables", EditorStyles.boldLabel);
                EditorGUILayout.HelpBox("Optional absolute paths on this machine. Environment variables take precedence.", MessageType.Info);
                PathField("Python", "LUAUFLOW_PYTHON", Python);
                PathField("luau-lsp", "LUAUFLOW_LSP", Lsp);
                PathField("LuauFlowCompiler", "LUAUFLOW_COMPILER", Compiler);
                if (GUILayout.Button("Check environment")) CheckEnvironment();
            }
        };
        static partial void AdditionalSettings(ToolSettings settings);

        private static void PathField(string label, string name, string resolved)
        {
            string previous = EditorPrefs.GetString(Key(name), "");
            string current = EditorGUILayout.TextField(new GUIContent(label, name), previous);
            if (current != previous) EditorPrefs.SetString(Key(name), current);
            EditorGUILayout.SelectableLabel(resolved, EditorStyles.miniLabel, GUILayout.Height(18));
        }

        internal static string Hash(string path)
        {
            using var hash = SHA256.Create();
            // Git UPM can check out a subfolder without the repository's .gitattributes.
            // The publisher hashes LF text, while Windows clones may carry CRLF.
            var ext = Path.GetExtension(path);
            if (ext == ".py" || ext == ".yaml" || ext == ".json" || ext == ".luau")
            {
                var data = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path)).Replace("\r\n", "\n");
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(data))).Replace("-", "").ToLowerInvariant();
            }
            using var stream = File.OpenRead(path);
            return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        internal static ToolManifest ReadManifest()
        {
            var manifest = JsonUtility.FromJson<ToolManifest>(File.ReadAllText(Path.Combine(Tools, "manifest.json")));
            if (manifest == null || manifest.version != 1 || manifest.sdkRevision != BytecodeIdentity.SdkRevision ||
                manifest.luauCommit != BytecodeIdentity.LuauCommit ||
                manifest.files == null || string.IsNullOrEmpty(manifest.lspVersion) ||
                manifest.luauCommit?.Length != 40 || manifest.compilerSha256?.Length != 64)
                throw new BuildFailedException("Unsupported LuauFlow tool manifest. Reinstall the matching Core package.");
            var required = new HashSet<string>(StringComparer.Ordinal) { "LuauFlowBufferGen.py", "luau_version.json",
                "Types/luauflow.d.luau", "AnalyzeLuau.py", "PublishBytecode.py", "Protocols/Core.buffer.yaml", "Protocols/CoreRealtime.buffer.yaml",
                "Protocols/CorePresentation.buffer.yaml", "Protocols/CoreDeterminism.buffer.yaml" };
            foreach (var item in manifest.files)
            {
                if (item == null || string.IsNullOrEmpty(item.path) || Path.IsPathRooted(item.path) ||
                    item.path.Contains("..") || item.path.Contains("\\") || !File.Exists(Path.Combine(Tools, item.path)) ||
                    Hash(Path.Combine(Tools, item.path)) != item.sha256)
                    throw new BuildFailedException($"Missing or mismatched LuauFlow tool {item?.path}. Restore the matching SDK.");
                required.Remove(item.path);
            }
            if (required.Count != 0)
                throw new BuildFailedException("Incomplete LuauFlow package. Missing " + string.Join(", ", required));
            return manifest;
        }

        internal static void CheckCompiler(ToolManifest manifest)
        {
            var item = manifest.files.SingleOrDefault(file => file.path == CompilerPath);
            if (item == null)
                throw new BuildFailedException($"Missing {CompilerPath}. Install the Core tools built for this Editor platform.");
            if (!BytecodeIdentity.KnownCompiler(item.sha256) ||
                !File.Exists(Compiler) || Hash(Compiler) != item.sha256)
                throw new BuildFailedException("Set LUAUFLOW_COMPILER to the SDK-matched LuauFlowCompiler. Expected " + item.sha256);
            manifest.compilerSha256 = item.sha256;
        }

        internal static void CheckLsp(ToolManifest manifest)
        {
            string actual = Run("luau-lsp", Lsp, new[] { "--version" }).Trim();
            if (actual != manifest.lspVersion)
                throw new BuildFailedException($"Set LUAUFLOW_LSP to luau-lsp {manifest.lspVersion}. Found {actual}.");
        }

        [MenuItem(Menu + "Check Environment", priority = 2)]
        public static void CheckEnvironment()
        {
            var m = ReadManifest();
            var version = Run("Python", Python, new[] { "-B", "-c",
                "import sys; print(sys.version.split()[0]); sys.exit(0 if sys.version_info >= (3, 10) else 1)" }).Trim();
            CheckLsp(m);
            CheckCompiler(m);
            Debug.Log($"LF_TOOLS_OK {m.sdkRevision} Luau {m.luauVersion} luau-lsp {m.lspVersion} Python {version} {Tools}");
        }

        // Quote an argv element without invoking a shell. Double backslashes before quotes and the final delimiter.
        private static string Quote(string value)
        {
            var text = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { ++slashes; continue; }
                text.Append('\\', c == '"' ? 2 * slashes + 1 : slashes);
                text.Append(c);
                slashes = 0;
            }
            return text.Append('\\', 2 * slashes).Append('"').ToString();
        }

        internal static string Run(string label, string executable, IEnumerable<string> args, int timeoutMs = 120000)
        {
            string path = FindOnPath(executable);
            if (path == null)
                throw new BuildFailedException($"Cannot find {label} at {executable}. Set its absolute path in Project Settings > LuauFlow.");
            var info = new ProcessStartInfo(path, string.Join(" ", args.Select(Quote)))
            {
                WorkingDirectory = Project, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            info.EnvironmentVariables["PYTHONUTF8"] = "1";
            info.EnvironmentVariables["PYTHONDONTWRITEBYTECODE"] = "1";
            using var process = Process.Start(info);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                process.Kill();
                throw new BuildFailedException(label + " timed out.");
            }
            var result = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
            if (process.ExitCode != 0) throw new BuildFailedException($"{label} failed ({process.ExitCode})\n{result}");
            return result;
        }
    }
}

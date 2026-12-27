// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.IO;

namespace LuauFlow.Unity.Core.Editor
{
    // Map only the roots used by this Runtime. The adapter never reads an
    // arbitrary file named by a client and never guesses a module by basename.
    internal sealed class DapPaths
    {
        private readonly (string Alias, string Root)[] _mounts;
        private static readonly StringComparison Comparison = Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal DapPaths(LuauFlowWorldContext world, string clientRoot)
        {
            string root = string.IsNullOrWhiteSpace(clientRoot) ? world.EditorScriptRoot : clientRoot;
            if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root))
                throw new ArgumentException("Provide an absolute Scripts root containing Game.");
            string builtins = world.EditorPackageScripts ? Path.Combine(LuauFlowTools.Package, "Scripts~") : root;
            _mounts = new[]
            {
                ("@game/", DirectoryPrefix(root, "Game")),
                ("@luauflow/", DirectoryPrefix(builtins, "LuauFlow")),
                ("@luauflow-gen/", DirectoryPrefix(builtins, "Generated"))
            };
        }

        private static string DirectoryPrefix(string parent, string subfolder) =>
            Path.GetFullPath(Path.Combine(parent, subfolder)) + Path.DirectorySeparatorChar;

        private static bool Valid(string suffix)
        {
            if (string.IsNullOrWhiteSpace(suffix) || suffix.Contains("..") || suffix.Contains(":") ||
                suffix.Contains("\\") || suffix.Contains("\0") || suffix.EndsWith(".d", StringComparison.Ordinal))
                return false;
            foreach (var part in suffix.Split('/'))
                if (part == "" || part == ".") return false;
            return true;
        }

        internal string ToModule(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Contains("\0")) return null;
            if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) || !uri.IsFile || uri.IsUnc) return null;
                path = uri.LocalPath;
            }
            if (path.StartsWith("@", StringComparison.Ordinal))
            {
                if (path.EndsWith(".luau", StringComparison.Ordinal)) path = path.Substring(0, path.Length - 5);
                return ToFile(path) == null ? null : path;
            }
            if (!path.EndsWith(".luau", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path)) return null;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception) { return null; }
            foreach (var mount in _mounts)
            {
                if (!full.StartsWith(mount.Root, Comparison)) continue;
                var tail = full.Substring(mount.Root.Length);
                if (tail.Length <= 5) return null;
                var suffix = tail.Substring(0, tail.Length - 5).Replace('\\', '/');
                return Valid(suffix) ? mount.Alias + suffix : null;
            }
            return null;
        }

        internal string ToFile(string module)
        {
            if (string.IsNullOrEmpty(module)) return null;
            foreach (var mount in _mounts)
            {
                if (!module.StartsWith(mount.Alias, StringComparison.Ordinal)) continue;
                string suffix = module.Substring(mount.Alias.Length);
                if (!Valid(suffix)) return null;
                return mount.Root + suffix.Replace('/', Path.DirectorySeparatorChar) + ".luau";
            }
            return null;
        }
    }
}

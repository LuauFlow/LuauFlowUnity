// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.IO;
using System.Text;
using LuauFlow.Runtime;
using UnityEngine;

namespace LuauFlow.Unity.Core
{
    public static partial class LuauFlowWorld
    {
        internal const string ModeFile = "LuauFlow/script-mode.txt";
        internal const string SourceMode = "source-v1\n";
        internal const string BytecodeMode = "bytecode-v1";
        internal const string BytecodeDirectory = "LuauFlow/Bytecode";

#if UNITY_EDITOR
        public static bool BytecodeEnabled => false;
#else
        // The build writes a separate mode record in both modes. Losing the
        // record or a manifest must never select an unintended script source.
        private static string[] ReadPlayerMode()
        {
            var file = Path.Combine(Application.streamingAssetsPath, ModeFile);
            if (!File.Exists(file)) throw new InvalidDataException("Missing LuauFlow build configuration " + file);
            var text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(file));
            if (text == SourceMode)
            {
                if (Directory.Exists(Path.Combine(Application.streamingAssetsPath, BytecodeDirectory)))
                    throw new InvalidDataException("Source mode conflicts with packaged LuauFlow bytecode.");
                return null;
            }
            var fields = text.Split('\n');
            if (fields.Length != 4 || fields[0] != BytecodeMode || fields[3].Length != 0 ||
                (fields[1] == "-" && fields[2] == "-") || !Digest(fields[1]) || !Digest(fields[2]))
                throw new InvalidDataException("Invalid LuauFlow build configuration " + file);
            return fields;
        }

        private static bool Digest(string value)
        {
            if (value == "-") return true;
            if (value.Length != 64) return false;
            foreach (char c in value)
                if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
            return true;
        }

        public static bool BytecodeEnabled => ReadPlayerMode() != null;
#endif

        /// <summary>Automatically called by Create and Start. Direct users of
        /// LuauFlowRuntime.Create can call this method to apply the Player build policy.</summary>
        public static LuauFlowOptions PrepareOptions(LuauFlowOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
#if UNITY_EDITOR
            return options;
#else
            var fields = ReadPlayerMode();
            if (fields == null) return options;
            if (options.Source is VerifiedBytecodeSource)
                throw new InvalidOperationException("Pass the original options to the LuauFlow world. They are already prepared.");
            if (!(options.Source is UnityScriptSource))
                throw new InvalidOperationException("Use LuauFlowWorld.CreateScriptSource() with the bytecode Player.");
            if (options.Policy != null && options.Policy.Load != LfScriptLoadPolicy.Legacy &&
                options.Policy.Load != LfScriptLoadPolicy.VerifiedBytecodeOnly)
                throw new InvalidOperationException("The project load policy conflicts with VerifiedBytecodeOnly.");
            if ((options.Deterministic || options.Policy?.ExternalLockstep == true) && (options.Policy?.RulesHash ?? 0) == 0)
                throw new InvalidOperationException("Deterministic and external lockstep bytecode require a nonzero project RulesHash.");
            string profile = options.Deterministic ? "deterministic" : "ordinary";
            string digest = fields[options.Deterministic ? 2 : 1];
            if (digest == "-") throw new InvalidDataException("Missing LuauFlow bytecode profile " + profile);
            string root = Path.Combine(Application.streamingAssetsPath, BytecodeDirectory, profile);
            var source = new VerifiedBytecodeSource(root, options.Deterministic, digest);
            var result = options.WithScriptSource(source);
            var policy = result.Policy ??= new LfRuntimePolicy();
            var project = policy.ValidateScript;
            policy.Load = LfScriptLoadPolicy.VerifiedBytecodeOnly;
            policy.ValidateScript = (path, data, format, reload) =>
            {
                if (!source.Validate(path, data, format, reload)) return false;
                if (project != null && !project(path, data, format, reload))
                    throw new InvalidDataException("Project validator rejected " + path);
                return true;
            };
            return result;
#endif
        }
    }
}

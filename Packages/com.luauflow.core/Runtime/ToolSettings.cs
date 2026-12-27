// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
#if UNITY_EDITOR
using System.Runtime.CompilerServices;
using UnityEditor;

[assembly: InternalsVisibleTo("LuauFlow.Unity.Core.Editor")]

namespace LuauFlow.Unity.Core
{
    // Keep this type next to UnityScriptSource so Editor startup does not require
    // a runtime-to-Editor assembly dependency. No settings type is built into Player.
    [FilePath("ProjectSettings/LuauFlowTools.asset", FilePathAttribute.Location.ProjectFolder)]
    internal sealed class ToolSettings : ScriptableSingleton<ToolSettings>
    {
        [System.Serializable]
        internal sealed class AnalysisTarget
        {
            public string Profile = "Default";
            public string ScriptRoot = "";
            public bool Deterministic = false;
        }

        public string ProtocolRoot = "Protocols";
        public string ScriptRoot = "Assets/StreamingAssets/LuauFlow/Scripts";
        public string CSharpRoot = "Assets/LuauFlow/Generated";
        public AnalysisTarget[] Analysis = System.Array.Empty<AnalysisTarget>();
        public bool BytecodeEnabled;
        public bool PublishOrdinary = true;
        public bool PublishDeterministic;
        public string DeterministicRoot = "";
        public string OrdinaryProfile = "";
        public string DeterministicProfile = "";
        internal void SaveSettings() => Save(true);
    }
}
#endif

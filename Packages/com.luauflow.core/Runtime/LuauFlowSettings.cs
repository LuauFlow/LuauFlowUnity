// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using LuauFlow.Runtime;
using UnityEngine;

namespace LuauFlow.Unity.Core
{
    [CreateAssetMenu(menuName = "LuauFlow/World settings")]
    public sealed class LuauFlowSettings : ScriptableObject
    {
        public string EntryModule = "@game/main";
        public LfSchemas Schemas = LfSchemas.Realtime;
        public LuauFlowStepDriverMode Driver;
        public LuauFlowOptions Options() => new LuauFlowOptions(
            LuauFlowWorld.CreateScriptSource(), EntryModule)
            { Schemas = Schemas, Driver = Driver, Log = LuauFlowWorld.Log };
    }
}

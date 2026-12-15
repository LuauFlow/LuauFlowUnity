// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace LuauFlow.Unity.Entities
{
    public sealed class LuauFlowAuthoring : MonoBehaviour
    {
        public string ScriptName = "Agent";
        public uint SpawnFlags;
        public uint RuntimeKey;
        public int ExecutorIndex;

        private sealed class AgentBaker : Baker<LuauFlowAuthoring>
        {
            public override void Bake(LuauFlowAuthoring source)
            {
                AddComponent(GetEntity(TransformUsageFlags.None), new LuauFlowPendingSpawn
                {
                    ScriptName = new FixedString128Bytes(source.ScriptName),
                    RuntimeKey = source.RuntimeKey, Flags = source.SpawnFlags, ExecutorIndex = source.ExecutorIndex
                });
            }
        }
    }
}

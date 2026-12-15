# LuauFlow Entities 0.2.0

Merge these entries into `Packages/manifest.json`.

```json
{
  "dependencies": {
    "com.luauflow.core": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.core#v0.2.0",
    "com.unity.entities": "1.3.14",
    "com.luauflow.entities": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.entities#v0.2.0"
  }
}
```

Requires Unity Entities 1.3.14 and Unity 2022.3.20f1 or newer. Tested on 6000.3.18f1. Select `LuauFlowStepDriverMode.EcsSystemGroup` and create one [`LuauFlowEcsWorld`](./Runtime/LuauFlowEcsWorld.cs) per runtime during configuration. Match the `RuntimeKey` on authoring and pending spawns. Resolve the bridge with `LuauFlowEcsWorld.Find(manager, key)`. Bake [`LuauFlowAuthoring`](./Runtime/LuauFlowAuthoring.cs) or create `LuauFlowPendingSpawn`. Run project systems after [`LuauFlowStepSystem`](./Runtime/LuauFlowSystems.cs) in the fixed-step group. Register job dependencies and stage receipts with the original entity version and ticket.

The Object package is optional. [`Tests~`](./Tests~) contains isolated mixed-host validation inputs.

[English guide](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md) · [中文指南](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md)

[Entities setup](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md#ecs) · [Entities 接入](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#ecs) · [License](LICENSE.md) · [Notice](NOTICE.md)

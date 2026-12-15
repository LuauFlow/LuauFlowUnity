# LuauFlow Object 0.2.0

Merge these entries into `Packages/manifest.json`.

```json
{
  "dependencies": {
    "com.luauflow.core": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.core#v0.2.0",
    "com.luauflow.object": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.object#v0.2.0"
  }
}
```

Object connects GameObjects to the shared runtime. Pass `LuauFlowAgent.Configure` to `LuauFlowWorld.Start`. Add a component implementing `ILuauFlowIntentExecutor` and a [`LuauFlowAgent`](./Runtime/LuauFlowAgent.cs) to the same inactive object, set its script name and `RuntimeKey` (default 0), then enable it. Pass `LuauFlowAgent.Configure` to `LuauFlowWorld.Create` for each additional Object world. Match cancellation by token, copy the ticket for delayed work and call `LuauFlowAgent.Complete` once per accepted host action. Stop pending work on unbind.

Object has no dependency on Unity Entities. [`Tests~`](./Tests~) contains inputs for the isolated SDK checks.

[English guide](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md) · [中文指南](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md)

[Object example](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md#object) · [Object 示例](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#object) · [License](LICENSE.md) · [Notice](NOTICE.md)

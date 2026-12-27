# LuauFlow Core 0.3.0

Merge these entries into `Packages/manifest.json`.

```json
{
  "dependencies": {
    "com.luauflow.core": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.core#v0.3.0"
  }
}
```

Core provides the PlayerLoop driver, Protocol and Runtime assemblies, native plugins for Win64 and Linux x64, framework scripts, generated codecs and build hooks. It does not require Unity Entities.

Open **Tools → LuauFlow → Check Environment** to verify the bundled tools and local prerequisites. See [Editor tools](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md#tools) for protocol generation, Luau checks, runtime diagnostics and Play Mode debugging. [Bytecode publishing](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md#bytecode) is opt-in.

Put your entry module at `Assets/StreamingAssets/LuauFlow/Scripts/Game/main.luau`. Use [`LuauFlowWorld.CreateScriptSource()`](./Runtime/LuauFlowWorld.cs) in `LuauFlowOptions`. The Editor locates [`Scripts~`](./Scripts~) via Package Manager. The Player build adds framework files to `LuauFlow/PackageScripts` in StreamingAssets and supplies [`Linker~/link.xml`](./Linker~/link.xml) to the linker. `LuauFlowWorld.Start` owns the default world (key 0). Use `LuauFlowWorld.Create` for an independent world with a unique key. Call `Shutdown()` for the default world, `Destroy(key)` for a specific world or `ShutdownAll()` when the session ends.

See [Luau and Lua notices](Third%20Party%20Notices.md).

[English guide](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md) · [中文指南](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md)

[World setup](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md#world) · [World 配置](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#world) · [License](LICENSE.md) · [Notice](NOTICE.md)

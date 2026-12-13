# LuauFlow Core 0.1.0

Merge these entries into `Packages/manifest.json`.

```json
{
  "dependencies": {
    "com.luauflow.core": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.core#v0.1.0"
  }
}
```

Core provides the PlayerLoop driver, Protocol and Runtime assemblies, native plugins for Win64 and Linux x64, framework scripts, generated codecs and build hooks. It does not require Unity Entities.

Put your entry module at `Assets/StreamingAssets/LuauFlow/Scripts/Game/main.luau`. Use [`LuauFlowWorld.CreateScriptSource()`](./Runtime/LuauFlowWorld.cs) in `LuauFlowOptions`. The Editor locates [`Scripts~`](./Scripts~) via Package Manager. The Player build adds framework files to `LuauFlow/PackageScripts` in StreamingAssets and supplies [`Linker~/link.xml`](./Linker~/link.xml) to the linker. Keep one active World and call `LuauFlowWorld.Shutdown()` when it ends.

See [Luau and Lua notices](Third%20Party%20Notices.md).

[English guide](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/07-Unity-Integration.md) · [中文指南](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/07-Unity-Integration.md) · [License](LICENSE.md) · [Notice](NOTICE.md)

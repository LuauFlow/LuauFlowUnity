# LuauFlow for Unity

English · [简体中文](README.zh-CN.md) · [Unity integration guide](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md)

Run Luau state machines in a Unity project. Core owns the VM and the frame clock. Add Object for GameObjects, Entities for batch dispatch, or both for one shared simulation. Your project implements movement, animation and other actions.

## Try the Unity development tools

The [development commit](https://github.com/LuauFlow/LuauFlowUnity/tree/52d8675bc112e9beb57f351137dbd65b912cf3d0) adds project protocols, Luau type checking, runtime diagnostics, Play Mode DAP debugging and bytecode builds. Follow the [toolchain installation guide](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md#install) or replace `#v0.2.0` on every LuauFlow package below with `#52d8675bc112e9beb57f351137dbd65b912cf3d0`. Package versions still read `0.2.0`. Check the lock file revision and look for `unity-tools-1` in the Core tool manifest. A performance regression still blocks a tagged release.

## Install 0.2.0

Install Git and merge the entries you need into `Packages/manifest.json`. Always include Core explicitly. Use the same tag for each package and commit your project's `Packages/packages-lock.json`.

```json
{
  "dependencies": {
    "com.luauflow.core": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.core#v0.2.0",
    "com.luauflow.object": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.object#v0.2.0",
    "com.unity.entities": "1.3.14",
    "com.luauflow.entities": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.entities#v0.2.0"
  }
}
```

For GameObjects alone, keep Core and Object. For ECS alone, keep Core, LuauFlow Entities and `com.unity.entities`. The example pins Unity Entities 1.3.14 to reproduce the tested setup. Projects already using a compatible version can retain it.

To upgrade, change all installed LuauFlow Git URLs to `#v0.2.0` together. After resolution, check that all LuauFlow entries in `Packages/packages-lock.json` have `source` set to `git` and share the same `hash`.

| Package | Keep this entry for | Requirements |
| --- | --- | --- |
| [Core](Packages/com.luauflow.core/README.md) | Every installation, including a custom host | Win64 or Linux x64 |
| [Object](Packages/com.luauflow.object/README.md) | [`LuauFlowAgent`](Packages/com.luauflow.object/Runtime/LuauFlowAgent.cs) and GameObject executors | Core |
| [Entities](Packages/com.luauflow.entities/README.md) | ECS authoring, fixed steps and Job receipts | Core and Unity Entities 1.3.14 |

Unity 6000.3.18f1 is the primary Editor. Core and Object also target 2022.3.14f1. Entities 1.3.14 requires at least 2022.3.20f1. Win64 Player checks cover Mono and IL2CPP with High stripping for Object, and IL2CPP High for mixed hosts. Linux x64 coverage is native and managed host testing.

## First script

Create `Assets/StreamingAssets/LuauFlow/Scripts/Game/main.luau` containing `return require("@luauflow/boot")`. To start an empty Core world, attach the following `StartWorld.cs` to a scene object.

```csharp
using LuauFlow.Runtime;
using LuauFlow.Unity.Core;
using UnityEngine;

public sealed class StartWorld : MonoBehaviour
{
    private LuauFlowRuntime world;

    void Start() => world = LuauFlowWorld.Start(
        new LuauFlowOptions(LuauFlowWorld.CreateScriptSource(), "@game/main"), null);

    void OnDestroy()
    {
        if (world != null && LuauFlowWorld.Current == world) LuauFlowWorld.Shutdown();
    }
}
```

The default clock advances on FixedUpdate. The [guide](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md) replaces this bootstrap with a moving agent, shows how to bind an ECS world and explains completion tickets. A project with its own assembly definition must reference the Unity adapter assemblies it uses.

Core resolves [`@luauflow`](Packages/com.luauflow.core/Scripts~/LuauFlow) and [`@luauflow-gen`](Packages/com.luauflow.core/Scripts~/Generated) from the installed package. [Build hooks](Packages/com.luauflow.core/Editor/LuauFlowBuildProcessor.cs) include the scripts in StreamingAssets and provide the [linker rules](Packages/com.luauflow.core/Linker~/link.xml). No SDK files are generated under Assets. The Git repository contains installable packages and isolated test inputs. Clone the [core repository](https://github.com/LuauFlow/LuauFlow) for the native and managed sources.

## Multiple runtimes in one Unity session

[`v0.2.0`](https://github.com/LuauFlow/LuauFlowUnity/tree/v0.2.0) includes independent runtimes, access policies and resource limits. Keep `LuauFlowWorld.Start` for the default world (key 0). Use `LuauFlowWorld.Create(7, options, LuauFlowAgent.Configure)` for a second Object world, `LuauFlowWorld.Get(7)` for lookup and `LuauFlowWorld.Destroy(7)` for teardown. `CreateScriptSource(scriptsRoot)` accepts a separate script directory containing a `Game` subfolder.

Give Agent and Authoring the matching `RuntimeKey`. When mixing Object and Entities in one instance, let `EcsSystemGroup` own its clock. Find the bridge with `LuauFlowEcsWorld.Find(manager, key)`. Each instance owns its policy, frames, receipts and failures. Discard old tickets after reboot. The project defines authorization rules and translates cross-instance events.

[Multi-world example](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md#instances) · [Unity development tools](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md#tools) · [Player and IL2CPP](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/06-Unity-Integration.md#player) · [Policies and limits](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/en/07-Advanced-Topics.md#modules)

## License

[Apache-2.0](LICENSE) · [NOTICE](NOTICE) · [Luau and Lua licenses](Packages/com.luauflow.core/Third%20Party%20Notices.md)

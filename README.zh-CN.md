# LuauFlow Unity SDK

[English](README.md) · 简体中文 · [Unity 接入指南](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md)

在 Unity 中运行 Luau 状态机。Core 管理 VM 与逻辑时钟，Object 连接 GameObject，Entities 按批次派发命令。两种宿主可以共用同一个 Runtime。移动、动画等动作由项目执行。

## Unity 工具链 [v0.3.0](https://github.com/LuauFlow/LuauFlowUnity/releases/tag/v0.3.0)

[安装包](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#install)后，运行 **Tools → LuauFlow → Check Environment**。Core 提供[项目协议生成与校验](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#protocols)、[Luau 类型导出与静态检查](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#types)、[Runtime 诊断](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#diagnostics)和 [DAP 调试](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#dap)。诊断与调试仅限 Editor Play Mode。Player 默认加载源码，[字节码发布](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#bytecode)需显式启用。

**已知性能问题**　Win64 原生基准持续分配 64 KiB 时，三轮整帧 P99 的中位数从 13.1 µs 升至 15.8 µs，回退 20.61%，超过 5% 上限。

## 安装 0.3.0

先安装 Git，再将需要的条目合并到项目 `Packages/manifest.json` 的 `dependencies`。每种配置都要显式保留 Core。各包使用相同标签，将项目的 `Packages/packages-lock.json` 一起纳入版本管理。

```json
{
  "dependencies": {
    "com.luauflow.core": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.core#v0.3.0",
    "com.luauflow.object": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.object#v0.3.0",
    "com.unity.entities": "1.3.14",
    "com.luauflow.entities": "https://github.com/LuauFlow/LuauFlowUnity.git?path=/Packages/com.luauflow.entities#v0.3.0"
  }
}
```

只使用 GameObject 时，保留 Core 和 Object 两项。仅使用 ECS 时，保留 Core、LuauFlow Entities 和 `com.unity.entities`。示例固定 Unity Entities 1.3.14，以复现验证环境。已有兼容版本的项目可保留原版本。

从 [v0.2.0](https://github.com/LuauFlow/LuauFlowUnity/tree/v0.2.0) 或开发提交升级时，将所有已安装的 LuauFlow Git URL 一起改为 `#v0.3.0`。在 `Packages/packages-lock.json` 中确认各包的 `source` 均为 `git` 且 `hash` 相同。Core 的 `Tools~/manifest.json` 中 `sdkRevision` 应为 `unity-tools-1`。

| 包 | 适用场景 | 依赖 |
| --- | --- | --- |
| [Core](Packages/com.luauflow.core/README.md) | 所有项目，包括自定义宿主 | Win64 或 Linux x64 |
| [Object](Packages/com.luauflow.object/README.md) | [`LuauFlowAgent`](Packages/com.luauflow.object/Runtime/LuauFlowAgent.cs) 及 GameObject 执行器 | Core |
| [Entities](Packages/com.luauflow.entities/README.md) | ECS 烘焙、固定步与 Job 回执 | Core 与 Unity Entities 1.3.14 |

主验 Unity 6000.3.18f1。Core 和 Object 同时验证 2022.3.14f1。Entities 1.3.14 要求至少 2022.3.20f1。Win64 Object 验证 Mono 及 IL2CPP High，混合宿主验证 IL2CPP High。Linux x64 覆盖原生库与托管宿主测试。

## 启动第一个 World

创建 `Assets/StreamingAssets/LuauFlow/Scripts/Game/main.luau`，写入 `return require("@luauflow/boot")`。将下列 `StartWorld.cs` 挂在场景对象上，即可启动空的 Core World。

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

默认由 FixedUpdate 驱动。[接入指南](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md) 提供可移动的角色示例、ECS World 绑定方法和动作票据说明。项目使用自定义 asmdef 时，需引用对应的 Unity 适配程序集。

Core 从包内读取 [`@luauflow`](Packages/com.luauflow.core/Scripts~/LuauFlow) 和 [`@luauflow-gen`](Packages/com.luauflow.core/Scripts~/Generated)。[构建扩展](Packages/com.luauflow.core/Editor/LuauFlowBuildProcessor.cs)自动把框架和生成协议加入 Player 的 StreamingAssets，并提供[裁剪规则](Packages/com.luauflow.core/Linker~/link.xml)。项目 Assets 只需维护自己的脚本。本仓库提供安装包及隔离的测试输入，[核心仓库](https://github.com/LuauFlow/LuauFlow) 提供原生与托管源码。

## 在同一播放会话中运行多个实例

默认世界继续使用 `LuauFlowWorld.Start`，实例键为 0。另一个实例可调用 `LuauFlowWorld.Create(7, options, LuauFlowAgent.Configure)`，通过 `LuauFlowWorld.Get(7)` 查询并用 `LuauFlowWorld.Destroy(7)` 释放。`CreateScriptSource(scriptsRoot)` 接收包含 `Game` 子目录的独立脚本根。

为 Agent 和 Authoring 设置相同的 `RuntimeKey`。同一实例内混合使用 Object 和 Entities 时，由 `EcsSystemGroup` 独占驱动。用 `LuauFlowEcsWorld.Find(manager, key)` 取对应桥接。各自的策略、逻辑帧、回执与故障独立。旧世代的票据不得用于重启后的实例。业务授权和跨实例事件转换由项目实现。

[多实例接入示例](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#instances) · [Unity 开发工具链](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#tools) · [Player 与 IL2CPP](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/06-Unity-Integration.md#player) · [访问策略](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/07-Advanced-Topics.md#modules) · [资源配额](https://github.com/LuauFlow/LuauFlow/blob/main/UserGuide/zh-CN/07-Advanced-Topics.md#limits)

## 许可

[Apache-2.0](LICENSE) · [NOTICE](NOTICE) · [Luau 和 Lua 许可](Packages/com.luauflow.core/Third%20Party%20Notices.md)

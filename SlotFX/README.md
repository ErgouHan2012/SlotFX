# 万有复兴 · SlotFX 玩家端

这里是 [SlotFX](../README.md) 的源码，面向 Windows x64、Dalamud CN API 15 和 Direct3D 11。

This directory contains the [SlotFX](../README.md#english) plugin source for Windows x64, Dalamud CN API 15, and Direct3D 11.

## 构建播放器

在 Windows x64 安装 PowerShell 7.6，先用国服启动器运行一次卫月。在此目录执行

```powershell
pwsh -NoProfile -File .\build.ps1
```

默认使用 `%APPDATA%\XIVLauncherCN\addon\Hooks\dev`。也可用 `-DalamudLibPath` 指向包含 `Dalamud.dll` 和配套引用的目录。此脚本编译并嵌入 15 个着色器入口、HLSL 源码和图标，校验配套景深组件，输出至 `out/Runtime`。只做编译检查时传入 `-CheckOnly`。

| 输出文件 | 用途 |
| --- | --- |
| `SlotFX.dll` | 插件本体 |
| `SlotFX.json` | 卫月清单 |
| `SlotFX.Depth.dll` | 与本版匹配的外部景深组件 |
| `SlotFX.Depth.ReShade-LICENSE.md` | 组件使用的 ReShade 许可 |

保留四个文件，避免不同版本混用。外部景深功能可在拍照面板单独开关。构建脚本和加载器会核对配套的 SlotFX.Depth.dll。对于已加载的外部滤镜，组件按公开扩展接口、注册结果和画面深度判断兼容性，不限制滤镜产品版本。内置光效另行检查游戏客户端版本，版本不匹配时可在「更多」查看停用原因。

## 在 IDE 里开发

安装 .NET 10 SDK，执行下列命令。若不用默认的卫月目录，请先设置环境变量 `DALAMUD_HOME`。

```powershell
dotnet restore SlotFX.csproj --locked-mode
dotnet build SlotFX.csproj -c Release --no-restore
```

项目文件供 IDE 和本机 SDK 编译使用，发布包使用上方 PowerShell 流程。仓库沿用平铺文件名，例如 `Game.FilterDepth.cs` 对应游戏接口，`Render.Device.cs` 对应渲染设备。

## 快速检查

在卫月中只启用一份 SlotFX。打开 Penumbra 并启用配套作品，输入 `/slotfx`，打开总开关，穿戴作品指定的装备。用 Studio 中的星潮鳐联动示例时可站立执行 `/bow`，检查模型从环游切到致意再恢复。配对测试的预期行为见 [Paired Playback](../README.md#哪些效果能同步)。

## Build the player

On Windows x64, run `pwsh -NoProfile -File .\build.ps1` with PowerShell 7.6 and the Dalamud CN API 15 references. Use `-DalamudLibPath` for a custom SDK location. Keep all four files from `out/Runtime` together. The release build embeds the shader programs and checks the matching depth library and license. Use the project file for IDE builds with the .NET 10 SDK.

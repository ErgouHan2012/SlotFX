<p align="center"><img src="icon.png" width="76" height="76" alt="SlotFX"></p>

# SlotFX · 装备特效 / Equipment Effects

[安装](#简体中文) · [作者指南](#作者指南) · [English](#english) · [Creator guide](#creator-guide) · **[下载制作工具 / Download Studio](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-Studio-0.3.11.0.zip)**

ErgouHan · SlotFX 0.3.11.2 · 国服卫月 / Dalamud CN API 15 · Windows x64

## 简体中文

可直接读取pmp内特效文件，根据pmp内的标签检测到对应装备后播放pmp内特效，支持 Lightless、Mare 和 PlayerSync。

如果你听不懂，简单来说，忘了原生入口和装备槽限制吧，你现在可以在一件装备上加入任意多的avfx和含骨骼动画了。

### 安装

1. 在卫月设置 → 插件 → 第三方插件 → 第三方插件仓库，粘贴下面的链接，点 **＋** 并保存。

   ```text
   https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/PluginMaster.json
   ```

2. 在插件安装器搜索并安装 **SlotFX**。输入 `/slotfx`，勾选「启用 SlotFX」。
3. 在 Penumbra 导入支持 SlotFX 的 PMP，在自己的收藏集启用并重绘。穿上作者指定的装备，或切到对应站姿。

**眼镜特效**　在「面部配饰」里戴上指定款式和配色。同名头部装备不会触发。要让配对玩家也看见，双方都要更新到 SlotFX 0.3.11.0 或更高版本。

**想让配对玩家看见？** 双方开启 Penumbra、SlotFX 和「同步 VFX」，并允许 Lightless、Mare 或 PlayerSync 同步文件。只有穿戴方需要安装作品。使用 Lightless 时，请双方将 SlotFX 更新到 0.3.11.2 或更高版本。

**合影和剧情**　等装备特效出现后再进 GPose。剧情中默认隐藏特效，想显示就打开 `/slotfx`，取消勾选「过场动画中隐藏特效」。这个开关不影响合影。

### 作者指南

**[下载 SlotFX Studio 0.3.11.0](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-Studio-0.3.11.0.zip)** · [安装 .NET 10 桌面运行时（Windows x64）](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)

#### 做一枚戴上就会出现星潮鳐的戒指

1. 完整解压，双击 `制作 Penumbra 模组.cmd`，点 **载入示例**，填作者名。
2. 工具已选好 **右戒、模型号 53、变体 1**。选「保留外观」，点 **导出 PMP**，保存为 `星潮鳐.pmp`。
3. 在 Penumbra 导入这个 PMP，启用并重绘。右手戴上 **皇帝的新戒指**，星潮鳐就会出现。摘掉右戒，它会消失。

#### 给自己的模型加光效

1. 打开 `SlotFX-Editor.html`，点「从 GLB 新建」，选带贴图的 GLB。选一个动画片段，点「取动画长度」。
2. 点「导入光效」，一起选 AVFX 和它引用的自定义 ATEX。想让光点跟着尾巴动，就选「位置跟随」，再把「目标挂点」设成尾尖骨骼。
3. 点「导出工程 ZIP」，把 ZIP 拖进桌面工具。填作者名，选装备，导出 PMP。把 PMP 发给玩家，注明触发装备。工程 ZIP 留给自己修改。

**怎么选装备？** 桌面工具和网页编辑器都内置了国服装备表。输入中文名或物品 ID，点「搜索」选装备。也可以照着 `/slotfx` → 更多 → 当前外观手填编号。

**面部配饰**　选「面部配饰」，搜 `44259` 选椭圆眼镜。选「全部配色」时，换框色也能继续播放。选「金框椭圆眼镜」时，换成银框就会收起。

#### 已经有 PMP

| 手里的素材 | 怎么做 |
| --- | --- |
| 情感动作里的道具 | 把带独立道具模型和动画的原始 PMP 拖进桌面工具，选穿戴后要触发的装备。 |
| 站姿里的道具 | 拖入原站姿 PMP，保留「自动」挂点。导出后停用原包，启用新包。走动或换站姿时道具会收起。 |
| 已做好的 SlotFX 装备作品 | 拖入成品 PMP，改选触发装备。 |
| 现成的装备模组 | 先打开新增特效的工程，再选「合并装备 PMP」→「选择装备包」，载入原装备 PMP。原模型、材质和光效会一起打包。 |

所有路线最后都点「导出 PMP」。每件作品最多加 12 层光效。

<details>
<summary>第一次转换情感动作或站姿 PMP</summary>

拖入原包后展开「高级选项」。选择装有 NumPy 的 Python 3.11+、PowerShell 7.6+ 的 `pwsh.exe` 和 TexTools 的 `xivModdingFramework.dll`。情感动作或有独立动画的道具还要选含 `blenderassist.exe` 和 `tofbx.exe` 的 BlenderAssist 文件夹。工具从国服卫月读取 `BCnEncoder.dll`。

</details>

### 致谢

感谢 [wozaiha](https://github.com/wozaiha) 在 [PR #2](https://github.com/ErgouHan2012/SlotFX/pull/2) 中加入 Lightless Sync 支持，让多个同步插件可以同时工作。

感谢 [0ceal0t](https://github.com/0ceal0t) 和所有为 [VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor) 做出贡献的开发者。

早期的 SlotFX 借助 VFXEditor 创建、跟踪和回收游戏原生 AVFX。为了让没有安装 VFXEditor 的玩家也能使用这些光效，我们后来加入了内置播放器，并保留了对 VFXEditor 的支持。

---

## English

SlotFX plays animated models and effects when you equip an item or enter an idle pose. Each mod can add up to 12 VFX layers.

### Install

1. In Dalamud CN settings, open **Plugins → Third-party repositories**. Add this URL with **+** and save.

   ```text
   https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/PluginMaster.json
   ```

2. Install **SlotFX** in the plugin installer. Run `/slotfx` and turn on **Enable SlotFX**.
3. Import a compatible PMP into Penumbra, enable it in your collection and redraw. Equip the specified appearance or switch to the matching idle pose.

**Glasses effects**　Equip the specified style and color in **Facewear**. Head gear with the same name won't trigger the effect. Both players need SlotFX 0.3.11.0 or later to share facewear effects.

To share effects, both players enable Penumbra, SlotFX and **Sync VFX** and allow file sync in Lightless, Mare or PlayerSync. Only the wearer needs the mod. If you use Lightless, both players should update SlotFX to 0.3.11.2 or later.

**Group Pose and cutscenes**　Wait for equipment effects to appear before entering GPose. To show effects in story scenes, open `/slotfx` and uncheck **Hide effects in cutscenes**. This setting leaves GPose unchanged.

### Creator guide

**[Download Studio 0.3.11.0](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-Studio-0.3.11.0.zip)** · [Install .NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

#### Make a ring that summons StarRay

1. Extract the entire ZIP and run `制作 Penumbra 模组.cmd`. Click **载入示例** (Load sample) and enter your name in **作者名**.
2. Keep the preset right ring, model `53`, variant `1`. Leave **保留外观** selected and click **导出 PMP** (Export PMP).
3. Import the PMP into Penumbra, enable it and redraw. Equip **The Emperor’s New Ring** on your right hand. StarRay should appear when you equip the ring and disappear when you take it off.

#### Add VFX to your own model

1. Open `SlotFX-Editor.html`. Click **从 GLB 新建** and pick a GLB with embedded textures. Select an animation and click **取动画长度** to match its duration.
2. Use **导入光效** to select an AVFX file and its custom ATEX textures together. To attach a light to a tail, choose **位置跟随** and select the tail bone under **目标挂点**.
3. Click **导出工程 ZIP** and drag the ZIP into Studio. Enter your name, choose the gear and click **导出 PMP**. Send players the PMP and the trigger. Keep the ZIP for edits.

Both editors include the Chinese gear list. Search offline by Chinese name or item ID with **搜索**. You can also copy the numbers from `/slotfx` → **More → Current appearance**.

For **facewear**, select **面部配饰** and search for `44259` (Oval Spectacles). Choose **全部配色** to keep the effect playing across colors. Choose **金框椭圆眼镜** to show it only on gold frames.

#### Start from an existing PMP

| Starting point | Steps |
| --- | --- |
| Emote with an animated prop | Drop the original PMP into Studio and choose the gear that will trigger the prop. |
| Idle prop | Drop the original idle PMP into Studio. Keep the automatic attachment. Disable the original mod when testing the new one. Walking or changing poses should hide the prop. |
| Existing SlotFX gear mod | Drop the finished PMP into Studio and change the trigger. |
| Existing gear mod | Open the effect project first. Select **合并装备 PMP → 选择装备包** and pick the gear PMP to keep its model, materials and effects. |

Finish with **导出 PMP** (Export PMP).

<details>
<summary>First-time setup for emote and idle conversion</summary>

Drop the original PMP into Studio and open **高级选项**. Select Python 3.11+ with NumPy, PowerShell 7.6+ (`pwsh.exe`) and the TexTools framework (`xivModdingFramework.dll`). Emotes and independently animated props also need the BlenderAssist folder containing `blenderassist.exe` and `tofbx.exe`. Studio reads `BCnEncoder.dll` from Dalamud CN.

</details>

### Acknowledgements

Thank you to [wozaiha](https://github.com/wozaiha) for adding Lightless Sync support and enabling multiple sync plugins to work together in [PR #2](https://github.com/ErgouHan2012/SlotFX/pull/2).

Thank you to [0ceal0t](https://github.com/0ceal0t) and everyone who contributed to [VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor).

Early versions of SlotFX used VFXEditor to create, track, and release native AVFX instances. We later added built-in playback so players could use these effects without installing VFXEditor. SlotFX still supports VFXEditor.

[反馈 / Issues](https://github.com/ErgouHan2012/SlotFX/issues) · [播放器 / Player ZIP](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-0.3.11.2.zip)

<details>
<summary>SHA-256</summary>

| File | SHA-256 |
| --- | --- |
| `SlotFX-0.3.11.2.zip` | `6efe86a0df67fa5195ad0f566dddb4c6e16dc88aa64f03e88a5ec3455860458c` |
| `SlotFX-Studio-0.3.11.0.zip` | `cd25d50aa52c008445e663a975d993841051ba94a966cba8d371a7246cbe24be` |

</details>

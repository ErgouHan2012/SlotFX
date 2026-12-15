<p align="center"><img src="icon.png" width="96" height="96" alt="SlotFX"></p>

# SlotFX · 装备特效 / Equipment Effects

[简体中文](#简体中文) · [作者指南](#作者指南) · [English](#english) · [Creator guide](#creator-guide)

作者 / Author **ErgouHan** · `0.3.7.0` · 国服卫月 / Dalamud CN API 15 · Windows x64

## 简体中文

**简单来说，戴上一枚戒指，就能让带骨骼动画的模型和多层光效跟着你走。** 换下戒指，特效就收起。也可以把道具绑定到某个站姿，只在摆出这个站姿时显示。

SlotFX 通过 Penumbra 读取兼容 PMP 里的触发信息和特效资源。这些模型和 AVFX 可以共用一件装备作为触发条件，无需占用装备原生的特效入口，也不用先做情感动作。当前每件作品最多支持 **12 层额外光效**。支持通过 Mare 或 PlayerSync（PS）配对显示。

### 安装与更新

复制下方整行链接，在卫月设置 →「插件」→「第三方插件」里粘贴到「第三方插件仓库」，点加号并保存。后续更新沿用同一链接。

```text
https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/PluginMaster.json
```

1. 打开卫月插件安装器，搜索 `SlotFX`，核对作者 `ErgouHan` 后安装。用过开发版的玩家请先停用旧版，避免重复加载。
2. 启用 Penumbra，准备一份作者标明支持 SlotFX 的 PMP。插件本身不附带作品。
3. 在 Penumbra 的本人收藏集启用作品并重绘。输入 `/slotfx`，勾选「启用装备特效」和「Penumbra 装备」里的「加载本人的 Penumbra 装备」。穿上指定外观或进入指定站姿。

### 光效与配对显示

- **本人光效**　先确认模型正常，再勾选「本人额外 AVFX」。可选「内置 AVFX 播放」或兼容的 VFXEditor 1.9.4.6。内置播放仍在测试，仅适用于已适配的国服 DX11 客户端。客户端更新后若提示不兼容，可先关闭额外光效，保留模型。
- **观看方**　双方都启用 SlotFX、Penumbra 和兼容的同步服务。观看方在「Mare 同步」勾选「显示 Mare 配对玩家的装备模型」，按需开启「同时播放收到的额外 AVFX」。SlotFX 只加载已同步到本机的资源，文件传输由同步服务负责。

### 作者指南

> **后续会提供独立的 SlotFX 转换工具。** 当前仓库只发布播放器。普通 PMP 仅改文件名、添加 Penumbra 标签或放入一份 AVFX，都不会自动获得 SlotFX 支持。

**现在可以先准备素材。** 用自己的素材或已获授权的源文件，保留模型的骨架、蒙皮权重、动画、材质和贴图。如果光效挂在模型上，请保留对应骨骼、原始挂点、AVFX 及其引用的 ATEX 贴图。

| 你想做的效果 | 需要准备什么 |
| --- | --- |
| 把情感动作里的道具变成装备常驻特效 | 带独立道具模型、骨架、道具动画和时间轴的原始 PMP。只有人物动作的 PAP 无法生成独立道具。 |
| 保留原站姿，抱着的道具随站姿出现 | 保留人物站姿循环、道具和光效。切换站姿或走动时应收起道具。 |
| 给已有装备加环身模型和光效 | 保留能单独工作的装备 PMP 作为底包，另备带骨骼和循环动画的 GLB 或可转换的道具作品。原装备模型和挂在它上面的光效可继续由游戏播放。 |

**工具发布后的制作流程**

1. **选择触发条件。** 装备作品按显示外观匹配。在 `/slotfx` →「Penumbra 装备」核对槽位、模型和变体。左右戒分开，主副手还要核对部件号。使用 Glamourer 时看「按绘制外观」的读数。站姿作品则选原站姿循环。
2. **设置模型和挂点。** 环身模型跟随角色根骨 `n_root`。要让光晕跟着道具摆动，就把它绑定到道具上对应的动画骨骼。可以保留原装备外观，也可以合并已有装备底包。
3. **导出新的 PMP。** 工具会写入 SlotFX 专用入口、触发信息、骨骼权重、动画数据和光效资源映射。玩家只需安装成品 PMP，无需安装制作工具。
4. **单独测试成品。** 停用原包和占用相同入口的其他作品，重绘后检查触发、移动、循环和收起。配对测试时，再确认观看方能看到同样的模型与光效。发布时写明触发外观或站姿、所需插件版本和素材署名。

#### 示例 · 右戒触发

用「皇帝的新戒指」的右戒外观触发环身特效时，工程里 `equipment` 的值如下。

```json
{"slot":"rightRing","model":53,"variant":1}
```

工具会生成 `vfx/common/eff/slotfx3s08m0053.avfx` 入口和配套数据。上面的 JSON 只描述触发条件，不能单独放进普通 PMP 使用。无需替换戒指模型。把戒指从右手换到左手时，右戒特效应当收起。

### 常见问题

| 现象 | 检查方法 |
| --- | --- |
| 装了插件，没有特效 | 核对作品是否支持 SlotFX、当前收藏集是否启用，以及外观或站姿是否匹配。 |
| 主副手没触发 | 依次核对模型、部件、变体。两端都要看到目标外观。 |
| 有模型，没有光效 | 检查额外 AVFX 开关、播放器状态和「资源齐全」数量。 |
| 对方看不见 | 确认双方已配对并允许同步，再核对观看端的临时收藏集、作品入口和贴图。 |

**只加载可信的作品。** 原生光效由游戏客户端解析。粒子定义、发射器或材质数量超出客户端支持范围时，可能导致崩溃。

`/slotfx off` 停止本机扩展特效，`/slotfx on` 恢复。要停止原生替换或对外展示，请卸下对应装备，或在 Penumbra 停用作品并重绘。卸载前请先停止播放。

### 开发进度

这是 SlotFX 第三方仓库的首个版本，支持装备和站姿触发、模型骨骼挂点、滚动材质与配对显示。

SlotFX 仍在开发中。现阶段通过 Penumbra 读取资源，能识别 Glamourer 设置的装备外观。未来如果同步插件开放相应接口，我们计划探索独立挂载，让玩家无需换上特定装备就能穿戴特效。

[下载本版安装包](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-0.3.7.0.zip) · [反馈问题](https://github.com/ErgouHan2012/SlotFX/issues)

反馈时请附上版本、复现步骤和「复制装备诊断」中的相关行。公开前请移除角色名、配对标识和个人路径。

---

## English

**Equip a ring and a fully animated model can follow you, complete with its own visual effects.** Take the ring off and the effects disappear. Creators can also tie a prop to a specific idle pose so it only appears while you hold that pose.

SlotFX reads trigger data and assets from compatible PMPs through Penumbra. A single piece of gear can play a model with its own animated skeleton and up to **12 additional effect layers**. It leaves the item's native VFX slot free and doesn't require an emote. Paired players can see the effects through Mare or PlayerSync (PS).

### Installation and updates

This build targets **Dalamud CN**. The Chinese labels below match the in-game settings. In Dalamud settings, go to Plugins → Third-party plugins, paste the URL below into the repository list, click **+** and save. Keep this URL for updates.

```text
https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/PluginMaster.json
```

1. Search for `SlotFX` in the plugin installer and check that the author is `ErgouHan`. Disable any development copy before installing.
2. Enable Penumbra and get a PMP marked as SlotFX-compatible by its creator. No mods are bundled with the plugin.
3. Enable the PMP in your personal collection and redraw your character. Type `/slotfx`, turn on **启用装备特效**, then enable **加载本人的 Penumbra 装备** under **Penumbra 装备**. Equip the specified appearance or enter the required idle pose.

### Effects and paired players

- **Your effects** Check that the model appears, then enable **本人额外 AVFX**. Choose the experimental built-in player (**内置 AVFX 播放**) or VFXEditor 1.9.4.6. The built-in player supports specific Chinese DX11 client builds. If it becomes unavailable after an update, you can keep the model visible with extra effects turned off.
- **Viewing a paired player** Both players need SlotFX, Penumbra and a compatible sync service. Under **Mare 同步**, enable **显示 Mare 配对玩家的装备模型** for models and optionally **同时播放收到的额外 AVFX** for effects. SlotFX loads assets delivered by your sync service. It does not transfer files itself.

### Creator guide

> **A separate SlotFX conversion tool will be released later.** This repository currently provides the player plugin only. Renaming a regular PMP, adding a Penumbra tag or dropping an AVFX into the package won't make it compatible.

**What to prepare now** Use assets you own or have permission to distribute. Keep the skeleton, skin weights, animations, materials and textures. For effects attached to the model, keep the animated bones, original attachment points, AVFX files and any ATEX textures they reference.

| Goal | Source material |
| --- | --- |
| Turn an emote prop into a persistent equipment effect | The original PMP with a separate prop model, skeleton, prop animation and timeline. A character-only PAP cannot supply an independent prop. |
| Keep the original idle pose and show a prop only during that pose | Keep the character's idle loop, prop and effects together. Walking or changing poses should hide the prop. |
| Add an animated effect around a character wearing an existing gear mod | Keep the working gear PMP as a base. Prepare a separate rigged GLB with a looping animation or a compatible prop mod. The game can continue to render the original gear and its attached effects. |

**Workflow once the tool is available**

1. **Choose a trigger.** Under `/slotfx` → **Penumbra 装备**, check the appearance's slot, model and variant. Left and right rings are separate. Main and off hands also need the part ID. With Glamourer, use the displayed appearance under **按绘制外观**. For an idle prop, select the original idle loop.
2. **Set up the model and attachments.** A character-wide effect follows the root bone, `n_root`. To make a halo move with a prop, attach it to the corresponding animated bone on that prop. You can leave the original gear untouched or merge an existing gear PMP.
3. **Export a new PMP.** The tool writes the SlotFX entry, trigger data, skin weights, animation data and effect mappings. Players only need the finished PMP and the runtime plugins.
4. **Test the exported mod on its own.** Disable the source mod and any competing entries, then redraw. Check appearance changes, movement, looping and cleanup. Test with a paired viewer as well. List the required appearance or pose, plugin version and asset credits when publishing.

#### Example · Right ring

To trigger an effect with the Emperor’s New Ring on the right hand, use this value for `equipment` in the source project.

```json
{"slot":"rightRing","model":53,"variant":1}
```

The tool generates the entry `vfx/common/eff/slotfx3s08m0053.avfx` and its companion assets. The JSON alone only describes the trigger. Adding it to a regular PMP won't convert the mod. You can leave the ring model untouched. Move the ring to the left hand to verify that the effect stops.

### Troubleshooting

| Symptom | What to check |
| --- | --- |
| Nothing appears | Confirm the PMP supports SlotFX, is enabled in your active collection and matches your appearance or idle pose. |
| A main-hand or off-hand effect won't start | Check the model, part and variant in that order. Both players need to see the target appearance. |
| The model appears without effects | Check the extra AVFX toggles, player status and resource count under **资源齐全**. |
| A paired player sees nothing | Check pairing and sync permissions, then the viewer's temporary collection, SlotFX entry and textures. |

**Use trusted mods only.** The game parses native effects. Exceeding the client's limits for particle definitions, emitters or materials can cause a crash.

`/slotfx off` stops effects locally. Use `/slotfx on` to resume. To remove native replacements or stop showing an effect to others, unequip the item or disable the PMP in Penumbra and redraw. Stop playback before uninstalling.

### Development status

This first repository release supports equipment and idle triggers, bone attachments, scrolling textures and paired viewing.

SlotFX is still in development. It reads assets through Penumbra and recognizes appearances set by Glamourer. If sync plugins expose the necessary interfaces, we plan to explore attaching effects directly to a character without requiring a specific item.

[Download this release](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-0.3.7.0.zip) · [Report an issue](https://github.com/ErgouHan2012/SlotFX/issues)

Include your version, steps to reproduce and the relevant lines from **复制装备诊断**. Remove character names, pairing identifiers and personal file paths before posting.

### 安装包校验 / Package SHA-256

```text
903c6e5de7fde7987a118ccef2dddcca2416bb3d3d44fe04413a17ef6d32409d
```

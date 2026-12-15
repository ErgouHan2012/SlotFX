<p align="center"><img src="icon.png" width="96" height="96" alt="SlotFX"></p>

# SlotFX · 装备特效 / Equipment Effects

[简体中文](#简体中文) · [作者指南](#作者指南) · [English](#english) · [Creator guide](#creator-guide)

作者 / Author **ErgouHan** · `0.3.8.0` · 国服卫月 / Dalamud CN API 15 · Windows x64

## 简体中文

可直接读取pmp内特效文件，根据pmp内的标签检测到对应装备后播放pmp内特效，支持mare和ps等同步插件。

如果你听不懂，简单来说，忘了原生入口和装备槽限制吧，你现在可以在一件装备上加入任意多的avfx和含骨骼动画了。

### 安装与更新

复制下方整行链接，在卫月设置 →「插件」→「第三方插件」里粘贴到「第三方插件仓库」，点加号并保存。后续更新沿用同一链接。

```text
https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/PluginMaster.json
```

1. 打开卫月插件安装器，搜索 `SlotFX`，核对作者 `ErgouHan` 后安装。用过开发版的玩家请先停用旧版，避免重复加载。
2. 启用 Penumbra，准备一份作者标明支持 SlotFX 的 PMP。插件本身不附带作品。
3. 在 Penumbra 的本人收藏集启用作品并重绘。输入 `/slotfx`，勾选「启用 SlotFX」，穿上作者指定的外观或切到指定站姿。换下装备，或离开对应站姿，特效就会收起。

### 四个开关怎么用

| 开关 | 作用 |
| --- | --- |
| 启用 SlotFX | 打开或停止本机播放。首次安装时需要自己打开。 |
| 显示自己的特效 | 显示自己的模型、动画和光效。 |
| 同步 VFX (Mare / PS) | 显示配对玩家已同步的模型和光效。 |
| 内置 VFX 播放 | 直接播放光效，无需安装 VFXEditor。 |

右上角点 **English** 切换语言。后三项新安装默认开启。用过旧版的玩家会保留原设置，升级后可以在这里检查开关。

配对显示需要双方都启用 SlotFX、Penumbra 和兼容的 Mare 或 PlayerSync（PS），并允许同步。文件由同步插件传输。关闭本机的同步开关，只会改变你看到的内容。

### 作者指南

> **后续会提供独立的 SlotFX 转换工具。** 当前仓库只发布播放器。普通 PMP 仅改文件名、添加 Penumbra 标签或放入一份 AVFX，都不会自动获得 SlotFX 支持。

上面说的「任意多」是指可以突破原生装备只有一个 AVFX 入口的限制。当前每件作品最多支持 **12 层额外光效**。

**现在可以先准备素材。** 用自己的素材或已获授权的源文件，保留模型的骨架、蒙皮权重、动画、材质和贴图。如果光效挂在模型上，请保留对应骨骼、原始挂点、AVFX 及其引用的 ATEX 贴图。

| 你想做的效果 | 需要准备什么 |
| --- | --- |
| 把情感动作里的道具变成装备常驻特效 | 带独立道具模型、骨架、道具动画和时间轴的原始 PMP。只有人物动作的 PAP 无法生成独立道具。 |
| 保留原站姿，抱着的道具随站姿出现 | 保留人物站姿循环、道具和光效。切换站姿或走动时应收起道具。 |
| 给已有装备加环身模型和光效 | 保留能单独工作的装备 PMP 作为底包，另备带骨骼和循环动画的 GLB 或可转换的道具作品。原装备模型和挂在它上面的光效可继续由游戏播放。 |

**工具发布后的制作流程**

1. **选择触发条件。** 进入 `/slotfx` →「更多」→「当前外观」，核对槽位、模型和变体。左右戒分开，主副手还要核对部件号。使用 Glamourer 时按实际显示的外观匹配。站姿作品选择原站姿循环。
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
| 有模型，没有光效 | 检查「内置 VFX 播放」及「更多」→「显示选项」中的附加光效。内置播放需要已适配的国服 DX11 客户端。关掉内置播放后，光效需要 VFXEditor 1.9.4.6。 |
| 对方看不见 | 双方核对配对权限和显示外观。观看方开启「同步 VFX」。临时收藏集仍缺少入口或贴图时，穿戴方可在「更多」→「我的作品」为当前作品启用一次同步星点。 |

**只加载可信的作品。** 原生光效由游戏客户端解析。粒子定义、发射器或材质数量超出客户端支持范围时，可能导致崩溃。

`/slotfx off` 停止本机扩展特效，`/slotfx on` 恢复。要停止原生替换或对外展示，请卸下对应装备，或在 Penumbra 停用作品并重绘。卸载前请先停止播放。

### 开发进度

设置只留四个常用开关，可切换中文和英文。新安装默认开启同步 VFX 和内置播放，输入 /slotfx 打开总开关就能用。已在使用的配置保留原设置。

SlotFX 仍在开发中。现阶段通过 Penumbra 读取资源，能识别 Glamourer 设置的装备外观。未来如果同步插件开放相应接口，我们计划探索独立挂载，让玩家无需换上特定装备就能穿戴特效。

[下载本版安装包](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-0.3.8.0.zip) · [反馈问题](https://github.com/ErgouHan2012/SlotFX/issues)

反馈时请附上版本、复现步骤和「更多」→「复制诊断」中的相关行，公开前请移除角色名、配对标识和个人路径。

---

## English

SlotFX reads the effects and trigger information in a compatible PMP. Equip the matching gear and the effects play. Mare and PlayerSync (PS) can sync them with paired players.

In plain English, you can put several effects and a model with its own bone animations on a single item. You don’t need a spare VFX slot or an emote to start them.

### Installation and updates

This build targets **Dalamud CN**. In Dalamud settings, go to Plugins → Third-party plugins, paste the URL below into the repository list, click **+** and save. Keep this URL for updates.

```text
https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/PluginMaster.json
```

1. Search for `SlotFX` in the plugin installer and check that the author is `ErgouHan`. Disable any development copy before installing.
2. Enable Penumbra and get a PMP marked as SlotFX-compatible by its creator. No mods are bundled with the plugin.
3. Enable the PMP in your personal collection and redraw your character. Type `/slotfx`, select **Enable SlotFX** and equip the specified appearance or enter the required idle pose. The effect stops when you change gear or leave the pose.

### The four switches

| Switch | What it does |
| --- | --- |
| Enable SlotFX | Starts or stops playback on your screen. Turn it on after installing. |
| Show my effects | Shows your own models, animations and VFX. |
| Sync VFX (Mare / PS) | Shows models and effects received from paired players. |
| Use built-in VFX player | Plays effects without VFXEditor. |

Use the button in the top right to switch between **中文** and **English**. The last three switches are on by default for new installs. Existing setups keep their preferences.

Both players need SlotFX, Penumbra and a compatible sync service with the relevant permissions enabled. Mare or PlayerSync handles file transfers. Turning off sync in SlotFX only changes what you see.

### Creator guide

> **A separate SlotFX conversion tool will be released later.** This repository currently provides the player plugin only. Renaming a regular PMP, adding a Penumbra tag or dropping an AVFX into the package won't make it compatible.

A mod can use up to **12 additional VFX layers** without occupying the item’s native VFX slot.

**What to prepare now** Use assets you own or have permission to distribute. Keep the skeleton, skin weights, animations, materials and textures. For effects attached to the model, keep the animated bones, original attachment points, AVFX files and any ATEX textures they reference.

| Goal | Source material |
| --- | --- |
| Turn an emote prop into a persistent equipment effect | The original PMP with a separate prop model, skeleton, prop animation and timeline. A character-only PAP cannot supply an independent prop. |
| Keep the original idle pose and show a prop only during that pose | Keep the character's idle loop, prop and effects together. Walking or changing poses should hide the prop. |
| Add an animated effect around a character wearing an existing gear mod | Keep the working gear PMP as a base. Prepare a separate rigged GLB with a looping animation or a compatible prop mod. The game can continue to render the original gear and its attached effects. |

**Workflow once the tool is available**

1. **Choose a trigger.** Open `/slotfx` → **More** → **Current appearance** to check the slot, model and variant. Left and right rings are separate. Check the part ID for main and off hands, too. Glamourer users should match the displayed appearance. For an idle prop, choose the original idle loop.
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
| The model appears without effects | Check **Use built-in VFX player** and the VFX options under **More** → **Display**. Built-in playback requires a supported Chinese DX11 client. With it off, VFX playback requires VFXEditor 1.9.4.6. |
| A paired player sees nothing | Check permissions and the visible gear on both sides. The viewer should enable **Sync VFX**. If the temporary collection still lacks the entry or textures, the wearer can use **More** → **My mods** → **Start sync marker once** for that mod. |

**Use trusted mods only.** The game parses native effects. Exceeding the client's limits for particle definitions, emitters or materials can cause a crash.

`/slotfx off` stops effects locally. Use `/slotfx on` to resume. To remove native replacements or stop showing an effect to others, unequip the item or disable the PMP in Penumbra and redraw. Stop playback before uninstalling.

### Development status

The new settings window has four switches and supports Chinese and English. New installations start with synced effects and built-in VFX playback selected. Existing setups keep their preferences.

SlotFX is still in development. It reads assets through Penumbra and recognizes appearances set by Glamourer. If sync plugins expose the necessary interfaces, we plan to explore attaching effects directly to a character without requiring a specific item.

[Download this release](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-0.3.8.0.zip) · [Report an issue](https://github.com/ErgouHan2012/SlotFX/issues)

When reporting an issue, include your version, steps to reproduce and the relevant lines from **More** → **Copy diagnostics**. Remove character names, pairing identifiers and personal file paths before posting.

### 安装包校验 / Package SHA-256

```text
9b2a8217a1581c3b3bdfa1e11080dfa2887e8718c86d97381826c462515f0082
```

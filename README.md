<p align="center"><img src="icon.png" width="76" height="76" alt="SlotFX"></p>

# SlotFX · 装备特效 / Equipment Effects

**[更新日志 / Release notes](CHANGELOG.md)** · [安装](#简体中文) · [作者指南](#作者指南) · [English](#english) · [Creator guide](#creator-guide) · **[下载制作工具 / Download Studio](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-Studio-0.3.15.0.zip)**

ErgouHan · SlotFX 0.3.18.3 · 国服卫月 / Dalamud CN API 15 · Windows x64

## 简体中文

佩戴装备、切换站姿或做出作品绑定的情感动作，让模型与光效跟随角色。作品可以自带高光、边缘光和流动扫光。

**[查看 0.3.18.3 完整更新日志与同步范围](CHANGELOG.md)** · [下载播放器 ZIP](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-0.3.18.3.zip) · [下载 Studio 0.3.15.0](SlotFX-Studio-0.3.15.0.zip)

**0.3.18.3** 扩展了外部景深支持。SlotFX 按滤镜提供的接口和当前画面的深度条件连接，不会因软件版本未经测试而拦截。AuroraShade R13.5 已完成离线核验，**游戏内兼容性未经实测**。

用过外部景深功能的玩家，更新后建议完整重启游戏，确保新版景深组件生效。同步范围不变，原有作品和 Studio 无需更新。

### 安装

1. 在卫月设置 → 插件 → 第三方插件 → 第三方插件仓库，粘贴下面的链接，点 **＋** 并保存。

   ```text
   https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/PluginMaster.json
   ```

2. 在插件安装器搜索并安装 **SlotFX**。输入 `/slotfx`，勾选「启用 SlotFX」。
3. 在 Penumbra 导入支持 SlotFX 的 PMP，在自己的收藏集启用并重绘。穿上作者指定的装备，或切到对应站姿。

**眼镜特效**　在「面部配饰」里戴上指定款式和配色。同名头部装备不会触发。

### 哪些效果能同步

双方都更新 SlotFX、启用 Penumbra，允许 Lightless Sync（LL）、Mare 或 PlayerSync 配对同步文件，并在 `/slotfx` 开启「同步 VFX」。只有穿戴方需要安装作品，并打开「显示自己的特效」「本人的附加光效」和「自动同步我的作品」。等资源传完再试。

| 操作 | 配对玩家看到的效果 |
| --- | --- |
| 在 Penumbra 启用作品，穿戴或幻化指定装备、切换绑定站姿 | 能看到默认动画、模型和已传输的附加光效。 |
| 在游戏里做作品绑定的表情 | 能看到联动。双方分别根据角色动作播放，时间可能略有差异。 |
| 作者写入作品的材质、高光、边缘光与扫光 | 可以看到，效果受各自光照与滤镜影响。 |
| 直接在 SlotFX 导入、特效栏和模板 | 只在本机生效。 |
| 手选动画、重播、调整位置、挂点、大小或旋转 | 只在本机生效。对方仍按作品设定和角色动作播放。 |
| 定格选帧、景深、滤镜、显示开关、接收距离和显示上限 | 只在本机生效。 |

即使没穿戴，Penumbra 中已启用的作品也可能上传资源。暂时不用时，请在 Penumbra 停用该模组。**解除作品与光效上限可能导致游戏崩溃。**

### 拍照和本地管理

- 在集体动作模式下用 `/slotfx photo` 定格本人的模型动画并选帧，用 `/slotfx play` 恢复。原生 AVFX 会继续播放。
- 使用 AuroraShade 或 ReShade 时，先启用 ADOF、CinematicDOF 等景深并确认滤镜能读取场景深度。R13.5 默认使用的 `Off.ini` 没有开启景深。输入 `/slotfx photo`，勾选「外部景深使用模型深度」。隐藏界面拍照时，同时开启「隐藏界面时在滤镜前合成」。
- 看见「景深已收到模型深度」表示本帧已传递。滤镜稍后加载时会自动重试。遇到崩溃请停用此选项并反馈。
- 输入 `/slotfx source` 打开模组目录或管理导入的 PMP。永久删除会清空所选解包目录，原始 PMP 和 Penumbra 的模组保留。
- 旧版设置占用某个导入副本时，可在「已导入」中解除旧版关联，文件会保留。特效栏仍属实验功能，暂不建议使用。

**合影和剧情**　等装备特效出现后再进 GPose。剧情中默认隐藏特效，想显示就打开 `/slotfx`，取消勾选「过场动画中隐藏特效」。这个开关不影响合影。

### 作者指南

**[下载 SlotFX Studio 0.3.15.0](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-Studio-0.3.15.0.zip)** · [安装 .NET 10 桌面运行时（Windows x64）](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)

#### 让作品响应角色表情

在解压后的 `SlotFX-Tools/Examples/Creator/动作与四贴图` 找到 `maps.zip`、`motions.json` 和 `motion.glb`。将三份文件拖入桌面工具的「表情联动」，检查「环游」与「致意」，填入作者名并导出 PMP。启用后穿戴指定装备，站立时用 `/bow` 检查切换。

每件作品最多 15 条表情规则和 16 段动画，含待机。部分动作会随目标、姿势或场景切换时间线，请测试要支持的变体。还可在「编辑材质光效」中试用 14 份材质预设、镜面高光、边缘光和扫光。压缩包只带工具及通用示例。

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

SlotFX plays animated models and effects when you equip an item or enter an idle pose. Authors can bind animations to emotes and add material highlights, rim lights and sweeps. Each work supports up to 12 VFX layers.

**0.3.18.3** expands support for external depth of field. SlotFX checks the filter’s add-on interfaces and the current frame’s depth data. Compatible software can connect even if its version is new. AuroraShade R13.5 passed offline checks and **has not been tested in game**.

If you have used external depth of field, restart the game after updating so it loads the new depth companion. Pairing works as before. Existing works and Studio need no update.

### Install

1. In Dalamud CN settings, open **Plugins → Third-party repositories**. Add this URL with **+** and save.

   ```text
   https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/PluginMaster.json
   ```

2. Install **SlotFX** in the plugin installer. Run `/slotfx` and turn on **Enable SlotFX**.
3. Import a compatible PMP into Penumbra, enable it in your collection and redraw. Equip the specified appearance or switch to the matching idle pose.

**Glasses effects**　Equip the specified style and color in **Facewear**. Head gear with the same name won't trigger the effect.

### What paired players see

Both players should update SlotFX, enable Penumbra and **Sync VFX**, and allow file transfers in Lightless Sync (LL), Mare or PlayerSync. Only the wearer needs to install the work and enable their own effects, extra VFX and automatic sharing. Wait for transfers to finish.

| Feature | Visibility |
| --- | --- |
| Equipment, glamour or idle pose triggers from Penumbra | Paired players see the model, default animation and transferred VFX. |
| Emotes bound by the author | Both clients follow the character's actions. Timing can differ slightly. |
| Authored materials, highlights, rim lights and sweeps | Visible after transfer. Local lighting and filters can change the result. |
| Direct imports, effect rack and templates | Local only. |
| Manual animation selection, replay, size, position, rotation and attachment adjustments | Local only. Peers still follow the character's actions. |
| GPose frames, depth of field, filters, visibility, distance and display limits | Local only. |

An enabled Penumbra mod can transfer files even while unequipped. Disable unused mods in Penumbra. **Removing work and VFX limits may crash the game.**

### Photos and local files

- In GPose, use `/slotfx photo` to freeze and scrub your model animations. Resume with `/slotfx play`. Native AVFX keep playing.
- In AuroraShade or ReShade, enable a DOF effect such as ADOF or CinematicDOF and check that it can read scene depth. The default R13.5 preset `Off.ini` leaves DOF off. In `/slotfx photo`, enable **Use model depth for external DOF**. For shots without the HUD, also enable **Before filters when HUD is hidden**.
- “Model depth reached the DOF pass.” confirms delivery for that frame. SlotFX retries automatically when the filter loads late. If you experience a crash, disable this option and report the issue.
- Use `/slotfx source` to open your local folder or manage imports. Permanent deletion clears the selected unpacked folder. The original PMP and Penumbra installation are preserved.
- If an old setting blocks a local package, use **Unlink previous setting** under **Imports** to release it and keep the files. The effects panel is still experimental. We recommend leaving it unused for now.

**Group Pose and cutscenes**　Wait for equipment effects to appear before entering GPose. To show effects in story scenes, open `/slotfx` and uncheck **Hide effects in cutscenes**. This setting leaves GPose unchanged.

### Creator guide

**[Download Studio 0.3.15.0](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-Studio-0.3.15.0.zip)** · [Install .NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

#### Bind an animation to an emote

Open `SlotFX-Tools/Examples/Creator/动作与四贴图` and drop `maps.zip`, `motions.json` and `motion.glb` into **表情联动** in Studio. Preview both tracks, enter the author name and export a PMP. Equip the matching item and try `/bow` while standing.

Each work supports up to 15 rules and 16 clips including idle. Some emotes use different timelines depending on targets and poses. Test each variation you want to support. **编辑材质光效** lets you try 14 material presets, specular highlights, rim lights and sweeps. The download contains Studio and generic examples only.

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

[反馈 / Issues](https://github.com/ErgouHan2012/SlotFX/issues) · [播放器 / Player ZIP](https://raw.githubusercontent.com/ErgouHan2012/SlotFX/main/SlotFX-0.3.18.3.zip)

<details>
<summary>SHA-256</summary>

| File | SHA-256 |
| --- | --- |
| `SlotFX-0.3.18.3.zip` | `3050324df828c3faf6b9128b780786b6f0c4e63c3c56595bb6d905d1924f54b4` |
| `SlotFX-Studio-0.3.15.0.zip` | `0fbeeea4467d336d8a5e39732c3750b99677a099284ec68773b0cf662c68fa63` |

</details>

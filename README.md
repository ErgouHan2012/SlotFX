# <img src="icon.png" width="40" height="40" alt=""> SlotFX

**FINAL FANTASY XIV** · Dalamud CN API 15 · Windows x64 · Direct3D 11

[简体中文](#简体中文) · [English](#english) · [Changelog](CHANGELOG.md)

## 简体中文

**SlotFX** 是面向 FINAL FANTASY XIV 国服的 Dalamud 插件。它根据角色当前的装备外观或站姿，为角色附加 3D 模型和多层 VFX。只要角色保持对应的外观或站姿，模型就会跟随角色移动，并独立播放动作。

### Skeletal Animation

模型可以拥有独立于角色的 Skeleton 和 Animation Clips。角色执行指定的 Emote 时，模型可切换到对应的 Animation Clip。

SlotFX 支持以 GLB 封装的 [glTF 2.0 子集](SlotFX/Core.Glb.cs)。它逐帧计算各个 Joint 的变换，再由 Direct3D 11 的 [Vertex Shader](SlotFX/Skin.hlsl) 通过 Linear Blend Skinning (LBS) 更新 Skinned Mesh 的顶点位置。

### VFX

VFX 可以跟随模型上的特定 Joint。SlotFX 使用同一帧的 Pose 计算 VFX 的位置和 Skinned Mesh 的顶点位置，使效果随模型的局部动作一起移动。

对于原生 AVFX，SlotFX 负责创建、跟踪和释放实例，由游戏负责播放和绘制。受支持的国服版本可使用[内置实现](SlotFX/Game.NativeFx.cs)，也可通过 [VFXEditor Adapter](SlotFX/Game.Vfx.cs) 管理实例。

### GPose

在 GPose 中，玩家可以暂停自己角色的 SlotFX 模型动画，逐帧选择姿态。原生 AVFX 仍按游戏时间播放。当 ReShade Add-on API 可用且 Scene Depth 可读时，SlotFX 还可向兼容的 Depth of Field (DoF) 效果提供模型可见表面的近似深度。

<a name="哪些效果能同步"></a>

### Paired Playback

SlotFX 通过 Lightless Sync、Mare 或 PlayerSync 识别已配对的角色，并通过 Penumbra 读取共享资源。资源就绪后，双方各自根据观察到的角色状态播放模型动画与 VFX，进度可能略有差异。手动调整和 GPose 设置只在本机生效。

---

## English

**SlotFX** is a Dalamud plugin for the Chinese client of FINAL FANTASY XIV. It attaches 3D models and layered VFX to a character based on their visible gear or active idle pose. The models follow the character and play their own animations for as long as the matching gear or pose is active.

### Skeletal Animation

Each model can have its own skeleton and animation clips, independent of the character’s rig. When the character performs a mapped emote, the attached model can switch to the corresponding clip.

SlotFX supports a [subset of glTF 2.0](SlotFX/Core.Glb.cs) packaged as GLB. It evaluates joint transforms each frame. A Direct3D 11 [vertex shader](SlotFX/Skin.hlsl) applies linear blend skinning (LBS) to compute vertex positions for skinned meshes.

### VFX

VFX can follow individual joints on an animated model. SlotFX uses the same pose for skinning and effect placement, keeping each effect aligned with its joint as the model moves.

For native AVFX, SlotFX creates, tracks, and releases instances. The game handles playback and rendering. SlotFX provides a [built-in implementation](SlotFX/Game.NativeFx.cs) for supported CN client builds and an optional [VFXEditor adapter](SlotFX/Game.Vfx.cs).

### GPose

GPose controls let players pause animations on models attached to their own character and select individual frames. Native AVFX continue to run on the game clock. When the ReShade Add-on API and scene depth are available, SlotFX can also supply compatible depth of field (DoF) effects with approximate depth for visible model surfaces.

### Paired Playback

SlotFX resolves assets through Penumbra and identifies paired characters through Lightless Sync, Mare, or PlayerSync. Once the assets arrive, each client plays animations and VFX independently based on the character state it observes. Playback timing can vary between clients. Manual adjustments and GPose settings stay local.

---

## 致谢 · Acknowledgements

- SlotFX 早期通过 [0ceal0t](https://github.com/0ceal0t) 与社区共同开发的 [VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor) 管理原生 AVFX 实例。<br>
  Early versions of SlotFX relied on VFXEditor by 0ceal0t and its contributors to manage native AVFX instances.
- [wozaiha](https://github.com/wozaiha) 在 [PR #2](https://github.com/ErgouHan2012/SlotFX/pull/2) 中加入了 Lightless Sync 支持，并让多个配对插件可以同时工作。<br>
  wozaiha added Lightless Sync support and enabled multiple pairing plugins to work together.

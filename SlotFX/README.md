# SlotFX 玩家端

这里是国服卫月的插件源码。只想用插件，请看[安装说明](../README.md)。

## 编译

安装 .NET 10 SDK，先用国服启动器运行一次卫月。打开这个目录，在 PowerShell 中执行

```powershell
dotnet restore SlotFX.csproj --locked-mode
dotnet build SlotFX.csproj -c Release --no-restore
```

默认从 `%APPDATA%\XIVLauncherCN\addon\Hooks\dev` 读取 API 15。使用其他目录时，先将环境变量 `DALAMUD_HOME` 设为包含 `Dalamud.dll` 的文件夹。

构建完成后，在 `bin/Release/SlotFX/` 中找到 `latest.zip`。

## 测试

在卫月里加载编译好的 SlotFX，启用 Penumbra 和支持 SlotFX 的 PMP。输入 `/slotfx` 打开总开关，穿上对应装备。要测试同步，双方都需启用 SlotFX、Penumbra 和已配对的同步插件。

内置光效会核对国服 DX11 客户端版本。版本不匹配时会停用内置光效，具体原因可在「更多」里查看。

# KSP-TerrainDestruction

Kerbal Space Program 1.12.x 的**独立地形碰撞/破坏模组**：把一个 `KSP-TerrainDestruction` 文件夹放进 KSP 的 `GameData` 即可使用，不依赖热重载开发框架。

- 基于原生 PQS 高度注入的解析弹坑：圆形爆炸坑、5° 等斜撞击拉长坑、坑缘引水缺口、内陆干燥判断、存档持久化。
- 真实载具撞击检测：按撞击前质量与对地速度计算动能并换算 TNT 当量，自动生成对应弹坑。
- BDArmory 桥接：自动拦截爆炸/核弹事件并转换为地形撞击。
- 小行星撞击电影录制（调试功能）：5° 掠地撞击、逐帧弹坑生长动画、低角度相机跟随、PQS 网格实时变形与最终重建。

> 本项目是开发原型/实验工程，不是成品游戏模组。弹坑采用解析高度场而不是在线连续介质求解，详见下文“物理模型与限制”。

## 演示

5° 近水平掠地撞击小行星动画（1280×720，30 fps，10 秒）：

- 视频：[docs/media/asteroid-impact-5deg.mp4](docs/media/asteroid-impact-5deg.mp4)
- 关键帧拼贴：[docs/media/asteroid-impact-5deg-contact.png](docs/media/asteroid-impact-5deg-contact.png)
- 参数记录：[docs/media/asteroid-impact-5deg-summary.txt](docs/media/asteroid-impact-5deg-summary.txt)

![小行星撞击关键帧](docs/media/asteroid-impact-5deg-contact.png)

![原生 PQS 弹坑俯视](docs/media/crater-native-topdown.png)

## 仓库结构

```text
GameData/KSP-TerrainDestruction/   可直接放入 KSP GameData 的模组目录
  Plugins/KspTerrainDestruction.dll 编译好的模组插件
  terrain.cfg                       配置（debugPort 默认 0 关闭）
  KSP_TerrainDestruction.version    版本信息
  README.txt
src/KspTerrainDestruction/         独立模组源码
  TerrainMod.cs                     KSPAddon 入口、ScenarioModule、存档桥、可选调试端口
  TerrainPayload.cs                 PQS 高度注入、弹坑事件管理、命令注册、PQS 聚焦与重建
  TerrainModel.cs                   圆形/斜撞击/缺口解析剖面与存档序列化
  VesselImpactSystem.cs             真实载具触地检测（Part.HandleCollision / Vessel.CheckKill）
  BlastDamage.cs                    建筑与载具部件爆炸伤害
  BdaBridge.cs                      BDArmory 爆炸/核弹桥接
  TerrainExplosionApi.cs            对外提交爆炸/撞击的公开接口
  CinematicSystem.cs                小行星撞击动画录制与逐帧弹坑生长
  SceneDiagnostics.cs               诊断命令
  CraterVisualSystem.cs             旧版自建海面/弹坑覆盖渲染（当前未启用，保留作参考）
  WaterSim.cs                       旧版浅水求解器（当前未启用，保留作参考）
build.ps1                          编译模组、生成分发包，可选 -Install 自动安装
tools/                             调试命令客户端与端到端地形测试脚本
physics/                           离线三维 MLS-MPM 撞击求解器（Taichi/CUDA，结果不随仓库分发）
web/crater-preview/                Three.js 实时参数化撞击预览页
docs/                              物理阶段方案与演示素材
```

## 安装（放入 GameData 即用）

### 方式 A：使用已构建的模组目录

把本仓库的 `GameData/KSP-TerrainDestruction` 整个文件夹复制到：

```text
<KSP>\GameData\KSP-TerrainDestruction\
```

- 你的 KSP 需要已有 **Harmony 2.x**（`GameData\000_Harmony\0Harmony.dll`）。
- 运行 `.\build.ps1` 生成的分发包 `dist\KSP-TerrainDestruction-1.0.0.zip` 已同时附带 `GameData\000_Harmony`；如果 KSP 里还没装 Harmony，把压缩包里的 `000_Harmony` 和 `KSP-TerrainDestruction` 一起放进 `GameData` 即可。

### 方式 B：从源码编译并自动安装

环境要求：

- Windows x64，KSP 1.12.5（`KSP_x64.exe`），已安装 Harmony（`GameData/000_Harmony/0Harmony.dll`）
- .NET SDK（工程目标框架 `net472`，通过 NuGet 引用 `Microsoft.NETFramework.ReferenceAssemblies`）
- PowerShell 5+

```powershell
Copy-Item ksp-hot-dev.local.props.example ksp-hot-dev.local.props
# 编辑 ksp-hot-dev.local.props，把 <KspDir> 改成自己的 KSP 目录
.\build.ps1 -Install
```

脚本会把插件编译到 `GameData\KSP-TerrainDestruction\Plugins\KspTerrainDestruction.dll`，再组装 `dist\GameData` 并安装到 `<KSP>\GameData\KSP-TerrainDestruction`；若 KSP 未安装 Harmony，会一并安装 `dist\GameData\000_Harmony`。

## 功能与使用

进入 KSP 飞行场景后模组自动加载并生效：

- **真实载具撞击**：任意已加载载具高速触地或高速穿透地形网格（“崩穿地形”）时，按撞击前整船质量 `m` 与对地速度 `v` 计算 `E = ½mv²`，以 `1 kt TNT = 4.184e12 J` 换算当量并生成弹坑；速度方向决定撞击仰角与方位角。
  - 普通触地：Harmony 前缀 `Part.HandleCollision(Collision)`；
  - 高速穿透：Harmony 前缀 `Vessel.CheckKill()`；
  - 当量低于 `1e-4 kt`（约 418 MJ）的碰撞只记日志，不写入地形。
- **BDArmory 爆炸/核弹**：自动拦截 `BDArmory.FX.ExplosionFx.CreateExplosion` 与 `NukeFX.CreateExplosion`，把 kg TNT / kt 当量转换为地形撞击。
- **存档持久化**：`TerrainScenario`（ScenarioModule）把撞击事件写入当前存档；读档后自动恢复弹坑并在 FLIGHT 场景重建受影响的 PQS。
- **PQS 聚焦修正**：KSP 原版 `PQSMod_CelestialBodyTransform.OnPreUpdate` 每帧会把 `PQS.target` 重置为活动载具，导致远离飞船的撞击点无法细分；本模组在聚焦覆盖期间跳过该重置，并在 `OnSphereStart` 后写回聚焦目标。

### 调试命令端口（默认关闭）

`GameData\KSP-TerrainDestruction\terrain.cfg`：

```text
debugPort = 0        # 0 = 关闭；开发/自动化测试可设为 31080
```

设为 `31080` 并重启 KSP 后，仅监听 `127.0.0.1` 的调试端口开启，可用 `tools\terrain-cmd.ps1` 发送命令：

```powershell
.\tools\terrain-cmd.ps1 terrain.status
.\tools\terrain-cmd.ps1 terrain.explodeat Kerbin -0.5 -75.5 1200 5 30
.\tools\terrain-cmd.ps1 terrain.heightat Kerbin -0.5 -75.5
.\tools\terrain-cmd.ps1 terrain.list
.\tools\terrain-cmd.ps1 terrain.restore all
```

协议为每行一条：`PING`、`STATUS`、`CMD <name> [args...]`（与 KSP-HotDev 兼容）。

常用命令：

```text
terrain.status
terrain.impact <radius> [distance] [depthRatio]
terrain.impactat <body> <lat> <lon> <radius> [depthRatio]
terrain.obliqueat <body> <lat> <lon> <radius> [depthRatio] [angleDeg] [headingDeg]
terrain.explodeat <body> <lat> <lon> <yieldKt> [angleDeg] [headingDeg]
terrain.tsar / terrain.tsarat <body> <lat> <lon>
terrain.heightat <body> <lat> <lon>
terrain.list / terrain.restore <all|last|id>
terrain.rebuild [body]
terrain.screenshot
terrain.focusat <lat> <lon> [height] / terrain.unfocus
terrain.vesselimpacts
asteroid.spawn <lat> <lon> <alt> <speedDown> [seed]
terrain.cine start [outDir] [lat] [lon] [yieldKt] / status / abort
diag.* / test.*
```

### 小行星撞击动画录制

```text
terrain.cine start [outDir] [lat] [lon] [yieldKt]
terrain.cine status
terrain.cine abort
```

- 默认在 Kerbin `lat=8.5, lon=-79.0` 生成 10 秒、30 fps、1280×720 的 PNG 帧序列和 `summary.txt`。
- 小行星沿相对水平面 5° 掠地轨迹撞击地表，走 `TriggerYieldExplosion` 的斜撞击分支（`CreateObliqueEvent` / `EvaluateOblique`）。
- 撞击后不立即整球重建，而是按挖掘曲线 `scale(t) = 1 - (1 - t/T)^2.2`（T = 1.5 s）逐帧改写撞击区域 PQS 叶节点网格顶点（重算法线/切线），实现弹坑连续生长；录制结束后执行一次完整 `PQS.RebuildSphere()` 保持网格与持久化状态一致。
- 录制期间会冻结游戏时间（`Time.timeScale=0`），小行星轨迹是物理当量驱动的脚本慢动作，不是自由轨道物理；小行星外观为程序化网格。
- 视频编码示例：

```powershell
ffmpeg -framerate 30 -i frames-asteroid/frame_%04d.png -c:v libx264 -crf 17 -pix_fmt yuv420p asteroid-impact-5deg.mp4
```

### 端到端测试

测试脚本需要 `terrain.cfg` 中 `debugPort` 已开启（例如 31080），且 KSP 正在运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\run-terrain-test.ps1
```

## 对外接口（BDArmory / 其它模组）

```csharp
using KspTerrainDestruction;

// 只提交当量（默认垂直撞击）
TerrainExplosionApi.SubmitExplosion(Vector3 worldPosition, double yieldKt, string source);

// 完整的撞击请求
TerrainExplosionApi.SubmitExplosion(new TerrainExplosionRequest
{
    WorldPosition = worldPosition,
    YieldKt = 1200.0,
    ImpactAngleDeg = 5f,   // 90 = 垂直，越小越掠射
    HeadingDeg = 30f,
    Source = "my.mod",
    WeaponName = "example",
    ApplyBlastDamage = true,
});
```

## 物理模型与实现说明

- **基础地形从不被修改**：弹坑以 `ImpactEvent` 形式叠加在 `PQS.Mod_OnVertexBuildHeight` 的 Harmony 后置补丁里，渲染网格和碰撞体使用同一份高度；恢复只需删除事件。
- **弹坑剖面**：
  - 圆形爆炸坑：碗形 + 略外移的坑缘 + 外围抛射物裙边；
  - 斜撞击坑：沿去向拉长、往返不对称，包含不对称坑缘与抛射物；
  - 坑缘缺口：可配置的切向高斯通道，用于引水；
  - 内陆干燥：通过 BFS 计算弹坑是否与海连通，不连通时钳制坑底不低于海平面，避免原版海面灌入；
  - 水体渲染完全交还原生 PQS + Scatterer，不创建自建海面/覆盖层。
- **当量与坑尺寸**：`D = 372 · (yieldKt / 104)^(1/3)`（米），深度与坑缘按比例；当量来自爆炸命令、BDA 事件或载具动能换算。
- **伤害链路**：`BlastDamage` 在 PQS 重建后重新拆除受影响建筑，并处理载具部件爆炸、推力与 8 秒兜底扫描。
- **已知限制**：
  - 完整 `PQS.RebuildSphere()` 在测试环境中约 2–3 秒主线程阻塞，正式模组应改为局部 patch 更新；
  - 解析剖面不是在线三维连续介质计算；离线 MLS-MPM 求解器在 `physics/` 中单独运行，尚未接入游戏主循环；
  - Kerbin 原生 PQS 顶点间距为数十米量级，几米级的小弹坑在视觉上不可见；
  - 多次连续 PQS 重建配合 Parallax 等修改地形的模组时，测试环境出现过崩溃，请自行评估兼容性；
  - `CraterVisualSystem.cs` 与 `WaterSim.cs` 是早期自建水面/覆盖渲染实验，当前 `_visuals=null` 未启用；
  - 与小行星撞击动画相关的 `terrain.cine` 会冻结游戏时间、移动相机并直接改写 PQS 网格，仅建议在测试存档中使用。

## 离线物理与网页预览

- `physics/`：独立三维 MLS-MPM 撞击求解器（Hencky 弹性 + Drucker-Prager 塑性、刚体-地面动量守恒耦合、形状/入射角/速度/材料参数），详见 [physics/README.md](physics/README.md)。大型计算结果（`physics/results/`）不随仓库分发。
- `web/crater-preview/`：Three.js 实时参数化撞击预览页，详见 [web/crater-preview/README.md](web/crater-preview/README.md)。`vendor/` 内为 Three.js 及其 MIT 许可代码。

## 许可证

本项目采用 **MIT Non-Commercial License（MIT-NC）**，见 [LICENSE](LICENSE)。

- 允许个人、教育、研究等**非商业用途**下的使用、复制、修改、合并、发布、分发与再许可；
- **禁止任何直接或间接的商业用途**；商业使用需事先取得版权持有人的书面许可；
- 需保留版权声明与许可声明，软件按“原样”提供、不附带任何担保。

注意：由于包含非商业限制，MIT-NC 不属于 OSI 定义的严格开源许可证；如需要商业授权请联系仓库所有者。

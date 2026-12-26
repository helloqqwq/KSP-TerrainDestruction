# 高精度离线撞击物理（阶段 1）

这个目录是地形破坏项目的物理先行阶段：在 KSP 之外运行三维连续介质冲击计算，
得到不同质量、速度、入射角、形状和地表材料下的地形响应，再为 KSP 运行时建立
降阶模型。当前阶段不接入游戏主循环。

## 已实现

`mpm_impact.py` 是一个独立的三维 MLS-MPM 求解器：

- 3D MLS-MPM，二次 B-spline，每个粒子 27 个网格节点。
- Hencky 弹性 + Drucker-Prager 塑性返回映射：
  - 黏聚力、摩擦角、剪胀角可配置。
  - 主应变空间 SVD 返回映射，含拉伸锥顶（ tensile apex ）。
  - 支持 `Circumscribed` / `MiddleCircumscribed` / `Inscribed` 三种锥匹配。
- 刚体撞击体：
  - `ellipsoid` 和 `box` 两种形状，尺寸独立于质量。
  - 由形状和质量计算真实转动惯量；支持初始姿态、初始自转。
  - 入射角、方位角、速度大小独立配置。
- 刚体-地面耦合：
  - 每个时间步收集刚体内部所有有质量的网格节点。
  - 联立刚体平动/转动和接触质量，求解 6 自由度粘性接触系统，
    使刚体和接触体的线动量、角动量守恒。
  - 该实现替代了最初的逐节点速度投影；后者在接触质量大于刚体有效质量时会
    注入能量，高速侵彻下会失稳。
- 重力、自由地表、滑移底边界和滑移侧壁；顶部开放，离开计算域的粒子会被标记
  为 inactive 并计入 lost。
- 输出：
  - `final_state.npz`：粒子位置、速度、active 状态，以及撞击前参考状态。
  - `metrics.json`：质量、动量、动能、势能、总能量、刚体状态、时间步与运行时间。
  - `analyze_result.py`：高度图、剖面图、三维地形变化图和初步弹坑指标。

## 运行环境

本机已验证：

```text
Python 3.11.9
Taichi 1.7.4, CUDA backend
GPU: NVIDIA GeForce RTX 5060 Ti 16 GB
numpy / matplotlib
```

Taichi CUDA 后端在本机实测可用。CPU 后端也可用 `--arch cpu` 运行，但只适合
小规模算例。

## 运行方法

单个算例：

```powershell
cd physics
python mpm_impact.py --config cases\hp_probe_s300.json --output results\hp_probe_s300 --arch gpu
python analyze_result.py --case-dir results\hp_probe_s300
```

参数矩阵：

```powershell
python run_matrix.py --base-config cases\hp_long_E200_60ms.json --matrix cases\matrix_hp_probe.json --out-root results\matrix_hp_probe --arch gpu --analyze
```

一个算例配置的主要字段：

```json
{
  "dx": 0.03,
  "domain_x": 3.0,
  "domain_z": 3.0,
  "ground_height": 0.9,
  "headroom": 0.5,
  "cfl": 0.1,
  "settle_time": 0.004,
  "impact_time": 0.05,
  "material": {
    "density": 1600,
    "young_modulus": 200000000,
    "poisson_ratio": 0.3,
    "friction_angle_deg": 32,
    "dilation_angle_deg": 5,
    "cohesion": 2000
  },
  "impactor": {
    "shape": "ellipsoid",
    "extents": [0.12, 0.12, 0.12],
    "mass": 10,
    "speed": 300,
    "angle_deg": 0,
    "orientation_deg": [0, 0, 0],
    "spin_rad_s": [0, 0, 0]
  }
}
```

`cfl=0.1` 是当前高速算例使用的稳定值。更高速度、更小网格或更强冲击需要继续
做时间步收敛检查。

## 当前基准算例

`cases/hp_long_E200_60ms.json`

- 地表：`rho=1600 kg/m^3`，`E=200 MPa`，`nu=0.3`，摩擦角 32°，
  剪胀角 5°，黏聚力 2 kPa。
- 撞击体：球形（椭球顶点）半径 0.12 m，质量 10 kg，速度 300 m/s，正撞。
- 网格：`dx=0.03 m`，280,000 个材料点，100×47×100 网格。
- 时间：`cfl=0.1`，18,274 个冲击步，约 60 ms 物理时间。
- 运行：RTX 5060 Ti / Taichi CUDA，约 17.1 s（约 0.94 ms/步，
  包含该进程的 Taichi JIT 编译时间）。

结果：

- 撞击后刚体速度从 300 m/s 降到约 0.06 m/s，刚体最终保持嵌在地表内。
- 地面总动能约 0.94 kJ；初始撞击动能 450 kJ。
- 280,000 个材料点全部保持 active，没有粒子离开计算域。
- 撞击前/后剖面和高度变化图：

![300 m/s 弹坑剖面](results/hp_long_E200_60ms/analysis/cross_section.png)

![300 m/s 高度变化](results/hp_long_E200_60ms/analysis/height_change_3d.png)

`analyze_result.py` 当前给出的初步数值：中心弹坑估计深度约 0.48 m，
扰动面积约 2.03 m²，坑缘估计高度约 0.22 m；这些数字仍依赖顶部高度场的
取样方式，需在最终静态地形和网格收敛完成后重新确认。

## 当前状态与验证边界

已经确认：

- Taichi CUDA 后端能执行完整的三维 MPM 冲击循环。
- 初版逐节点速度投影在 300 m/s 工况下出现能量爆炸；改成联立接触求解后，
  接触系统的线性/角动量守恒，数值实验和 300 m/s 算例均显示它本身是耗散的。
- **材料刚度稳定性限制**：在 300 m/s、同一几何和撞击体下，`E=20/50/100 MPa`
  的较软地表会在较深侵彻阶段出现数值能量失控；`E=200 MPa` 在 60 ms 内稳定。
  这不是“高精度土壤标定”，而是目前选用的有效高应变刚度。下一步需要做
  压力相关刚度/EOS 或压实模型，不能把当前 E 当成真实月壤参数。

| `E` (MPa) | 工况 | 结果 |
|---:|---|---|
| 20 | 300 m/s，长时算例 | 约 18–27 ms 后能量增长到不可接受水平 |
| 50 | 300 m/s，20 ms 算例 | 20 ms 前能量失控 |
| 100 | 300 m/s，20 ms 算例 | 20 ms 前能量失控 |
| 200 | 300 m/s，60 ms 算例 | 刚体停止，能量持续下降，粒子无丢失 |

单位测试还验证了接触求解器本身：对随机接触质量集合，求解后接触系统总能
下降，线动量和角动量误差处于浮点舍入量级。
- 代码已包含质量、动量、动能、势能、总能量输出，用于后续守恒审计。
- 已验证初始地表保持平整的生成方式；撞击前表面高度可直接作为弹坑深度基准。
- 质量在 60 ms 基准算例中保持守恒（无粒子丢失）；总能量从约 507 kJ 降到
  约 58.5 kJ，差异主要是塑性耗散及边界耗散。

尚未完成：

- 网格收敛（halving study）和严格的能量/动量收支报告。
- 边界反力累计；当前侧壁、底边界和开口顶部会引入外部动量/能量交换。
- 物理标定：当前材料参数是岩土量级示例，不是月壤/沙土实测标定。
- 接触摩擦：当前刚体接触是粘着接触，没有独立的库仑摩擦系数。
- 粒子体积演化与独立塑性历史；当前主模型用弹性 F 返回映射，`p_vol` 固定。
- 更长时长的坑缘塌陷、抛射物回落和最终静态地形；现阶段以瞬态撞击结果为主。
- 与 KSP 运行时/降阶模型/局部高分辨率地形 patch 的对接。

## 为什么这一步仍然不在 KSP 里算

完整三维 MPM 在离线 GPU 上每次运行仍需大量计算；KSP 主线程不能直接承担。
工程流程仍然是：

```text
高精度离线算例 → 参数数据库 → 降阶模型 → KSP 运行时快速弹坑生成
```

本目录的算例是数据库和降阶模型的真值来源，不是运行时求解器。

## 参考方法

实现依据公开方法自行编写，没有引入 GeoTaichi 源文件：

- MPM / MLS-MPM 与 APIC 的标准公式。
- Hencky 弹性、Drucker-Prager 屈服面与主应变空间返回映射。
- 刚体-颗粒系统采用粘着接触的动量/角动量守恒耦合。

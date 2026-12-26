KSP-TerrainDestruction
======================

KSP 1.12.x 地形碰撞/破坏模组原型：
- 真实载具撞击按动能产生弹坑
- BDArmory 爆炸/核弹自动转换为地形破坏
- 基于原生 PQS 的解析弹坑与存档持久化

安装：
1. 将 KSP-TerrainDestruction 文件夹放入 Kerbal Space Program/GameData/
2. 需要 Harmony 2.x；分发包已附带 GameData/000_Harmony（如已安装可跳过）

开发调试（可选）：
将 GameData/KSP-TerrainDestruction/terrain.cfg 中 debugPort 设为 31080 后重启 KSP，
可使用仓库 tools/terrain-cmd.ps1 发送诊断/测试命令。正常游戏保持 0 即可。

源码与说明：https://github.com/helloqqwq/KSP-TerrainDestruction
许可证：MIT-NC（非商业使用）

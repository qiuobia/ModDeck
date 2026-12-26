# 无阻力太空 / Zero Ship Drag

- **Mod ID**: `moddeck.no_ship_drag`
- **版本**: `1.0.0`
- **作者**: 阡陌
- **适配游戏版本**: Cosmoteer `0.30.5a`
- **模组类型**: **100% 纯原版 `.rules` 数据模组（无 DLL，无需 ModLoader）**

## 功能说明

本模组将原有的「完全无阻力（纯牛顿惯性）」与「纯线性阻力（解除 75 m/s 三次方软上限）」整合为**单个纯 `.rules` 模组**：

- **纯原版运行（无 ModDeck / 无 ModLoader）**：直接默认生效为**无阻力太空**——将所有人类（`Terran`）舰船的 `LinearDrag` 与 `AngularDrag` 归零，同时保留小行星（`Asteroid` / `Megaroid`）原版阻力。
- **配合 ModDeck 1.2.0+ 运行（仍无 DLL）**：可在 ModDeck 右栏「模组配置」中直接调节全部 5 项参数，保存重启后由 ModDeck 声明式规则引擎在预加载阶段自动生效：
  1. **线性阻力模式**：完全无阻力（纯牛顿惯性，默认） / 纯线性阻力（解除 75 m/s 三次方软上限） / 原版阻力
  2. **线性阻力系数**：`5%–100%`（步长 `5%`，默认 `40%`，仅在「纯线性阻力」模式下生效；`40%` 与原版低速阻尼完全一致，越低极速越高）
  3. **旋转阻力**：无旋转阻力（默认） / 原版旋转阻力（`40%`）
  4. **硬速度上限**：`0–500 m/s`（步长 `25 m/s`，默认 `0` = 无限制 `Infinity`）
  5. **小行星也取消阻力**：默认关闭；开启后同步取消 `Asteroid` 与 `Megaroid` 的线性与旋转阻力

## 安装方式

- **ModDeck 1.2.0+ 导入（推荐）**：在 ModDeck 中点击「导入本地模组」，直接选择 `NoShipDrag.zip`。ModDeck 1.2.0 会自动解包单层包装目录并安装到 `Mods/NoShipDrag/`。
- **原版手动安装**：将 `NoShipDrag.zip` 直接解压到 `%USERPROFILE%\Saved Games\Cosmoteer\<你的SteamID>\Mods\` 目录即可（解压后应为 `Mods/NoShipDrag/mod.rules`）。

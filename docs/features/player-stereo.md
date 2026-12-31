# 播放器 · 立体投影、防斗鸡眼与平躺模式

覆盖全格式 2D / VR 球幕几何投影、3D 左右/上下分屏、自动格式识别、2D NCC 实时自动防斗鸡眼与 88° 平躺吸天花板观影。

## 子功能
- `projection-geometries`：支持 2D 曲面巨幕（`Flat2D`）、180° 半球（`Hemisphere180`）、360° 全景球（`Sphere360`）、180° 等距鱼眼（`Fisheye180`，支持 MKX200 / RF52 / VRCA220 视场角）与 YouTube 等角立方体（`Eac360`）。
- `stereo-modes`：支持单目（`Mono`）、左右分屏（`SideBySide`）、上下分屏（`TopBottom`）、左右眼互换与防晕单眼减压模式。
- `auto-format-detection`：综合 MP4 容器球面元数据（Spherical V2 `st3d`/`sv3d`/`cbmp`/`mshp` 与 V1 XMP）和文件名规则（`_180_SBS`、`_360_OU`、`_MKX200` 等）自动匹配投影与分屏。
- `ncc-autofocus`：2D 归一化互相关（NCC）实时估计左右眼水平/垂直视差，自动校正汇聚角消除“斗鸡眼”酸胀。
- `reclined-ceiling-mode`：一键开启 88° 平躺吸天花板模式（`vr-home` 与 `vr-player` 全局互通），配合球幕俯仰/偏航/远近微调。

## 用户怎么用
- **投影与立体快捷键（`vr-player`）**：
  - 投影几何：`1` = 2D 巨幕，`2` = VR180，`3` = 360° 全景，`4` = 180° 鱼眼，`9` = EAC 360°；
  - 立体分屏：`5` = 单目，`6` = 左右 SBS，`7` = 上下 TB，`8` = 防晕单眼模式，`0` = 左右眼互换；
  - 视差与对焦：`F6` 开关自动防斗鸡眼，`=` / `-` 手动微调立体汇聚角，`Backspace` 一键重置全部立体舒适度参数；
  - 球幕姿态与远近：`I` / `K` 俯仰微调，`J` / `L` 偏航微调，`PgUp` / `PgDn` 画面缩放，`T` 光学标定测试图；
  - 平躺模式：按 `U`（或鼠标中键长按在平躺态下对齐天花板 / 点击一级快捷浮岛「躺看模式」）。
- **UI 与语音**：播控栏设置 →「3D 与立体」面板点选；或语音说「切成 VR180」「换成左右 3D」「画面有点重影 / 开启自动防斗鸡眼」「开启平躺模式」「单眼模式」。

## 怎么验证
### AI 可验（不需要戴头显）
- 在 `vr-player` 依次发送按键 `2`、`3`、`4`、`9`、`1` 与 `6`、`7`、`5` → 读取 `hvr_app_state.json`（或控制中心快照）确认 `ProjectionModeIndex` 在 `0..4`、`StereoModeIndex` 在 `0..2` 准确切换，镜像窗口截图可见对应投影几何变化。
- 按 `U` → `hvr_optics_profile.json` 与状态中 `ReclinedMode` 翻转。
### 需要戴头显验证
- VR180 / 鱼眼实拍片源开启 NCC 自动防斗鸡眼后，近景人物与远景背景是否合像轻松、无左右眼高低错位或反立体（左右眼反了按 `0` 验证立刻纠正）。
- 真人平躺在床上按 `U` 并长按中键重居中后，巨幕/球幕中心是否稳稳悬停在正上方天花板舒适视角、转头 ATW 方向是否仍正确。
### 前置条件
- 验证立体合像与防斗鸡眼需使用真实的 VR180 SBS 或 3D SBS 片源，并佩戴 CV10 头显。

## 坑点
- 刚切换投影/分屏模式或大幅跳转画面后的约 1 秒内，NCC 自动防斗鸡眼正在采集纹理重新收敛视差，短暂微移属正常收敛过程；纯黑场或无纹理画面不会强行偏移汇聚角。

相关代码：`apps/vr-player/Assets/_App/Scripts/Projection/VrVideoProjectionRig.cs`、`VrStereoAutofocusEngine.cs`、`Playback/VrVideoFormatDetector.cs`、`Playback/Mp4VrMetadataParser.cs`

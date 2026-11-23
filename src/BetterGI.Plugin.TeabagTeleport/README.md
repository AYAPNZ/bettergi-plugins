# 茶包传送（teabag_teleport）

把茶包版（`better-genshin-impact-oldteabag-version`）的**快速拖动传送引擎 FastDrag** 抽离为 BGI 可插拔能力。
通过 `[PluggableImpl("fast_drag", "茶包快速传送")]` 注册，替换内置传送的「地图打开 → 区域切换 → 大地图拖动 → 缩放 → 传送确认」全部页面状态控制流程。

- 插件标识：`teabag_teleport`　实现标识：`teabag_teleport.fast_drag`
- 宿主 SDK：`0.67.0`（manifest_version = 1）
- 源分支：`pr-teleport-dual-engine-merge13`

## 安装

把 `teabag_teleport` 目录整体放入 `<BetterGI 安装目录>/Plugins/`，或用 `teabag_teleport-1.0.0.zip` 在插件页安装。启用后在插件页「功能选择 → 传送」里选择「茶包快速传送」。

## 配置来源与设置界面

- **主程序基础参数**：仅沿用 `MapZoomEnabled`、`MapScaleFactor`、`MaxIterations`、`PrecisionThreshold`、`ZoomStartY/ZoomEndY`、七天神像恢复与 `HpRestoreDuration` 等其余配置；**主程序「设置 → 传送 → 传送操作间隔倍率」对本插件不生效**（仅内置传送与实验传送使用，避免与插件内延时重复乘算冲突）。
- **茶包插件设置页**：点击插件卡片上的「设置」按钮可调节以下 7 项参数（修改立即持久化并在下一次传送生效）：
  - `MapZoomOutDistance`（地图缩小最小距离，默认 `1000` 像素）
  - `MapZoomInDistance`（地图放大最大距离，默认 `600` 像素）
  - `MaxZoomLevel`（最大缩放等级，默认 `5.0`）
  - `MinZoomLevel`（最小缩放等级，默认 `2.0`）
  - `StepIntervalMilliseconds`（鼠标移动的时间间隔，默认 `10` ms）
  - `TeleportOperationDelayMilliseconds`（传送操作延时，默认 `50` ms）
  - `MapZoomDistanceForce`（传送整体识别延时，默认 `0`，即动态跑道无额外倍率）

## 核心行为与修复说明

1. **区块限定先验匹配已恢复**：`TpMapRegionMatch` 基于宿主公开的 `BigMapTeyvat256Layer`、`KeyPointFeatureBlockHelper` 与 `SceneBaseMap.SiftMatcher` 完整还原提瓦特三层先验（导航小地图先验 → 上次目标坐标先验 → 拖动滑动窗口先验）的区块限定匹配，减少全图盲搜耗时与沙漠等自相似区误识别。
2. **非提瓦特与导航先验已打通**：改用坐标差分推算图像坐标缩放比（解决宿主 `MapImageBlockWidth` 未赋值恒为 `0` 的问题），并通过监听 `WeakReferenceMessenger` 的 `SendCurrentPosition` 消息及传送落点更新静态先验缓存。
3. **直接按 F 键触发传送**：点击目标传送点锚点并等待传送按钮/列表就绪后，统一通过前台键盘 `F` 键确认传送（替代鼠标点击传送按钮）。
4. **运行环境输入与分辨率适配**：键盘/鼠标操作统一经 `_runtime.Input` / `_runtime` 转发；自持素材按 `width < 1920` 只缩不放加载，避免高分辨率异常放大。
5. **自持素材精简**：随包仅携带 36 张实际使用的 PNG（5 张 FastDrag/弹窗按钮模板 + 31 张 `switch/` 区域切换模板）；`MapChooseIcon*`、`MapScaleButton`、`MapCloseButton`、`TeleportButton` 复用宿主 `QuickTeleportAssets` / `RecognitionAssets`。

## 已知行为差异（宿主能力边界）

1. **传送冻结 CD 补偿为静默空实现**：宿主已移除 `RunnerContext.CompensateFrozenCd` 与 `Avatar.ShiftCdBy`，插件无公开途径直接后推队伍技能 CD 时间戳，保留补偿调用时序且不输出冗余日志。
2. **复苏弹窗关键字识别**：宿主 `Bv.IsInRevivePrompt` 为 `internal`，插件在 `TeabagVision.IsInRevivePrompt` 中比对简中「复苏」与繁中「復甦」；其他语言环境将回退为 `false`。

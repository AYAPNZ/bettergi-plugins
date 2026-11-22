# 基米传送（`gemini_teleport`）

面向极致速度与 100% 稳定性优化的 BetterGI 大地图传送插件（`ITpTask` 插件实现：`gemini_teleport.gemini`）。

## 核心架构与特性

1. **四级定位管线**
   - **L0 导航先验缓存**：订阅宿主 `NavigationInstance` 广播的 `SendCurrentPosition`（仅作小地图局部匹配加速与 L2 宽半径先验，绝不盲信为当前位置）。
   - **L1 小地图并行定位**：按 `M` 打开大地图前截一帧小地图副本（带黑屏/渐入空白雾帧方差门控与落地半径门控），在后台与开图动画并发匹配，掩盖定位耗时；位于世界边缘时自动触发 1 次 L2 局部校验。
   - **L2 局部区块 SIFT**：提瓦特 256 尺度区块限定中心匹配 + `GetBigMapRectInRange` 局部视野矩形匹配，末段拖动刹车期间同步兼得视野矩形，直接跳过重复 `TryGetBigMapRectQuick` 与 `FinalRectVerify`。
   - **L3 全图 / 缩放 / 切区兜底**：仅在无可用先验或异常时介入（全图 Knn 上限 1 次，渊下宫/旧日之海低亮度单独宽容并支持拉远自救）。

2. **耗时代价最短路径规划（`TeleportPathPlanner`）**
   - 枚举「原地直点 / 单缩放直点 / 保持缩放直拖 / 先缩再拖（含单次不回放）/ 8 大区跳板」5 类候选方案，按实机基准测试标定的操作代价（含二次选点权衡）挑选总耗时严格最小的路线。

3. **实机极限机制标定执行优化**
   - **前景极速点击（`FastInputHelper`）**：绕过宿主 `DesktopRegionClick` 的 ~115 ms 隐藏睡眠，直接发送 20 ms 前景鼠标点击。
   - **仿射死区拖动阻尼模型**：按 `actualPx = slope * (intentPx - deadzone)` 分图/分缩放档精确补偿并 EMA 自校准 `slope`；12 点宽网格 + 平坦海面方差保护，避免纯海洋误判未拖动。
   - **亮度骤变即时确认 + 跨层宽限 + 标记弹层防误读 + 边缘原位回中自救**：按 `F` 后依据画面中心亮度变化（~55 ms）即时确认进图，杜绝 163 次无效重按；水下/地下跨层切换自动宽限 1150 ms；识别到「添加标记」白底关闭按钮时拦截伪二次选点并在边缘失手后原位重拖居中再点。
   - **两阶段低 CPU 落地等待**：触发传送后先静默等待 `1200 ms`（零截图消耗），再按默认 `200 ms` 间隔轻量轮询主界面。

4. **内置 Debug 性能探测模式（Probe Mode）**
   - 在插件设置页开启「Debug 性能探测模式」后，每次传送都会将各阶段精确毫秒数、候选路线代价、缩放误差、拖动阻尼样本记录到：
     `User/PluginData/gemini_teleport/probe_metrics.jsonl`
   - 并在日志输出一行 `[GeminiProbe]` 汇总；关闭后零额外磁盘写入开销。

## 配置与数据文件

- 插件设置：`User/PluginData/gemini_teleport/settings.json`
- 探测日志：`User/PluginData/gemini_teleport/probe_metrics.jsonl`
- 可选用户白名单：`User/PluginData/gemini_teleport/special_adjacent_tp_points.json`

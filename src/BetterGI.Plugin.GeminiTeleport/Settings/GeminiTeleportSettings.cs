using System;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 基米传送插件设置，保存在插件数据目录的 <c>settings.json</c>。
/// </summary>
public sealed class GeminiTeleportSettings
{
    public const int CurrentCostModelVersion = 4;

    public const double DefaultMaxZoomLevel = 6.0d;
    public const double DefaultMinZoomLevel = 1.0d;
    public const int DefaultStepIntervalMilliseconds = 5;
    public const int DefaultTeleportOperationDelayMilliseconds = 25;
    public const double DefaultMapZoomDistanceForce = 0d;
    public const bool DefaultEnableWheelZoom = true;
    public const double DefaultWheelZoomMaxDelta = 1.1d;
    public const bool DefaultAllowDragOutsideWindow = true;
    public const int DefaultCompletionPollIntervalMilliseconds = 200;
    public const bool DefaultDebugProbeMode = true;

    public const double DefaultCostSwitchAreaMs = 560d;
    public const double DefaultCostZoomSliderBaseMs = 135d;
    public const double DefaultCostZoomWheelBaseMs = 80d;
    public const double DefaultCostDragFixedMs = 215d;
    public const double DefaultCostDragMsPer100Px = 10d;
    public const double DefaultCostLocalLocateMs = 55d;
    public const double DefaultCostSecondarySelectMs = 260d;

    /// <summary>最大缩放等级（1.0~6.0，数值越大地图缩得越小）。</summary>
    public double MaxZoomLevel { get; set; } = DefaultMaxZoomLevel;

    /// <summary>最小缩放等级（1.0~6.0，相邻传送点附近的最放大下限）。</summary>
    public double MinZoomLevel { get; set; } = DefaultMinZoomLevel;

    /// <summary>鼠标移动时间间隔（1~100 ms，拖图分步间隔）。</summary>
    public int StepIntervalMilliseconds { get; set; } = DefaultStepIntervalMilliseconds;

    /// <summary>传送操作延时（10~200 ms，滑块拖动、按住/松开等单步基准延时）。</summary>
    public int TeleportOperationDelayMilliseconds { get; set; } = DefaultTeleportOperationDelayMilliseconds;

    /// <summary>传送整体识别延时（0~5，0 无额外延时，&gt;0 附加 1 + 0.2×v 倍率）。</summary>
    public double MapZoomDistanceForce { get; set; } = DefaultMapZoomDistanceForce;

    /// <summary>小幅度缩放优先使用鼠标滚轮。</summary>
    public bool EnableWheelZoom { get; set; } = DefaultEnableWheelZoom;

    /// <summary>滚轮缩放最大差值（0.1~2.5，|Δz| ≤ 该阈值时优先滚轮，否则走滑块）。</summary>
    public double WheelZoomMaxDelta { get; set; } = DefaultWheelZoomMaxDelta;

    /// <summary>允许拖动地图时鼠标超出游戏窗口（最高到当前显示器安全边界，窗口模式下可拉长单步跑道）。</summary>
    public bool AllowDragOutsideWindow { get; set; } = DefaultAllowDragOutsideWindow;

    /// <summary>传送落地检测轮询间隔（100~1500 ms，默认 200 ms；触发传送前 1200 ms 静默零截图）。</summary>
    public int CompletionPollIntervalMilliseconds { get; set; } = DefaultCompletionPollIntervalMilliseconds;

    /// <summary>Debug 性能探测模式开关：记录每步耗时、路径对比与阻尼样本到 probe_metrics.jsonl。</summary>
    public bool DebugProbeMode { get; set; } = DefaultDebugProbeMode;

    /// <summary>代价权重版本号：用于在版本升级时迁移旧默认代价权重至实测校准值。</summary>
    public int CostModelVersion { get; set; }

    // ===== 代价模型权重（毫秒，支持实机回归后在 settings.json 持久化微调） =====

    public double CostSwitchAreaMs { get; set; } = DefaultCostSwitchAreaMs;
    public double CostZoomSliderBaseMs { get; set; } = DefaultCostZoomSliderBaseMs;
    public double CostZoomWheelBaseMs { get; set; } = DefaultCostZoomWheelBaseMs;
    public double CostDragFixedMs { get; set; } = DefaultCostDragFixedMs;
    public double CostDragMsPer100Px { get; set; } = DefaultCostDragMsPer100Px;
    public double CostLocalLocateMs { get; set; } = DefaultCostLocalLocateMs;
    public double CostSecondarySelectMs { get; set; } = DefaultCostSecondarySelectMs;

    /// <summary>返回经范围钳位及代际权重迁移后的安全副本。</summary>
    public GeminiTeleportSettings Normalize()
    {
        double minZoom = ClampFinite(MinZoomLevel, 1.0d, 6.0d, DefaultMinZoomLevel);
        double maxZoom = Math.Max(minZoom, ClampFinite(MaxZoomLevel, 1.0d, 6.0d, DefaultMaxZoomLevel));
        bool needMigrate = CostModelVersion < CurrentCostModelVersion;

        return new GeminiTeleportSettings
        {
            MinZoomLevel = minZoom,
            MaxZoomLevel = maxZoom,
            StepIntervalMilliseconds = Math.Clamp(StepIntervalMilliseconds, 1, 100),
            TeleportOperationDelayMilliseconds = Math.Clamp(TeleportOperationDelayMilliseconds, 10, 200),
            MapZoomDistanceForce = ClampFinite(MapZoomDistanceForce, 0d, 5d, DefaultMapZoomDistanceForce),
            EnableWheelZoom = EnableWheelZoom,
            WheelZoomMaxDelta = ClampFinite(WheelZoomMaxDelta, 0.1d, 2.5d, DefaultWheelZoomMaxDelta),
            AllowDragOutsideWindow = AllowDragOutsideWindow,
            CompletionPollIntervalMilliseconds = Math.Clamp(CompletionPollIntervalMilliseconds, 100, 1500),
            DebugProbeMode = DebugProbeMode,
            CostModelVersion = CurrentCostModelVersion,
            CostSwitchAreaMs = needMigrate
                ? MigrateLegacyDefaults(CostSwitchAreaMs, [615d, 580d], DefaultCostSwitchAreaMs, 50d, 5000d, DefaultCostSwitchAreaMs)
                : ClampFinite(CostSwitchAreaMs, 50d, 5000d, DefaultCostSwitchAreaMs),
            CostZoomSliderBaseMs = needMigrate
                ? MigrateLegacyDefaults(CostZoomSliderBaseMs, [260d, 240d], DefaultCostZoomSliderBaseMs, 30d, 3000d, DefaultCostZoomSliderBaseMs)
                : ClampFinite(CostZoomSliderBaseMs, 30d, 3000d, DefaultCostZoomSliderBaseMs),
            CostZoomWheelBaseMs = needMigrate
                ? MigrateLegacyDefaults(CostZoomWheelBaseMs, [100d, 108d], DefaultCostZoomWheelBaseMs, 20d, 2000d, DefaultCostZoomWheelBaseMs)
                : ClampFinite(CostZoomWheelBaseMs, 20d, 2000d, DefaultCostZoomWheelBaseMs),
            CostDragFixedMs = needMigrate
                ? MigrateLegacyDefaults(CostDragFixedMs, [190d, 315d], DefaultCostDragFixedMs, 20d, 3000d, DefaultCostDragFixedMs)
                : ClampFinite(CostDragFixedMs, 20d, 3000d, DefaultCostDragFixedMs),
            CostDragMsPer100Px = needMigrate
                ? MigrateLegacyDefaults(CostDragMsPer100Px, [14d, 12d], DefaultCostDragMsPer100Px, 1d, 500d, DefaultCostDragMsPer100Px)
                : ClampFinite(CostDragMsPer100Px, 1d, 500d, DefaultCostDragMsPer100Px),
            CostLocalLocateMs = needMigrate
                ? MigrateLegacyDefaults(CostLocalLocateMs, [55d, 60d], DefaultCostLocalLocateMs, 5d, 1000d, DefaultCostLocalLocateMs)
                : ClampFinite(CostLocalLocateMs, 5d, 1000d, DefaultCostLocalLocateMs),
            CostSecondarySelectMs = CostSecondarySelectMs <= 0
                ? DefaultCostSecondarySelectMs
                : needMigrate
                    ? MigrateLegacyDefaults(CostSecondarySelectMs, [330d, 230d], DefaultCostSecondarySelectMs, 50d, 3000d, DefaultCostSecondarySelectMs)
                    : ClampFinite(CostSecondarySelectMs, 50d, 3000d, DefaultCostSecondarySelectMs),
        };
    }

    private static double MigrateLegacyDefaults(
        double value,
        ReadOnlySpan<double> legacyDefaults,
        double newDefault,
        double min,
        double max,
        double fallback)
    {
        double normalized = ClampFinite(value, min, max, fallback);
        foreach (double legacy in legacyDefaults)
        {
            if (Math.Abs(normalized - legacy) < 1e-3)
            {
                return newDefault;
            }
        }

        return normalized;
    }

    private static double ClampFinite(double value, double min, double max, double fallback)
        => double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

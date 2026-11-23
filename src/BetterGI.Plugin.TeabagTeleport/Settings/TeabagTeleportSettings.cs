namespace BetterGI.Plugin.TeabagTeleport;

/// <summary>
/// 茶包快速拖动传送的插件设置，保存在插件数据目录的 <c>settings.json</c>。
///
/// 其余参数（如 <c>MapZoomEnabled</c>、<c>MapScaleFactor</c>、<c>MaxIterations</c>、
/// <c>PrecisionThreshold</c>、<c>ZoomStartY/ZoomEndY</c>、<c>ShouldMove</c>、七天神像相关、
/// <c>HpRestoreDuration</c> 等）仍沿用主程序 <c>AllConfig.TpConfig</c>；
/// 主程序“传送操作间隔倍率”（<c>TpConfig.TeleportOperationDelayMilliseconds</c>）对本插件不生效，
/// 延时、缩放距离及上下限统一由本插件设置管理。
/// </summary>
public sealed class TeabagTeleportSettings
{
    /// <summary>默认地图缩小最小距离（像素）。</summary>
    public const int DefaultMapZoomOutDistance = 1000;

    /// <summary>默认地图放大最大距离（像素），与茶包快速拖动原版阈值一致。</summary>
    public const int DefaultMapZoomInDistance = 600;

    /// <summary>默认最大缩放等级。</summary>
    public const double DefaultMaxZoomLevel = 5.0d;

    /// <summary>默认最小缩放等级。</summary>
    public const double DefaultMinZoomLevel = 2.0d;

    /// <summary>默认鼠标移动的时间间隔（毫秒）。</summary>
    public const int DefaultStepIntervalMilliseconds = 10;

    /// <summary>默认传送操作延时（毫秒）。</summary>
    public const int DefaultTeleportOperationDelayMilliseconds = 50;

    /// <summary>默认传送整体识别延时控制值：0 表示动态跑道模式（无额外延时）。</summary>
    public const double DefaultMapZoomDistanceForce = 0d;

    /// <summary>
    /// 地图缩小最小距离（像素，范围 600~5000）。当鼠标拖动预期像素距离大于此值时先缩小地图。
    /// </summary>
    public int MapZoomOutDistance { get; set; } = DefaultMapZoomOutDistance;

    /// <summary>
    /// 地图放大最大距离（像素，范围 200~600）。当鼠标拖动预期像素距离小于此值时按需放大地图。
    /// </summary>
    public int MapZoomInDistance { get; set; } = DefaultMapZoomInDistance;

    /// <summary>
    /// 最大缩放等级（范围 1.0~6.0，数值越大地图缩得越小）。
    /// </summary>
    public double MaxZoomLevel { get; set; } = DefaultMaxZoomLevel;

    /// <summary>
    /// 最小缩放等级：目标传送点附近用于“拉开相邻传送点”的最放大下限（范围 1.0~6.0）。
    /// </summary>
    public double MinZoomLevel { get; set; } = DefaultMinZoomLevel;

    /// <summary>
    /// 鼠标移动的时间间隔（毫秒，范围 1~100）。控制拖图分步每步之间的等待间隔。
    /// </summary>
    public int StepIntervalMilliseconds { get; set; } = DefaultStepIntervalMilliseconds;

    /// <summary>
    /// 传送操作延时（毫秒，范围 10~200）。控制缩放滑块拖动、按住/松开、切区弹层与按 F 确认等单步等待基准时长。
    /// </summary>
    public int TeleportOperationDelayMilliseconds { get; set; } = DefaultTeleportOperationDelayMilliseconds;

    /// <summary>
    /// 传送整体识别延时控制值：&gt; 0 时额外延时系数 = 1.0 + MapZoomDistanceForce * 0.2；
    /// == 0 时走动态跑道模式（无额外延时）。范围 0~5。
    /// </summary>
    public double MapZoomDistanceForce { get; set; } = DefaultMapZoomDistanceForce;
}

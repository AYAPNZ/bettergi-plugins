using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Helpers.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 基米快速传送主任务协调器（完整实现 <see cref="ITpTask"/>）：
/// 1. 定位管线：L1 并行小地图定位 → L2 导航、地区与目标先验的局部 SIFT → L3 全图兜底；
/// 2. 耗时代价最短路径规划：基于实机极限机制标定权重在原地直点 / 仅缩放 / 直拖 / 单缩放拖动 / 8 大区跳板 / 二次选点中选期望耗时最小路径；
/// 3. 路径规划与执行器共享独立的操作和识别延时档位，落地检测采用两阶段等待。
/// </summary>
public sealed class GeminiTpTask : ITpTask
{
    private const double DisplayTpPointZoomLevel = 4.4;
    private const double MoonCanonDisplayTpPointZoomLevel = 3.6;
    private const double AlwaysVisibleTpPointZoomLevel = 6.0;
    private const string BigMapUiMissingMessage = "当前不在地图界面";

    private static readonly object SpecialListLock = new();
    private static readonly ConcurrentDictionary<string, Point2f> LearnedSwitchCenters = new(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, double[]> CalibratedTeyvatCountryPositions =
        new Dictionary<string, double[]>(StringComparer.Ordinal)
        {
            ["蒙德"] = [-876.53, 2277.53],
            ["璃月"] = [270.11, -665.78],
            ["稻妻"] = [-4400.35, -3050.01],
            ["须弥"] = [2876.45, -374.13],
            ["枫丹"] = [4514.59, 3630.81],
            ["纳塔"] = [8973.89, -1879.04],
            ["挪德卡莱"] = [9451.96, 1661.70],
            ["至冬"] = [6754.45, 9480.74],
        };
    private static readonly IReadOnlyDictionary<string, Point2f> IndependentMapSwitchCenters =
        new Dictionary<string, Point2f>(StringComparer.Ordinal)
        {
            [MapTypes.Enkanomiya.ToString()] = new Point2f(291.59f, 278.25f),
            [MapTypes.AncientSacredMountain.ToString()] = new Point2f(-151.04f, 309.03f),
            [MapTypes.SeaOfBygoneEras.ToString()] = new Point2f(4525.29f, 1548.03f),
            [MapTypes.TempleOfSpace.ToString()] = new Point2f(422.99f, -54.62f),
            [MapTypes.TheChasm.ToString()] = new Point2f(900.43f, 1018.18f),
            [MapTypes.MoonCanon.ToString()] = new Point2f(-2574.78f, -1565.36f),
        };
    private static IReadOnlyList<SpecialAdjacentTpPoint>? _userSpecialListCache;
    private static bool _userSpecialListLoaded;

    private readonly GameRuntime _runtime;
    private readonly AllConfig _config;
    private readonly TpConfig _tpConfig;
    private readonly GeminiTeleportSettings _settings;
    private readonly ILogger _logger;
    private readonly string _pluginDirectory;
    private readonly string _pluginDataDirectory;
    private readonly CancellationToken _ct;

    private readonly Rect _captureRect;
    private readonly double _zoomOutMax1080PRatio;
    private readonly double _effectiveMapScaleFactor;
    private readonly string _mapMatchingMethod;
    private readonly GeminiDelayProfile _delays;
    private readonly CultureInfo _cultureInfo;
    private readonly IStringLocalizer _stringLocalizer;

    private readonly GeminiTeleportAssets _assets;
    private readonly SwitchAreaRegionAssets _switchAreaAssets;
    private readonly BlessingOfTheWelkinMoonTask _welkinTask;
    private readonly MapZoomExecutor _zoomExecutor;
    private readonly MapDragExecutor _dragExecutor;
    private readonly AreaSwitchExecutor _areaSwitchExecutor;
    private readonly TeleportConfirmExecutor _confirmExecutor;

    private MiniMapLocateResult? _preOpenMiniMapResult;
    private string? _preOpenMiniMapMapName;
    private long _preOpenMiniMapTick;

    public GeminiTpTask(
        GameRuntime runtime,
        AllConfig config,
        CancellationToken ct,
        GeminiTeleportSettings settings,
        ILogger logger,
        string pluginDirectory,
        string pluginDataDirectory)
    {
        _runtime = runtime;
        NavigationPositionCache.InvalidateIfRuntimeChanged(_runtime);
        _config = config;
        _tpConfig = config.TpConfig;
        _settings = settings.Normalize();
        _delays = _settings.CreateDelayProfile();
        _logger = logger;
        _pluginDirectory = pluginDirectory;
        _pluginDataDirectory = pluginDataDirectory;
        _ct = ct;

        _captureRect = runtime.SystemInfo.ScaleMax1080PCaptureRect;
        _zoomOutMax1080PRatio = runtime.SystemInfo.ZoomOutMax1080PRatio;
        _effectiveMapScaleFactor = TeleportClickSafeZone.ResolveCalibratedMapScaleFactor(_tpConfig.MapScaleFactor);
        _mapMatchingMethod = config.PathingConditionConfig.MapMatchingMethod;

        var param = new TpTaskParam();
        _cultureInfo = param.GameCultureInfo;
        _stringLocalizer = param.StringLocalizer;

        _assets = GeminiTeleportAssets.Get(_pluginDirectory, _captureRect.Width, _captureRect.Height);
        _switchAreaAssets = SwitchAreaRegionAssets.Get(_pluginDirectory, _captureRect.Width, _captureRect.Height);
        _welkinTask = new BlessingOfTheWelkinMoonTask(_runtime);

        _zoomExecutor = new MapZoomExecutor(_runtime, _tpConfig, _settings, _delays, _logger, _ct);
        _dragExecutor = new MapDragExecutor(_runtime, _effectiveMapScaleFactor, _settings, _delays, _assets, _mapMatchingMethod, _logger, _ct);
        _areaSwitchExecutor = new AreaSwitchExecutor(_runtime, _delays, _assets, _switchAreaAssets, _cultureInfo, _stringLocalizer, _logger, _ct);
        _confirmExecutor = new TeleportConfirmExecutor(_runtime, _config, _delays, _assets, _welkinTask, _logger, _ct);

        _runtime.Input.Foreground.Mouse.LeftButtonUp();
    }

    #region ITpTask 公开方法

    public async Task TpToStatueOfTheSeven()
    {
        await CheckInBigMapUi();

        double currentZoomLevel;
        using (var ra = _runtime.CaptureToRectArea())
        {
            currentZoomLevel = GetBigMapZoomLevel(ra);
        }

        if (currentZoomLevel > DisplayTpPointZoomLevel)
        {
            await AdjustMapZoomLevel(currentZoomLevel, DisplayTpPointZoomLevel);
        }
        else if (currentZoomLevel < 3.0)
        {
            await AdjustMapZoomLevel(currentZoomLevel, 3.0);
        }

        string? country = _tpConfig.ReviveStatueOfTheSevenCountry;
        string? area = _tpConfig.ReviveStatueOfTheSevenArea;
        double x = _tpConfig.ReviveStatueOfTheSevenPointX;
        double y = _tpConfig.ReviveStatueOfTheSevenPointY;
        GiTpPosition revivePoint = _tpConfig.ReviveStatueOfTheSeven ?? GetNearestGoddess(x, y);

        if (_tpConfig.IsReviveInNearestStatueOfTheSeven)
        {
            var center = GetBigMapCenterPoint(MapTypes.Teyvat.ToString());
            var nearest = GetNearestGoddess(center.X, center.Y);
            country = nearest.Country;
            area = nearest.Level1Area;
            x = nearest.X;
            y = nearest.Y;
            revivePoint = nearest;
        }

        _logger.LogInformation("将传送至 {Country} {Area} 七天神像", country, area);
        await Tp(x, y, MapTypes.Teyvat.ToString(), force: false);

        if (_tpConfig.ShouldMove || _tpConfig.IsReviveInNearestStatueOfTheSeven)
        {
            (x, y) = GetClosestPoint(revivePoint.TranX, revivePoint.TranY, x, y, 5);
            var waypoint = new Waypoint
            {
                X = x,
                Y = y,
                Type = WaypointType.Path.Code,
                MoveMode = MoveModeEnum.Walk.Code
            };
            var waypointForTrack = new WaypointForTrack(waypoint, nameof(MapTypes.Teyvat), _mapMatchingMethod);
            await new PathExecutor(_runtime, _config, _ct).MoveTo(waypointForTrack);
            _runtime.Input.Foreground.SimulateAction(GIActions.Drop);
        }

        await _runtime.Delay((int)(_tpConfig.HpRestoreDuration * 1000), _ct);
    }

    public Task OpenBigMapUi(int retryCount = 3, string? mapName = null)
        => OpenBigMapUiInternalAsync(retryCount, mapName, capturePreOpenMiniMap: true);

    private async Task OpenBigMapUiInternalAsync(int retryCount, string? mapName, bool capturePreOpenMiniMap)
    {
        Task<MiniMapLocateResult?>? preOpenTask = null;
        string probeMapName = string.IsNullOrWhiteSpace(mapName) ? MapTypes.Teyvat.ToString() : mapName;
        if (capturePreOpenMiniMap)
        {
            _preOpenMiniMapResult = null;
            _preOpenMiniMapMapName = null;
            _preOpenMiniMapTick = 0;
            preOpenTask = MiniMapParallelLocator.TryStartBeforeOpenMap(
                _runtime, _assets, probeMapName, _mapMatchingMethod, _logger, out _);
        }

        bool opened = false;
        try
        {
            for (int i = 0; i < retryCount; i++)
            {
                try
                {
                    _runtime.Input.ReleaseAll();
                    await PreciseDelayHelper.DelayAsync(_runtime, 5, _ct);
                    await CheckInBigMapUiInternal(i, mapName);
                    opened = true;
                    return;
                }
                catch (Exception e) when (e is NormalEndException || e is TaskCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    if (retryCount > 1)
                    {
                        _logger.LogError("打开大地图失败，重试 {I} 次", i + 1);
                        _logger.LogDebug(e, "打开大地图失败详情");
                        await _welkinTask.Start(_ct);
                    }

                    if (i + 1 >= retryCount)
                    {
                        throw;
                    }
                }
            }
        }
        finally
        {
            if (capturePreOpenMiniMap)
            {
                var preRes = await MiniMapParallelLocator.AwaitSafelyAsync(
                    preOpenTask, extraWaitBudgetMs: 120, _logger, _ct);
                if (opened && preRes is not null)
                {
                    _preOpenMiniMapResult = preRes;
                    _preOpenMiniMapMapName = probeMapName;
                    _preOpenMiniMapTick = Stopwatch.GetTimestamp();
                }
            }
        }
    }

    public Task CheckInBigMapUi(string? mapName = null) => CheckInBigMapUiInternal(0, mapName);

    public async Task<(double, double)> Tp(double tpX, double tpY, string mapName = "Teyvat", bool force = false)
    {
        bool lastWasTpPointNotActivate = false;
        for (int i = 0; i < 3; i++)
        {
            try
            {
                return await TpOnceAsync(tpX, tpY, mapName, force, retryTimes: i, requireLoadingScreen: false, pullZoomForEdgeRecognition: lastWasTpPointNotActivate);
            }
            catch (TpPointNotActivate e)
            {
                lastWasTpPointNotActivate = true;
                await DismissNonMapOverlaySafelyAsync();
                _logger.LogWarning("{Msg} 重试（{Attempt}/3）", e.Message, i + 1);
            }
            catch (Exception e) when (e is NormalEndException || e is TaskCanceledException)
            {
                NavigationPositionCache.Invalidate();
                throw;
            }
            catch (Exception e)
            {
                lastWasTpPointNotActivate = false;
                _logger.LogError("传送失败，重试 {Attempt}/3 次，原因：{Msg}", i + 1, e.Message);
                _logger.LogDebug(e, "传送失败异常详情");
                try
                {
                    _runtime.Input.Foreground.Mouse.LeftButtonUp();
                    await new ReturnMainUiTask(_runtime).Start(_ct);
                }
                finally
                {
                    NavigationPositionCache.Invalidate();
                }
            }
        }

        throw new InvalidOperationException("传送失败");
    }

    public async Task MoveMapTo(double x, double y, string mapName, double finalZoomLevel = 2)
    {
        double currentZoom = ReadCurrentZoomLevel();
        var initialLocation = LocateBigMapCenter(mapName, priorCenter: null, priorRadius: 0);
        Point2f center = initialLocation.Center;
        DynamicBigMapOcclusions? currentOcclusions = initialLocation.Occlusions;
        double targetZoom = Math.Clamp(finalZoomLevel, 1.0, 6.0);

        if (_tpConfig.MapZoomEnabled && Math.Abs(currentZoom - targetZoom) > _tpConfig.PrecisionThreshold)
        {
            double effZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
            double needPx = _effectiveMapScaleFactor * Math.Sqrt(Math.Pow(x - center.X, 2) + Math.Pow(y - center.Y, 2)) / effZoom;
            if (needPx > 900 && _settings.MaxZoomLevel > currentZoom + 0.2)
            {
                currentOcclusions = null;
                currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, _settings.MaxZoomLevel, ReadCurrentZoomLevel);
            }
        }

        var failedStarts = new List<Point2d>();
        int maxIter = Math.Max(8, _tpConfig.MaxIterations);
        int zeroMoveCount = 0;

        for (int iter = 0; iter < maxIter; iter++)
        {
            double effZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
            double distPx = _effectiveMapScaleFactor * Math.Sqrt(Math.Pow(x - center.X, 2) + Math.Pow(y - center.Y, 2)) / effZoom;
            if (distPx < 200)
            {
                break;
            }

            var outcome = await _dragExecutor.ExecuteDragStepAsync(
                iter,
                mapName,
                country: null,
                center,
                currentZoom,
                x - center.X,
                y - center.Y,
                failedStarts,
                LocateCenterForDrag,
                WaitMapStableOrTimeoutAsync,
                currentOcclusions: currentOcclusions ?? _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height));
            currentOcclusions = outcome.Occlusions;

            if (outcome.ZeroMoveDetected)
            {
                failedStarts.Add(outcome.Start1080P);
                if (++zeroMoveCount > 3)
                {
                    throw new Exception("多次拖动地图未生效，移动失败");
                }

                continue;
            }

            zeroMoveCount = 0;
            center = outcome.NewCenter;
        }

        if (_tpConfig.MapZoomEnabled && Math.Abs(currentZoom - targetZoom) > _tpConfig.PrecisionThreshold)
        {
            await _zoomExecutor.AdjustZoomAsync(currentZoom, targetZoom, ReadCurrentZoomLevel);
        }
    }

    public async Task ClickMapPoint(double x, double y, string mapName)
    {
        await MoveMapTo(x, y, mapName);
        int w;
        int h;
        using (var clickCapture = _runtime.CaptureToRectArea())
        {
            w = clickCapture.Width;
            h = clickCapture.Height;
        }

        await FastInputHelper.FastClickCaptureAsync(_runtime, w, h, w / 2.0, h / 2.0, _delays.ClickPreDownMs, _delays.ClickHoldMs, _ct);
    }

    public async Task MouseClickAndMove(int x1, int y1, int x2, int y2)
    {
        int opDelay = _delays.OperationStepDelayMs;
        _zoomExecutor.MoveTo1080P(x1, y1);
        await PreciseDelayHelper.DelayAsync(_runtime, opDelay, _ct);
        try
        {
            _runtime.Input.Foreground.Mouse.LeftButtonDown();
            await PreciseDelayHelper.DelayAsync(_runtime, opDelay, _ct);
            _zoomExecutor.MoveTo1080P(x2, y2);
            await PreciseDelayHelper.DelayAsync(_runtime, opDelay, _ct);
        }
        finally
        {
            _runtime.Input.Foreground.Mouse.LeftButtonUp();
        }

        await PreciseDelayHelper.DelayAsync(_runtime, opDelay, _ct);
        _zoomExecutor.MoveTo1080P(960, 540);
    }

    public async Task AdjustMapZoomLevel(double zoomLevel, double targetZoomLevel)
    {
        await _zoomExecutor.AdjustZoomAsync(zoomLevel, targetZoomLevel, ReadCurrentZoomLevel);
    }

    public Point2f GetPositionFromBigMap(string mapName)
    {
        return GetBigMapCenterPoint(mapName);
    }

    public Point2f? GetPositionFromBigMapNullable(string mapName)
    {
        try
        {
            return GetBigMapCenterPoint(mapName);
        }
        catch
        {
            return null;
        }
    }

    public Rect GetBigMapRect(string mapName)
    {
        return GetBigMapRectInternal(mapName, priorCenter: null, currentZoom: double.NaN, out _);
    }

    public Point2f GetBigMapCenterPoint(string mapName)
    {
        return LocateBigMapCenter(mapName, priorCenter: null, priorRadius: 0).Center;
    }

    public List<GiTpPosition> GetNearestNTpPoints(double x, double y, string mapName, int n = 1)
    {
        if (n < 1)
        {
            throw new ArgumentException("The value of n must be greater than or equal to 1.", nameof(n));
        }

        return MapLazyAssets.Get().ScenesDic[mapName].Points
            .OrderBy(tp => Math.Pow(tp.X - x, 2) + Math.Pow(tp.Y - y, 2))
            .Take(n)
            .ToList();
    }

    public async Task<bool> SwitchRecentlyCountryMap(double x, double y, string? forceCountry = null)
    {
        await EnsureGroundLayerAsync();

        var centerNullable = GetPositionFromBigMapNullable(MapTypes.Teyvat.ToString());
        if (centerNullable == null)
        {
            for (int i = 0; i < 3 && centerNullable == null; i++)
            {
                await _runtime.Delay(150, _ct);
                centerNullable = GetPositionFromBigMapNullable(MapTypes.Teyvat.ToString());
            }
        }

        double minDistance = double.MaxValue;
        if (centerNullable is Point2f center)
        {
            minDistance = Math.Sqrt(Math.Pow(center.X - x, 2) + Math.Pow(center.Y - y, 2));
            if (minDistance < 50)
            {
                return false;
            }
        }

        string minCountry = "当前位置";
        foreach (var (country, position) in GetCalibratedCountryPositions())
        {
            double dist = Math.Sqrt(Math.Pow(position[0] - x, 2) + Math.Pow(position[1] - y, 2));
            if (dist < minDistance)
            {
                minDistance = dist;
                minCountry = country;
            }
        }

        if (minCountry != "当前位置")
        {
            await SwitchArea(forceCountry ?? minCountry);
            return true;
        }

        return false;
    }

    public async Task SwitchArea(string areaName)
    {
        await _areaSwitchExecutor.SwitchAreaAsync(
            areaName,
            ReadAreaSwitchZoomLevel,
            WaitMapStableOrTimeoutAsync);
    }

    public double GetBigMapZoomLevel(ImageRegion region)
    {
        if (region != null)
        {
            try
            {
                double s = GetBigMapScaleViaAssets(region);
                return (-5 * s) + 6;
            }
            catch
            {
                // 当前传入帧未识别时，进入重截图重试
            }
        }

        return ReadCurrentZoomLevel();
    }

    #endregion

    #region 核心调度主链

    private MiniMapLocateResult? ConsumeFreshPreOpenMiniMap(string mapName, double maxAgeMs)
    {
        var result = _preOpenMiniMapResult;
        string? resultMapName = _preOpenMiniMapMapName;
        long resultTick = _preOpenMiniMapTick;
        _preOpenMiniMapResult = null;
        _preOpenMiniMapMapName = null;
        _preOpenMiniMapTick = 0;

        return result is not null
               && string.Equals(resultMapName, mapName, StringComparison.Ordinal)
               && Stopwatch.GetElapsedTime(resultTick).TotalMilliseconds <= maxAgeMs
            ? result
            : null;
    }

    private async Task<(double, double)> TpOnceAsync(
        double tpX,
        double tpY,
        string mapName,
        bool force,
        int retryTimes,
        bool requireLoadingScreen,
        bool pullZoomForEdgeRecognition)
    {
        var preOpenResult = ConsumeFreshPreOpenMiniMap(mapName, maxAgeMs: 5_000);
        var nTpPoints = GetNearestNTpPoints(tpX, tpY, mapName, 2);
        var targetTp = nTpPoints[0];
        double x = force ? tpX : targetTp.X;
        double y = force ? tpY : targetTp.Y;
        string? country = force ? null : targetTp.Country;
        double disBetweenTp = nTpPoints.Count >= 2
            ? Math.Sqrt(Math.Pow(nTpPoints[0].X - nTpPoints[1].X, 2) + Math.Pow(nTpPoints[0].Y - nTpPoints[1].Y, 2))
            : 10_000d;

        var probe = new TeleportProbeSession(
            _settings.DebugProbeMode,
            _logger,
            mapName);

        try
        {
            double singleClickMaxZoom = ComputeClickMaxZoom(mapName, targetTp.X, targetTp.Y, disBetweenTp, retryTimes, force ? null : targetTp.Type);
            var (canUseSecondarySelect, secondarySelectMaxZoom) = ComputeSecondarySelectOption(
                mapName,
                targetTp,
                force,
                retryTimes,
                singleClickMaxZoom);
            bool isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            // 空之神殿底图配准有偏移，几何直点只信任实测切区中心。
            bool isTempleOfSpace = string.Equals(mapName, nameof(MapTypes.TempleOfSpace), StringComparison.Ordinal);
            AreaSwitchResult? lastAreaSwitch = null;

            // 1. 按 M 前检测界面状态，在主界面启动 L1 定位。
            var miniMapTask = MiniMapParallelLocator.TryStartBeforeOpenMap(
                _runtime,
                _assets,
                mapName,
                _mapMatchingMethod,
                _logger,
                out bool alreadyInBigMap);
            bool usedPreOpenMiniMap = retryTimes == 0 && alreadyInBigMap && preOpenResult is not null;

            double currentZoom;
            (Rect ButtonRect, int CapWidth, int CapHeight)? pendingGroundSwitch;
            BottomRightAreaResult bottomRight;
            MiniMapLocateResult? miniResult;
            DynamicBigMapOcclusions? latestOcclusions;
            try
            {
                // 2. 并行打开大地图。在首个大地图帧读取缩放、地下图层和右下角地区。
                if (!alreadyInBigMap)
                {
                    if (retryTimes > 0)
                    {
                        await OpenBigMapUiUntilAppearAsync(mapName);
                    }
                    else
                    {
                        await OpenBigMapUiInternalAsync(1, mapName, capturePreOpenMiniMap: false);
                    }
                }

                (currentZoom, pendingGroundSwitch, bottomRight, latestOcclusions) = await ReadZoomAndDetectUndergroundAsync(mapName);
            }
            finally
            {
                miniResult = await MiniMapParallelLocator.AwaitSafelyAsync(
                    miniMapTask,
                    extraWaitBudgetMs: 120,
                    _logger,
                    _ct);
            }

            if (usedPreOpenMiniMap)
            {
                miniResult = preOpenResult;
            }

            // 3. 依据首帧地图判断是否切换，当前地图匹配时才使用地区先验。
            probe.SetInitialAreaInfo(bottomRight);
            probe.MarkBigMapReady();
            LogBottomRightAreaRead(bottomRight, mapName);

            bool matchesTargetMap = bottomRight.Kind == BottomRightAreaKind.MatchedKnownArea
                                    && string.Equals(bottomRight.MapName, mapName, StringComparison.Ordinal);
            bool willForceCrossMapSwitch = WillForceCrossMapSwitch(bottomRight, mapName);
            bool returningToTeyvat = willForceCrossMapSwitch && isTeyvat;
            Point2f? areaPriorCenter = matchesTargetMap ? bottomRight.PriorCenter : null;
            double areaPriorRadius = matchesTargetMap ? bottomRight.PriorRadius : 0;
            bool miniMapConflictsWithArea = false;
            void UpdateOcclusions(DynamicBigMapOcclusions? occlusions) => latestOcclusions = occlusions;

            if (willForceCrossMapSwitch)
            {
                miniResult = null;
                pendingGroundSwitch = null;
                latestOcclusions = null;
                _logger.LogInformation("[GeminiSwitch] 右下角地区 {RawArea}（{MatchedArea}），切换到 {TargetMap}",
                    bottomRight.RawText, bottomRight.AreaName, mapName);
            }
            else if (miniResult is not null && areaPriorCenter is Point2f areaCenter)
            {
                double crossDist = Distance(miniResult.GenshinPos, areaCenter);
                double crossLimit = Math.Max(areaPriorRadius * 1.5, 1800.0);
                if (crossDist > crossLimit)
                {
                    _logger.LogWarning(
                        "[GeminiLocate] L1 小地图坐标({Lx:0},{Ly:0})与右下角地区先验({Ax:0},{Ay:0})冲突(dist={Dist:0}>limit={Limit:0})，回退 L2 地区局部定位",
                        miniResult.GenshinPos.X, miniResult.GenshinPos.Y, areaCenter.X, areaCenter.Y, crossDist, crossLimit);
                    miniResult = null;
                    miniMapConflictsWithArea = true;
                }
            }

            async Task<double> PullZoomForEdgeRecognitionAsync(double zoom)
            {
                if (!pullZoomForEdgeRecognition)
                {
                    return zoom;
                }

                if (await EnsureBigMapOpenAsync(mapName, "重试边缘拉远缩放"))
                {
                    latestOcclusions = null;
                    zoom = ReadCurrentZoomLevel();
                }

                if (Math.Abs(zoom - 5.5) > _tpConfig.PrecisionThreshold)
                {
                    latestOcclusions = null;
                    zoom = await _zoomExecutor.AdjustZoomAsync(zoom, 5.5, ReadCurrentZoomLevel, probe);
                    await PreciseDelayHelper.DelayAsync(_runtime, _delays.EdgeZoomSettleMs, _ct);
                    if (!IsCurrentlyInBigMapUi())
                    {
                        await EnsureBigMapOpenAsync(mapName, "边缘拉远缩放后大地图丢失");
                        zoom = ReadCurrentZoomLevel();
                    }
                }

                return zoom;
            }

            if (!willForceCrossMapSwitch)
            {
                currentZoom = await PullZoomForEdgeRecognitionAsync(currentZoom);
            }

            // 4. 确定开图初始中心点（单状态维护，尽量一次 Rect 定位兼得中心与校验框）
            Point2f currentCenter;
            Rect? verifiedBigMapRect = null;
            bool centerTrustedForGeomClick = false;
            string currentMap = mapName;
            bool canUseMiniResult = !alreadyInBigMap || usedPreOpenMiniMap;
            Point2f? knownPlayerWorldPos = null;
            string l1Prefix = usedPreOpenMiniMap ? "PreOpen+" : string.Empty;

            async Task EnsureGroundLayerBeforeSiftOrDragAsync(double? clickMaxZoom = null)
            {
                if (pendingGroundSwitch is not { } pending)
                {
                    return;
                }

                currentZoom = await ExecutePendingGroundSwitchAsync(pending);
                pendingGroundSwitch = null;
                verifiedBigMapRect = null;
                latestOcclusions = null;
                if (clickMaxZoom is double maxZoom && _tpConfig.MapZoomEnabled
                    && currentZoom > maxZoom + _tpConfig.PrecisionThreshold)
                {
                    currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, maxZoom, ReadCurrentZoomLevel, probe);
                }
            }

            if (willForceCrossMapSwitch)
            {
                if (returningToTeyvat)
                {
                    bool hasNearest = TryFindNearestTeyvatCountry(
                        x, y, out string nearestCountry, out Point2f nearestCenter, preferredCountry: country);
                    string targetArea = hasNearest ? nearestCountry : (country ?? "蒙德");
                    var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                        targetArea,
                        ReadAreaSwitchZoomLevel,
                        WaitMapStableOrTimeoutAsync,
                        probe,
                        knownZoomBefore: currentZoom,
                        switchKind: AreaSwitchKind.IndependentToTeyvat);
                    lastAreaSwitch = swRes;
                    currentZoom = swRes.ZoomAfter;

                    currentZoom = await PullZoomForEdgeRecognitionAsync(currentZoom);
                    if (hasNearest && CalibratedTeyvatCountryPositions.ContainsKey(nearestCountry))
                    {
                        currentCenter = nearestCenter;
                        centerTrustedForGeomClick = true;
                    }
                    else
                    {
                        await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
                        lastAreaSwitch = null;
                        (currentCenter, verifiedBigMapRect, _, currentZoom) = await LocateInitialBigMapCenterWithRecoveryAsync(
                            mapName, x, y, currentZoom, updateOcclusions: UpdateOcclusions);
                        centerTrustedForGeomClick = !isTempleOfSpace;
                    }

                    probe.SetPositionInfo("CrossMapReturnSwitch");
                }
                else
                {
                    string areaDesc = MapTypesExtensions.ParseFromName(mapName).GetDescription();
                    var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                        areaDesc,
                        ReadAreaSwitchZoomLevel,
                        WaitMapStableOrTimeoutAsync,
                        probe,
                        knownZoomBefore: currentZoom,
                        switchKind: AreaSwitchKind.CrossToIndependentMap,
                        resetIfAlreadySelected: false);
                    lastAreaSwitch = swRes;
                    currentZoom = await PullZoomForEdgeRecognitionAsync(swRes.ZoomAfter);

                    centerTrustedForGeomClick = IndependentMapSwitchCenters.TryGetValue(mapName, out var knownSwitchCenter);
                    if (centerTrustedForGeomClick
                        || LearnedSwitchCenters.TryGetValue(mapName, out knownSwitchCenter))
                    {
                        currentCenter = knownSwitchCenter;
                        verifiedBigMapRect = null;
                        probe.SetPositionInfo("CrossMapSwitchFixedCenter");
                    }
                    else
                    {
                        await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
                        lastAreaSwitch = null;
                        string posSource;
                        if (TryLocateNonTeyvatRectWithLearnedPrior(mapName, x, y, currentZoom, out var rectAfterSwitch, out posSource, UpdateOcclusions))
                        {
                            verifiedBigMapRect = rectAfterSwitch;
                            currentCenter = new Point2f(
                                rectAfterSwitch.X + rectAfterSwitch.Width / 2f,
                                rectAfterSwitch.Y + rectAfterSwitch.Height / 2f);
                        }
                        else
                        {
                            (currentCenter, verifiedBigMapRect, posSource, currentZoom) = await LocateInitialBigMapCenterWithRecoveryAsync(
                                mapName,
                                x,
                                y,
                                currentZoom,
                                updateOcclusions: UpdateOcclusions);
                        }

                        centerTrustedForGeomClick = !isTempleOfSpace;
                        probe.SetPositionInfo(posSource);
                    }
                }
            }
            else if (miniResult is not null && canUseMiniResult)
            {
                currentCenter = miniResult.GenshinPos;
                knownPlayerWorldPos = currentCenter;
                centerTrustedForGeomClick = !isTempleOfSpace;
                string l1Name = miniResult.UsedGlobalMatch ? $"{l1Prefix}L1_ParallelMiniMap_Global" : $"{l1Prefix}L1_ParallelMiniMap";
                probe.SetPositionInfo(l1Name, miniResult.ElapsedMs);
            }
            else
            {
                // L1 未命中或任务开始时已处于大地图界面：走 L2 局部 SIFT → L3 全图/自救
                await EnsureGroundLayerBeforeSiftOrDragAsync();
                string posSource;
                (currentCenter, verifiedBigMapRect, posSource, currentZoom) = await LocateInitialBigMapCenterWithRecoveryAsync(
                    mapName,
                    x,
                    y,
                    currentZoom,
                    areaPriorCenter,
                    areaPriorRadius,
                    skipNavPrior: miniMapConflictsWithArea,
                    updateOcclusions: UpdateOcclusions);
                if (!alreadyInBigMap && posSource != "L3_RecoverySwitch")
                {
                    knownPlayerWorldPos = currentCenter;
                }
                centerTrustedForGeomClick = !isTempleOfSpace;
                probe.SetPositionInfo(
                    alreadyInBigMap ? $"OpenedInBigMap+{posSource}" : posSource,
                    miniResult?.ElapsedMs);
            }

            probe.MarkLocated();

            // 5. 耗时代价最短操作路径规划
            var costParams = new CostModelParams(
                _settings.CostSwitchAreaMs,
                _settings.CostZoomSliderBaseMs,
                _settings.CostZoomWheelBaseMs,
                _settings.CostDragFixedMs,
                _settings.CostDragMsPer100Px,
                _settings.CostLocalLocateMs,
                _settings.EnableWheelZoom,
                _settings.WheelZoomMaxDelta,
                MapZoomExecutor.CurrentWheelZoomPerNotch,
                _delays,
                MapDragExecutor.GetEfficiencyRatio(mapName, currentZoom),
                _settings.CostSecondarySelectMs);

            var (realCaptureRect, dragBoundsRect) = _dragExecutor.GetCurrentWindowAndDragBounds();
            var countryPositions = GetCalibratedCountryPositions();
            var planInput = new PlanInput(
                currentMap,
                mapName,
                currentCenter,
                currentZoom,
                x,
                y,
                country,
                singleClickMaxZoom,
                _settings.MaxZoomLevel,
                _effectiveMapScaleFactor,
                _tpConfig.PrecisionThreshold,
                _tpConfig.MapZoomEnabled,
                countryPositions,
                costParams,
                realCaptureRect,
                dragBoundsRect,
                _settings.AllowDragOutsideWindow,
                secondarySelectMaxZoom,
                canUseSecondarySelect,
                latestOcclusions,
                knownPlayerWorldPos,
                EstimateViewportKeyPoints: isTeyvat ? EstimateTeyvatViewportKeyPoints : null);

            var planned = TeleportPathPlanner.PlanBestRoute(planInput);
            double effectiveClickMaxZoom = planned.Chosen.UseSecondarySelect
                ? secondarySelectMaxZoom
                : singleClickMaxZoom;
            probe.SetPlanningInfo(planned);
            _logger.LogDebug("[GeminiPlan] 选中={Desc} 预估={Est:0}ms (候选数={Count})",
                planned.Chosen.Description, planned.Chosen.EstimatedMs, planned.Candidates.Count);

            // 6. 执行规划动作
            // 6.1 切区跳板（提瓦特内仅当确实比直拖更快时才会被规划选中；切区直接切走，无需预先切回地上图层）
            if (!willForceCrossMapSwitch && planned.Chosen.SwitchAreaName is { } switchArea)
            {
                pendingGroundSwitch = null;
                verifiedBigMapRect = null;
                latestOcclusions = null;
                var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                    switchArea,
                    ReadCurrentZoomLevel,
                    WaitMapStableOrTimeoutAsync,
                    probe,
                    knownZoomBefore: currentZoom,
                    switchKind: AreaSwitchKind.TeyvatSameMap);
                lastAreaSwitch = swRes;
                currentZoom = swRes.ZoomAfter;

                if (countryPositions.TryGetValue(switchArea, out var cPos)
                    && CalibratedTeyvatCountryPositions.ContainsKey(switchArea))
                {
                    currentCenter = new Point2f((float)cPos[0], (float)cPos[1]);
                    centerTrustedForGeomClick = true;
                }
                else
                {
                    await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);

                    // 定位解锁后仍需保留同图拖动的就绪门槛。
                    (currentCenter, verifiedBigMapRect, _, currentZoom) = await LocateInitialBigMapCenterWithRecoveryAsync(
                        mapName, x, y, currentZoom, updateOcclusions: UpdateOcclusions);
                    centerTrustedForGeomClick = !isTempleOfSpace;
                }
            }

            // 6.2 前置缩放（ZoomOnly 或 ZoomAndDrag）
            if (_tpConfig.MapZoomEnabled
                && planned.Chosen.FirstTravelZoom is double firstZoom
                && Math.Abs(currentZoom - firstZoom) > _tpConfig.PrecisionThreshold)
            {
                verifiedBigMapRect = null;
                latestOcclusions = null;
                currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, firstZoom, ReadCurrentZoomLevel, probe);
            }

            // 6.3 拖动循环（末段刹车内兼得 VerifiedRect，免除重复 SIFT）
            bool isNoDragPlanned = planned.Chosen.Strategy is RouteStrategyKind.DirectClick or RouteStrategyKind.ZoomOnly
                || (lastAreaSwitch is { Kind: AreaSwitchKind.TeyvatSameMap } && planned.Chosen.DragSegments == 0);
            bool canSkipDragLoop = isNoDragPlanned && IsPredictedPointSafelyClickable(
                x, y, mapName, currentCenter, currentZoom, effectiveClickMaxZoom, country,
                TeleportClickSafeZone.DirectClickScreenEdgeMargin,
                TeleportClickSafeZone.DirectClickUiDangerMargin);
            bool forceFirstDrag = false;
            if (canSkipDragLoop && (!_tpConfig.MapZoomEnabled
                    || currentZoom <= effectiveClickMaxZoom + _tpConfig.PrecisionThreshold))
            {
                var (sx, sy) = verifiedBigMapRect is Rect initialRect
                    ? NormalizeClick1080(ConvertToGameRegionPosition(mapName, initialRect, x, y))
                    : TeleportClickSafeZone.PredictScreenPoint1080(
                        x, y, currentCenter.X, currentCenter.Y, _effectiveMapScaleFactor, currentZoom, mapName);
                if (latestOcclusions is null && BigMapDynamicOcclusionDetector.NeedsDynamicCheck1080(sx, sy)
                    && TeleportClickSafeZone.IsStandard16By9(_captureRect.Width, _captureRect.Height))
                {
                    await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
                }

                canSkipDragLoop = IsClickOcclusionClear1080((sx, sy), ref latestOcclusions);
                forceFirstDrag = !canSkipDragLoop && latestOcclusions is not null;
            }

            if (!canSkipDragLoop)
            {
                await EnsureGroundLayerBeforeSiftOrDragAsync();
                centerTrustedForGeomClick = false;
                verifiedBigMapRect = null;
                (currentCenter, currentZoom, verifiedBigMapRect, latestOcclusions) = await RunDragLoopAsync(
                    x,
                    y,
                    mapName,
                    country,
                    currentCenter,
                    currentZoom,
                    effectiveClickMaxZoom,
                    planned.Chosen.DragSegments,
                    probe,
                    lastAreaSwitch,
                    latestOcclusions,
                    forceFirstDrag);
                if (lastAreaSwitch is { Kind: AreaSwitchKind.CrossToIndependentMap or AreaSwitchKind.IndependentToTeyvat } sw
                    && Stopwatch.GetElapsedTime(sw.ClickDownTick).TotalMilliseconds
                        < _delays.CrossMapDirectClickOrLocateReadyAfterClickMs)
                {
                    // 拖动已解锁，过渡中的画面仍可能早于点击与定位的稳定门槛。
                    verifiedBigMapRect = null;
                    latestOcclusions = null;
                }
                else if (verifiedBigMapRect is not null)
                {
                    lastAreaSwitch = null;
                }
            }

            // 6.4 点击前确保缩放 <= effectiveClickMaxZoom（保证传送点可见且与同名邻点分离）
            if (_tpConfig.MapZoomEnabled && currentZoom > effectiveClickMaxZoom + _tpConfig.PrecisionThreshold)
            {
                verifiedBigMapRect = null;
                latestOcclusions = null;
                currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, effectiveClickMaxZoom, ReadCurrentZoomLevel, probe);
            }

            // 7. 优先复用校验框，其次使用可信中心直接投影，最后精定位。
            Rect bigMapRect = default;
            bool usedGeometricClick = false;
            double geomX = 0, geomY = 0;
            var switchBeforeFinalVerify = lastAreaSwitch;
            await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);

            lastAreaSwitch = null;
            for (int guard = 0; guard < 3; guard++)
            {
                if (verifiedBigMapRect is Rect cachedRect
                    && IsPointInBigMapWindow(mapName, cachedRect, x, y, country, ref latestOcclusions))
                {
                    bigMapRect = cachedRect;
                    _logger.LogDebug("[GeminiRect] source=\"reuse\" zoom={Z:0.00} ms=0", currentZoom);
                    break;
                }

                if (guard == 0 && verifiedBigMapRect is null && centerTrustedForGeomClick
                    && TeleportClickSafeZone.TryComputeGeometricClick(
                        x, y, currentCenter.X, currentCenter.Y, _effectiveMapScaleFactor, currentZoom,
                        mapName, _captureRect.Width, _captureRect.Height, _zoomOutMax1080PRatio, country,
                        out geomX, out geomY, latestOcclusions)
                    && (latestOcclusions is not null
                        || IsClickOcclusionClear1080(NormalizeClick1080((geomX, geomY)), ref latestOcclusions)))
                {
                    usedGeometricClick = true;
                    _logger.LogDebug("[GeminiRect] source=\"geom\" zoom={Z:0.00} ms=0", currentZoom);
                    break;
                }

                centerTrustedForGeomClick = false;
                if (guard > 0 && await EnsureBigMapOpenAsync(mapName, "终检纠偏"))
                {
                    latestOcclusions = null;
                    verifiedBigMapRect = null;
                    currentZoom = ReadCurrentZoomLevel();
                }

                await EnsureGroundLayerBeforeSiftOrDragAsync(effectiveClickMaxZoom);
                if (verifiedBigMapRect is Rect rectForCorrection)
                {
                    bigMapRect = rectForCorrection;
                }
                else
                {
                    try
                    {
                        bigMapRect = GetBigMapRectInternal(mapName, currentCenter, currentZoom, out latestOcclusions);
                    }
                    catch (RetryException ex) when (guard < 2 && ex.Message == BigMapUiMissingMessage)
                    {
                        latestOcclusions = null;
                        await EnsureBigMapOpenAsync(mapName, "终检Rect大地图丢失");
                        currentZoom = ReadCurrentZoomLevel();
                        continue;
                    }

                    if (IsPointInBigMapWindow(mapName, bigMapRect, x, y, country, ref latestOcclusions, captureIfMissing: false))
                    {
                        break;
                    }
                }

                verifiedBigMapRect = null;
                if (guard >= 2)
                {
                    _logger.LogWarning("点击前校验：传送点多次未能拖入可点击窗口");
                    throw new RetryException("传送点不在可点击窗口内，重新传送");
                }

                // 点击前仍未落入安全区且画面极暗，触发切区自救避免盲拖
                if (guard >= 1 && IsMapScreenTooDark(mapName, customThreshold: null, out double guardDarkVal))
                {
                    _logger.LogWarning("[GeminiGuard] 点击前地图过暗({B:0.0})，触发切区自救", guardDarkVal);
                    latestOcclusions = null;
                    var (jumpedCenter, jumpedZoom) = await ForceJumpToTargetAreaAsync(
                        x, y, mapName, probe, currentZoom, preferredCountry: country);
                    currentZoom = jumpedZoom;
                    if (jumpedCenter is Point2f jc)
                    {
                        currentCenter = jc;
                    }

                    continue;
                }

                // 未落入安全区：以权威 Rect 中心刷新坐标后短拖拉回安全区
                currentCenter = new Point2f(bigMapRect.X + bigMapRect.Width / 2f, bigMapRect.Y + bigMapRect.Height / 2f);
                currentZoom = ReadCurrentZoomLevel(DisplayTpPointZoomLevel, UpdateOcclusions);
                if (_tpConfig.MapZoomEnabled && currentZoom > effectiveClickMaxZoom + _tpConfig.PrecisionThreshold)
                {
                    latestOcclusions = null;
                    currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, effectiveClickMaxZoom, ReadCurrentZoomLevel, probe);
                }

                try
                {
                    if (switchBeforeFinalVerify is not null)
                    {
                        await _areaSwitchExecutor.EnsureDragReadyAsync(switchBeforeFinalVerify);
                        switchBeforeFinalVerify = null;
                    }

                    var guardDrag = await _dragExecutor.ExecuteDragStepAsync(
                        100 + guard,
                        mapName,
                        country,
                        currentCenter,
                        currentZoom,
                        x - currentCenter.X,
                        y - currentCenter.Y,
                        [],
                        LocateCenterForDrag,
                        WaitMapStableOrTimeoutAsync,
                        probe,
                        finalTargetWorld: new Point2f((float)x, (float)y),
                        canDeadReckon: false,
                        preferRectOnEnd: true,
                        currentOcclusions: latestOcclusions ?? _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height));

                    latestOcclusions = guardDrag.Occlusions;
                    if (guardDrag.Succeeded)
                    {
                        currentCenter = guardDrag.NewCenter;
                        verifiedBigMapRect = guardDrag.VerifiedRect != default ? guardDrag.VerifiedRect : null;
                    }
                }
                catch (MapPositionNotRecognizedException ex)
                {
                    latestOcclusions = null;
                    _logger.LogDebug("[GeminiGuard] 点击前纠偏拖动识别异常，继续复核Rect: {Msg}", ex.Message);
                }
            }

            // 8. 点击传送点 + 按 F/二次选点确认（含边缘失手原位拉回重精定位补点）+ 两阶段落地等待
            var (clickX, clickY) = usedGeometricClick
                ? (geomX, geomY)
                : ConvertToGameRegionPosition(mapName, bigMapRect, x, y);
            Rect latestRect = bigMapRect;
            await _confirmExecutor.ClickPointAndConfirmAsync(
                clickX,
                clickY,
                requireLoadingScreen,
                isFallbackClickSafe: (fx, fy) =>
                {
                    DynamicBigMapOcclusions? currentOcclusions = null;
                    return IsClickInSafeZone(fx, fy, country, ref currentOcclusions, captureIfMissing: true);
                },
                probe,
                targetTp: force ? null : targetTp,
                prioritizeRecomputeOnMiss: usedGeometricClick,
                recenterAndRecomputeClickAsync: async () =>
                {
                    try
                    {
                        if (!IsCurrentlyInBigMapUi())
                        {
                            return null;
                        }

                        await EnsureGroundLayerBeforeSiftOrDragAsync(effectiveClickMaxZoom);
                        if (latestRect == default)
                        {
                            Rect fallbackRect = GetBigMapRectInternal(mapName, currentCenter, currentZoom, out latestOcclusions);
                            latestRect = fallbackRect;
                            if (IsPointInBigMapWindow(mapName, fallbackRect, x, y, country, ref latestOcclusions, captureIfMissing: false))
                            {
                                _logger.LogDebug("[GeminiConfirm] 几何直点未命中，已回退局部Rect精定位补点");
                                return ConvertToGameRegionPosition(mapName, fallbackRect, x, y);
                            }

                            currentZoom = ReadCurrentZoomLevel(DisplayTpPointZoomLevel, UpdateOcclusions);
                        }

                        await _areaSwitchExecutor.EnsureDragReadyAsync(switchBeforeFinalVerify);
                        Point2f recCenter = new(latestRect.X + latestRect.Width / 2f, latestRect.Y + latestRect.Height / 2f);
                        var failedStarts = new List<Point2d>();
                        Rect recRect = default;
                        for (int recAttempt = 0; recAttempt < 2; recAttempt++)
                        {
                            if (!IsCurrentlyInBigMapUi())
                            {
                                return null;
                            }

                            var recDrag = await _dragExecutor.ExecuteDragStepAsync(
                                200 + recAttempt,
                                mapName,
                                country,
                                recCenter,
                                currentZoom,
                                x - recCenter.X,
                                y - recCenter.Y,
                                failedStarts,
                                LocateCenterForDrag,
                                WaitMapStableOrTimeoutAsync,
                                probe,
                                finalTargetWorld: new Point2f((float)x, (float)y),
                                canDeadReckon: false,
                                preferRectOnEnd: true,
                                currentOcclusions: latestOcclusions ?? _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height));
                            latestOcclusions = recDrag.Occlusions;
                            recCenter = recDrag.NewCenter;
                            if (recDrag.Succeeded)
                            {
                                recRect = recDrag.VerifiedRect;
                                break;
                            }

                            if (!recDrag.ZeroMoveDetected || recAttempt != 0)
                            {
                                return null;
                            }

                            failedStarts.Add(recDrag.Start1080P);
                        }

                        if (_tpConfig.MapZoomEnabled && currentZoom > effectiveClickMaxZoom + _tpConfig.PrecisionThreshold)
                        {
                            latestOcclusions = null;
                            currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, effectiveClickMaxZoom, ReadCurrentZoomLevel, probe);
                            recRect = default;
                        }

                        if (recRect == default)
                        {
                            recRect = GetBigMapRectInternal(mapName, recCenter, currentZoom, out latestOcclusions);
                        }

                        if (!IsPointInBigMapWindow(mapName, recRect, x, y, country, ref latestOcclusions, captureIfMissing: false))
                        {
                            return null;
                        }

                        latestRect = recRect;
                        return ConvertToGameRegionPosition(mapName, recRect, x, y);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogDebug("[GeminiConfirm] 边缘回中补点异常: {Msg}", ex.Message);
                        return null;
                    }
                });
            NavigationPositionCache.Invalidate();

            probe.CompleteAndLog(success: true);
            return (x, y);
        }
        catch (Exception)
        {
            probe.CompleteAndLog(success: false);
            throw;
        }
    }

    private async Task<(Point2f Center, double Zoom, Rect? VerifiedRect, DynamicBigMapOcclusions? Occlusions)> RunDragLoopAsync(
        double targetX,
        double targetY,
        string mapName,
        string? country,
        Point2f currentCenter,
        double currentZoom,
        double clickMaxZoom,
        int plannedDragSegments,
        TeleportProbeSession probe,
        AreaSwitchResult? lastAreaSwitch,
        DynamicBigMapOcclusions? currentOcclusions,
        bool forceFirstDrag)
    {
        var failedStarts = new List<Point2d>();
        var triedRecoveryAreas = new HashSet<string>(StringComparer.Ordinal);
        bool isTeyvatMap = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
        int targetSegments = Math.Max(1, plannedDragSegments);
        int maxEffectiveDrags = Math.Clamp(targetSegments + 2, 4, 7);
        int maxIters = Math.Min(Math.Max(8, _tpConfig.MaxIterations), maxEffectiveDrags + 4);
        int effectiveDragCount = 0;
        int totalAnomalyCount = 0;
        int zeroMoveStreak = 0;
        int anomalyStreak = 0;
        int darkStreak = 0;
        int deadReckonStreak = 0;
        bool zoomResyncedAfterScaleMismatch = false;
        Rect? verifiedRect = null;
        var finalTargetWorld = new Point2f((float)targetX, (float)targetY);
        void UpdateOcclusions(DynamicBigMapOcclusions? occlusions) => currentOcclusions = occlusions;
        bool IsTargetSafe() => IsPredictedPointSafelyClickable(
            targetX, targetY, mapName, currentCenter, currentZoom, clickMaxZoom, country,
            dynamicOcclusions: currentOcclusions, requireDynamicSnapshot: true);

        bool TryRelocateForRecovery(out bool targetSafe)
        {
            targetSafe = false;
            var located = TryLocateCenterFull(mapName, currentZoom, out var rect, includeRect: true, UpdateOcclusions);
            if (located is not Point2f center || (isTeyvatMap && rect is null))
            {
                return false;
            }

            currentCenter = center;
            if (rect is Rect validRect && IsQuickRectSafelyClickableAfterPostZoom(
                    mapName, validRect, center, targetX, targetY, currentZoom, clickMaxZoom, country, currentOcclusions))
            {
                verifiedRect = validRect;
                targetSafe = true;
            }
            else
            {
                targetSafe = IsTargetSafe();
            }

            return true;
        }

        async Task<bool> SwitchRecoveryAreaAsync()
        {
            var (jumpedCenter, jumpedZoom) = await ForceJumpToTargetAreaAsync(
                targetX, targetY, mapName, probe, currentZoom, preferredCountry: country, triedAreas: triedRecoveryAreas);
            currentOcclusions = null;
            currentZoom = jumpedZoom;

            double recoveryZoom = Math.Min(4.4, _settings.MaxZoomLevel);
            if (isTeyvatMap && currentZoom < 3.8 && _tpConfig.MapZoomEnabled
                && recoveryZoom > currentZoom + _tpConfig.PrecisionThreshold
                && EstimateTeyvatViewportKeyPoints(finalTargetWorld, currentZoom) is < BigMapRegionMatcher.MinReliableTeyvatViewportKeyPoints)
            {
                currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, recoveryZoom, ReadCurrentZoomLevel, probe);
            }

            if (jumpedCenter is not Point2f center)
            {
                return false;
            }

            currentCenter = TryLocateCenterLocal(mapName, center, 350, currentZoom, UpdateOcclusions) ?? center;
            return true;
        }

        for (int iter = 0; iter < maxIters; iter++)
        {
            bool canEarlyStop = deadReckonStreak == 0 && (iter > 0 || !forceFirstDrag);
            if (canEarlyStop && IsTargetSafe())
            {
                break;
            }

            if (effectiveDragCount >= maxEffectiveDrags)
            {
                _logger.LogWarning(
                    "[GeminiDrag] 有效拖动已达计划上限({Count}/{Max})，退出循环交由终检Rect校验",
                    effectiveDragCount, maxEffectiveDrags);
                break;
            }

            if (lastAreaSwitch is not null)
            {
                await _areaSwitchExecutor.EnsureDragReadyAsync(lastAreaSwitch);
                lastAreaSwitch = null;
            }

            if (currentOcclusions is null)
            {
                currentOcclusions = _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height);
                if (canEarlyStop && IsTargetSafe())
                {
                    break;
                }
            }

            verifiedRect = null;
            double effCurrentZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
            double effClickZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, clickMaxZoom);
            double postZoomScale = _tpConfig.MapZoomEnabled
                                   && currentZoom > clickMaxZoom + _tpConfig.PrecisionThreshold
                                   && effClickZoom > 0
                ? Math.Max(1.0, effCurrentZoom / effClickZoom)
                : 1.0;

            double rawDx1080 = _effectiveMapScaleFactor * (targetX - currentCenter.X) / effCurrentZoom;
            double rawDy1080 = _effectiveMapScaleFactor * (targetY - currentCenter.Y) / effCurrentZoom;
            double rawDist1080 = Math.Sqrt(rawDx1080 * rawDx1080 + rawDy1080 * rawDy1080);

            double needWorldDx = targetX - currentCenter.X;
            double needWorldDy = targetY - currentCenter.Y;

            // 按当前方向实测最大单步跑道自适应停靠偏移：
            // 1) 首步若单步可轻松带到内圈(margin=165)，优先拉进舒适区防止擦边欠拖拆出第 2 段；
            // 2) 首步若处于单步临界距离，改用紧凑偏移(margin=90)尽量压成一步长拖；
            // 3) 补拖阶段只要单步够直拉中心就不再贴边试探，杜绝连续 2~3 次短拖。
            if (rawDist1080 > 240)
            {
                var (realCapRect, dragBoundsRect) = _dragExecutor.GetCurrentWindowAndDragBounds();
                var (dragSlope, dragDeadzone) = MapDragExecutor.GetDragPhysics(mapName, currentZoom);
                double clampedSlope = Math.Clamp(dragSlope, 0.55, 1.15);
                double physProbeScale = (rawDist1080 / clampedSlope + dragDeadzone) / rawDist1080;
                var runwayProbe = DragRunwayPlanner.SelectBestDragRunway(
                    rawDx1080 * physProbeScale,
                    rawDy1080 * physProbeScale,
                    country,
                    iconCenters1080P: null,
                    failedStarts1080P: failedStarts,
                    realCaptureRect: realCapRect,
                    dragBoundsRect: dragBoundsRect,
                    zoomOutMax1080PRatio: _zoomOutMax1080PRatio,
                    dpiAmplify: 1.0,
                    allowRandomizeTopCandidates: false,
                    allowDragOutsideWindow: _settings.AllowDragOutsideWindow,
                    dynamicOcclusions: currentOcclusions,
                    useConservativeFallbackWhenNoOcclusions: true);
                double maxSingleRunwayPx = runwayProbe.Found ? runwayProbe.MaxAvailableRunwayPx1080 : 0;

                bool FitsSingleDrag(double targetPx, double factor = 1.0)
                    => maxSingleRunwayPx > 150
                       && (targetPx / clampedSlope + dragDeadzone) <= maxSingleRunwayPx * factor;

                double chosenOffset = 0;
                if (iter == 0)
                {
                    double comfortOffset = TeleportClickSafeZone.ComputeDragTargetOffset(
                        rawDx1080,
                        rawDy1080,
                        safeMarginPx: 165.0,
                        country: country,
                        postZoomScale: postZoomScale,
                        dynamicOcclusions: currentOcclusions);
                    double comfortNeed = Math.Max(120.0, rawDist1080 - comfortOffset);
                    chosenOffset = FitsSingleDrag(comfortNeed, 0.96)
                        ? comfortOffset
                        : TeleportClickSafeZone.ComputeDragTargetOffset(
                            rawDx1080,
                            rawDy1080,
                            safeMarginPx: 90.0,
                            country: country,
                            postZoomScale: postZoomScale,
                            dynamicOcclusions: currentOcclusions);
                }
                else if (!FitsSingleDrag(rawDist1080, 0.96))
                {
                    chosenOffset = TeleportClickSafeZone.ComputeDragTargetOffset(
                        rawDx1080,
                        rawDy1080,
                        safeMarginPx: 140.0,
                        country: country,
                        postZoomScale: postZoomScale,
                        dynamicOcclusions: currentOcclusions);
                }

                if (chosenOffset > 40 && rawDist1080 - chosenOffset >= 120)
                {
                    if (isTeyvatMap)
                    {
                        (chosenOffset, _) = TeleportPathPlanner.SelectDragLandingOffset(
                            currentCenter, targetX, targetY, currentZoom, rawDist1080, chosenOffset,
                            EstimateTeyvatViewportKeyPoints);
                    }

                    double ratio = (rawDist1080 - chosenOffset) / rawDist1080;
                    needWorldDx *= ratio;
                    needWorldDy *= ratio;
                }
            }

            try
            {
                bool isPlannedFinalSegment = effectiveDragCount + 1 >= targetSegments || rawDist1080 < 1200;
                var outcome = await _dragExecutor.ExecuteDragStepAsync(
                    iter,
                    mapName,
                    country,
                    currentCenter,
                    currentZoom,
                    needWorldDx,
                    needWorldDy,
                    failedStarts,
                    LocateCenterForDrag,
                    WaitMapStableOrTimeoutAsync,
                    probe,
                    finalTargetWorld: finalTargetWorld,
                    canDeadReckon: deadReckonStreak == 0 && totalAnomalyCount == 0 && effectiveDragCount < targetSegments - 1,
                    preferRectOnEnd: isPlannedFinalSegment,
                    currentOcclusions: currentOcclusions);
                currentOcclusions = outcome.Occlusions;

                if (outcome.ZeroMoveDetected)
                {
                    if (outcome.NewCenter != currentCenter)
                    {
                        currentCenter = outcome.NewCenter;
                    }

                    failedStarts.Add(outcome.Start1080P);
                    if (++zeroMoveStreak > 3)
                    {
                        throw new RetryException("多次拖动地图未生效，重新传送");
                    }

                    continue;
                }

                zeroMoveStreak = 0;
                effectiveDragCount++;
                currentCenter = outcome.NewCenter;

                if (outcome.UsedDeadReckon)
                {
                    deadReckonStreak++;
                    continue;
                }

                deadReckonStreak = 0;
                anomalyStreak = 0;
                darkStreak = 0;

                if (!zoomResyncedAfterScaleMismatch
                    && outcome.Cosine >= 0.90
                    && outcome.ExpectedWorldDist >= 150
                    && (outcome.Ratio < 0.78 || outcome.Ratio > 1.28))
                {
                    zoomResyncedAfterScaleMismatch = true;
                    double liveZoom = ReadCurrentZoomLevel(currentZoom, UpdateOcclusions);
                    if (Math.Abs(liveZoom - currentZoom) > 0.15)
                    {
                        _logger.LogDebug(
                            "[GeminiDrag] 拖动比例异常(ratio={Ratio:0.00},cos={Cos:0.00})，校正缩放 {Old:0.00}->{New:0.00}",
                            outcome.Ratio, outcome.Cosine, currentZoom, liveZoom);
                        currentZoom = liveZoom;
                        effCurrentZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
                    }
                }

                if (outcome.VerifiedRect != default)
                {
                    var rectCenter = new Point2f(
                        outcome.VerifiedRect.X + outcome.VerifiedRect.Width / 2f,
                        outcome.VerifiedRect.Y + outcome.VerifiedRect.Height / 2f);
                    if (IsQuickRectSafelyClickableAfterPostZoom(
                            mapName,
                            outcome.VerifiedRect,
                            rectCenter,
                            targetX,
                            targetY,
                            currentZoom,
                            clickMaxZoom,
                            country,
                            currentOcclusions))
                    {
                        currentCenter = rectCenter;
                        verifiedRect = outcome.VerifiedRect;
                        _logger.LogDebug("[GeminiDrag] 刹车定位兼得Rect命中可点击区，直接跳出并免重复精定位");
                        break;
                    }
                }
                else
                {
                    double remDx1080 = _effectiveMapScaleFactor * (targetX - currentCenter.X) / effCurrentZoom;
                    double remDy1080 = _effectiveMapScaleFactor * (targetY - currentCenter.Y) / effCurrentZoom;
                    double remDist1080 = Math.Sqrt(remDx1080 * remDx1080 + remDy1080 * remDy1080);

                    if ((outcome.Ratio < 0.48 && outcome.Cosine > 0.30)
                        || (!isTeyvatMap && remDist1080 < 980))
                    {
                        Rect quickRect = TryGetBigMapRectQuick(mapName, currentCenter, currentZoom, out currentOcclusions);
                        if (quickRect != default)
                        {
                            var quickCenter = new Point2f(
                                quickRect.X + quickRect.Width / 2f,
                                quickRect.Y + quickRect.Height / 2f);
                            if (outcome.Ratio < 0.48)
                            {
                                currentCenter = quickCenter;
                            }

                            if (IsQuickRectSafelyClickableAfterPostZoom(
                                    mapName,
                                    quickRect,
                                    quickCenter,
                                    targetX,
                                    targetY,
                                    currentZoom,
                                    clickMaxZoom,
                                    country,
                                    currentOcclusions))
                            {
                                currentCenter = quickCenter;
                                verifiedRect = quickRect;
                                _logger.LogDebug("[GeminiDrag] 边界视口直检命中可点击区，提前结束拖动(map={Map})", mapName);
                                break;
                            }
                        }
                    }
                }
            }
            catch (MapPositionNotRecognizedException ex)
            {
                currentOcclusions = null;
                anomalyStreak++;
                totalAnomalyCount++;
                deadReckonStreak = 0;
                _logger.LogDebug("[GeminiDrag] 拖动后识别异常(连续{Streak}/累计{Total}): {Msg}", anomalyStreak, totalAnomalyCount, ex.Message);

                if (totalAnomalyCount >= 3)
                {
                    throw new RetryException("多次拖动定位异常，重新传送");
                }

                if (!isTeyvatMap)
                {
                    Rect quickRect = TryGetBigMapRectQuick(mapName, currentCenter, currentZoom, out currentOcclusions);
                    if (quickRect != default)
                    {
                        var quickCenter = new Point2f(
                            quickRect.X + quickRect.Width / 2f,
                            quickRect.Y + quickRect.Height / 2f);
                        if (IsQuickRectSafelyClickableAfterPostZoom(
                                mapName,
                                quickRect,
                                quickCenter,
                                targetX,
                                targetY,
                                currentZoom,
                                clickMaxZoom,
                                country,
                                currentOcclusions))
                        {
                            currentCenter = quickCenter;
                            verifiedRect = quickRect;
                            _logger.LogDebug("[GeminiDrag] 独立地图异常后 Rect 直检命中可点击区，跳出拖动循环");
                            break;
                        }
                    }
                }

                if (anomalyStreak == 1 && _tpConfig.MapZoomEnabled && currentZoom < (isTeyvatMap ? 5.2 : 3.8))
                {
                    // 拉远视口，让周边地形进入画面补足定位特征。
                    double recoveryZoom = isTeyvatMap
                        ? Math.Min(currentZoom < 3.8 ? 4.4 : 5.5, _settings.MaxZoomLevel)
                        : 4.4;
                    if (recoveryZoom > currentZoom + _tpConfig.PrecisionThreshold)
                    {
                        currentOcclusions = null;
                        currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, recoveryZoom, ReadCurrentZoomLevel, probe);
                        if (TryRelocateForRecovery(out bool targetSafe))
                        {
                            if (targetSafe)
                            {
                                break;
                            }

                            anomalyStreak = 0;
                            continue;
                        }
                    }
                }

                bool isDark = IsMapScreenTooDark(mapName, customThreshold: null, out double darkBrightness);
                if (isDark || totalAnomalyCount == 2)
                {
                    if (isDark && ++darkStreak > 1)
                    {
                        throw new RetryException("地图亮度过低，重新传送");
                    }

                    _logger.LogWarning(
                        isDark
                            ? $"[GeminiDrag] 识别异常且地图极暗({darkBrightness:0.0})，触发切区恢复"
                            : $"[GeminiDrag] 累计第 {totalAnomalyCount} 次拖动识别异常，强制切区恢复");
                    if (!await SwitchRecoveryAreaAsync() && TryRelocateForRecovery(out bool targetSafe) && targetSafe)
                    {
                        break;
                    }

                    anomalyStreak = 0;
                    continue;
                }

                // totalAnomalyCount == 1 且非极暗
                if (TryRelocateForRecovery(out bool recoveredTargetSafe))
                {
                    if (recoveredTargetSafe)
                    {
                        break;
                    }
                }
                else
                {
                    _logger.LogWarning("[GeminiDrag] 全图 Knn 匹配未命中，立即切区恢复至目标区域");
                    await SwitchRecoveryAreaAsync();
                }

                anomalyStreak = 0;
            }

            // 温和高阈值极暗兜底：仅在经历至少 2 轮且仍未进入安全可点区时检查，绝不打断正常跨海拖图
            if (iter >= 2
                && !IsTargetSafe()
                && IsMapScreenTooDark(mapName, customThreshold: null, out double lateDark))
            {
                if (++darkStreak > 1)
                {
                    throw new RetryException("地图亮度过低，重新传送");
                }

                _logger.LogWarning("[GeminiDrag] 多段拖动后仍处极暗区域({B:0.0})，触发切区恢复", lateDark);
                if (!await SwitchRecoveryAreaAsync())
                {
                    (currentCenter, verifiedRect, _, currentZoom) = await LocateInitialBigMapCenterWithRecoveryAsync(
                        mapName, targetX, targetY, currentZoom, updateOcclusions: UpdateOcclusions);
                }
            }
        }

        return (currentCenter, currentZoom, verifiedRect, currentOcclusions);
    }

    private bool IsMapScreenTooDark(string mapName, double? customThreshold, out double brightness)
    {
        brightness = 255.0;
        try
        {
            using var raBright = _runtime.CaptureToRectArea();
            var mean = Cv2.Mean(raBright.SrcMat);
            brightness = 0.114 * mean.Val0 + 0.587 * mean.Val1 + 0.299 * mean.Val2;
            bool isDarkAbyssMap = string.Equals(mapName, MapTypes.SeaOfBygoneEras.ToString(), StringComparison.Ordinal)
                                  || string.Equals(mapName, MapTypes.Enkanomiya.ToString(), StringComparison.Ordinal);
            double threshold = customThreshold ?? (isDarkAbyssMap ? 24.0 : 36.0);
            return brightness < threshold;
        }
        catch
        {
            return false;
        }
    }

    private bool IsQuickRectSafelyClickableAfterPostZoom(
        string mapName,
        Rect quickRect,
        Point2f quickCenter,
        double targetX,
        double targetY,
        double currentZoom,
        double clickMaxZoom,
        string? country,
        DynamicBigMapOcclusions? currentOcclusions)
    {
        if (!quickRect.Contains(targetX, targetY))
        {
            return false;
        }

        var (clickX, clickY) = ConvertToGameRegionPosition(mapName, quickRect, targetX, targetY);
        if (!TeleportClickSafeZone.IsSafelyClickable(
                clickX,
                clickY,
                _zoomOutMax1080PRatio,
                TeleportClickSafeZone.DragEarlyStopScreenEdgeMargin,
                TeleportClickSafeZone.DragEarlyStopUiDangerMargin,
                country))
        {
            return false;
        }

        if (!IsClickOcclusionClear1080(NormalizeClick1080((clickX, clickY)), ref currentOcclusions, captureIfMissing: false))
        {
            return false;
        }

        if (_tpConfig.MapZoomEnabled && currentZoom > clickMaxZoom + _tpConfig.PrecisionThreshold)
        {
            return IsPredictedPointSafelyClickable(targetX, targetY, mapName, quickCenter, currentZoom, clickMaxZoom, country,
                dynamicOcclusions: currentOcclusions, requireDynamicSnapshot: true);
        }

        return true;
    }

    private bool IsPredictedPointSafelyClickable(
        double targetX,
        double targetY,
        string mapName,
        Point2f currentCenter,
        double currentZoom,
        double clickMaxZoom,
        string? country,
        double? screenEdgeMargin = null,
        double? uiDangerMargin = null,
        DynamicBigMapOcclusions? dynamicOcclusions = null,
        bool requireDynamicSnapshot = false)
    {
        double effZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
        double effClickZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, clickMaxZoom);
        if (effZoom <= 0 || !double.IsFinite(effZoom))
        {
            return false;
        }

        double postZoomScale = _tpConfig.MapZoomEnabled
                               && currentZoom > clickMaxZoom + _tpConfig.PrecisionThreshold
                               && effClickZoom > 0
            ? Math.Max(1.0, effZoom / effClickZoom)
            : 1.0;

        var (sx, sy) = TeleportClickSafeZone.PredictScreenPoint1080(
            targetX,
            targetY,
            currentCenter.X,
            currentCenter.Y,
            _effectiveMapScaleFactor,
            currentZoom,
            mapName);

        double finalX = 960.0 + (sx - 960.0) * postZoomScale;
        double finalY = 540.0 + (sy - 540.0) * postZoomScale;
        double edgeMargin = screenEdgeMargin ?? TeleportClickSafeZone.DragEarlyStopScreenEdgeMargin;
        double uiMargin = uiDangerMargin ?? TeleportClickSafeZone.DragEarlyStopUiDangerMargin;
        return TeleportClickSafeZone.IsSafelyClickable(finalX, finalY, 1.0, edgeMargin, uiMargin, country)
            && (!requireDynamicSnapshot || IsClickOcclusionClear1080((finalX, finalY), ref dynamicOcclusions, captureIfMissing: false));
    }

    #endregion

    #region 定位与先验调度

    private bool TryLocateNonTeyvatRectWithLearnedPrior(
        string mapName,
        double targetX,
        double targetY,
        double currentZoom,
        out Rect rectGenshin,
        out string source,
        Action<DynamicBigMapOcclusions?> updateOcclusions)
    {
        rectGenshin = default;
        source = string.Empty;

        try
        {
            using var ra = _runtime.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                return false;
            }

            updateOcclusions(BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat));
            var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
            if (scene is not SceneBaseMap sb)
            {
                return false;
            }

            Rect rectImg = default;
            if (LearnedSwitchCenters.TryGetValue(mapName, out var learned))
            {
                rectImg = BigMapRegionMatcher.TryNonTeyvatLocalRect(sb, ra.CacheGreyMat, learned, 450, currentZoom);
                if (rectImg != default)
                {
                    source = "L2_BigMapLocal_LearnedSwitch";
                }
            }

            if (rectImg == default)
            {
                var targetPt = new Point2f((float)targetX, (float)targetY);
                rectImg = BigMapRegionMatcher.TryNonTeyvatLocalRect(sb, ra.CacheGreyMat, targetPt, 500, currentZoom);
                if (rectImg != default)
                {
                    source = "L2_BigMapLocal_Target";
                }
            }

            if (rectImg == default)
            {
                rectImg = BigMapRegionMatcher.TryNonTeyvatFullKnnRect(sb, ra.CacheGreyMat);
                if (rectImg != default)
                {
                    source = "L3_BigMapFullRect";
                }
            }

            if (rectImg == default && sb is SeaOfBygoneErasMap)
            {
                rectImg = sb.GetBigMapRect(ra.CacheGreyMat);
                if (rectImg != default)
                {
                    source = "L3_SeaOfBygoneErasNative";
                }
            }

            if (rectImg == default)
            {
                return false;
            }

            if ((source is "L3_BigMapFullRect" or "L3_SeaOfBygoneErasNative")
                && !ValidateFullBigMapRect(rectImg, mapName, sb, ra.Width, ra.Height, currentZoom,
                    priorCenter: null, maxCenterDistGenshin: null))
            {
                return false;
            }

            var converted = sb.ConvertImageCoordinatesToGenshinMapCoordinates(rectImg);
            if (converted is not { Width: > 0, Height: > 0 } res)
            {
                return false;
            }

            rectGenshin = res;
            LearnedSwitchCenters[mapName] = new Point2f(res.X + res.Width / 2f, res.Y + res.Height / 2f);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void LogBottomRightAreaRead(BottomRightAreaResult area, string targetMap)
    {
        if (area.OcrPath == "SkipCulture")
        {
            return;
        }

        LogLevel level = _settings.DebugProbeMode ? LogLevel.Information : LogLevel.Debug;
        if (area.Kind == BottomRightAreaKind.MatchedKnownArea)
        {
            string priorText = area.PriorCenter is Point2f c
                ? $"({c.X:0},{c.Y:0},r={area.PriorRadius:0})"
                : "-";
            _logger.Log(
                level,
                "[GeminiArea] OCR原始={Raw} -> 地区={Area} 地图={Map} 目标={TargetMap} 匹配={Mode} 通道={Path} 先验={Prior} 耗时={Ms:0}ms",
                area.RawText ?? string.Empty,
                area.AreaName,
                area.MapName,
                targetMap,
                area.MatchMode ?? "-",
                area.OcrPath ?? "-",
                priorText,
                area.ElapsedMs);
        }
        else
        {
            _logger.Log(
                level,
                "[GeminiArea] OCR原始={Raw} -> 状态={Kind} 地区={Area} 目标={TargetMap} 匹配={Mode} 通道={Path} 耗时={Ms:0}ms",
                area.RawText ?? string.Empty,
                area.Kind,
                area.AreaName ?? "-",
                targetMap,
                area.MatchMode ?? "-",
                area.OcrPath ?? "-",
                area.ElapsedMs);
        }
    }

    private async Task<(Point2f Center, Rect? VerifiedRect, string Source, double ZoomAfter)> LocateInitialBigMapCenterWithRecoveryAsync(
        string mapName,
        double targetX,
        double targetY,
        double currentZoom,
        Point2f? areaPriorCenter = null,
        double areaPriorRadius = 0,
        bool skipNavPrior = false,
        Action<DynamicBigMapOcclusions?>? updateOcclusions = null)
    {
        var totalSw = Stopwatch.StartNew();
        var trace = new List<string>(6);

        void LogLocateSummary(string source, double zoomUsed)
        {
            double elapsedMs = totalSw.Elapsed.TotalMilliseconds;
            bool highlight = _settings.DebugProbeMode
                && (elapsedMs >= 200d
                    || source.StartsWith("L3_", StringComparison.Ordinal)
                    || string.Equals(source, "L2_BigMapLocal_Target", StringComparison.Ordinal));
            _logger.Log(
                highlight ? LogLevel.Information : LogLevel.Debug,
                "[GeminiLocate] map={Map} zoom={Zoom:0.00} result={Source} total={Ms:0}ms steps={Steps}",
                mapName,
                zoomUsed,
                source,
                elapsedMs,
                string.Join(" -> ", trace));
        }

        (Point2f Center, Rect? VerifiedRect, string Source)? TryLocateStandard(double zoomForLocal)
        {
            // L2a：新鲜导航先验（<= 5000ms）作局部搜索
            var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
            if (!skipNavPrior
                && NavigationPositionCache.TryGetNavImagePrior(5_000, out var navImg, out _)
                && scene is SceneBaseMap sbNav)
            {
                var navGenshin = sbNav.ConvertImageCoordinatesToGenshinMapCoordinates(navImg);
                if (navGenshin is Point2f gpNav)
                {
                    var sw = Stopwatch.StartNew();
                    var pNav = TryLocateCenterLocal(mapName, gpNav, radiusGenshin: 250, zoomForLocal, out var navRect, out string navReason,
                        updateOcclusions: updateOcclusions);
                    if (pNav is Point2f hitNav)
                    {
                        trace.Add($"NavPrior:hit({sw.ElapsedMilliseconds}ms)");
                        return (hitNav, navRect, "L2_BigMapLocal_NavPrior");
                    }

                    trace.Add($"NavPrior:miss({navReason},{sw.ElapsedMilliseconds}ms)");
                }
            }

            // L2b：用首帧识别的地区范围作局部 SIFT 搜索。
            if (areaPriorCenter is Point2f areaCenter)
            {
                var sw = Stopwatch.StartNew();
                if (TryLocateCenterLocal(mapName, areaCenter, areaPriorRadius, zoomForLocal, out var areaRect, out string areaReason,
                        updateOcclusions: updateOcclusions) is Point2f hitArea)
                {
                    trace.Add($"AreaPrior(r={areaPriorRadius:0}):hit({sw.ElapsedMilliseconds}ms)");
                    return (hitArea, areaRect, "L2_BigMapLocal_AreaPrior");
                }

                trace.Add($"AreaPrior(r={areaPriorRadius:0}):miss({areaReason},{sw.ElapsedMilliseconds}ms)");
            }
            else
            {
                trace.Add("AreaPrior:skip");
            }

            // L2c：目标坐标周边（半径 500）
            var swTarget = Stopwatch.StartNew();
            var pTarget = TryLocateCenterLocal(
                mapName, new Point2f((float)targetX, (float)targetY), radiusGenshin: 500, zoomForLocal, out var targetRect, out string targetReason,
                updateOcclusions: updateOcclusions);
            if (pTarget is Point2f hitTarget)
            {
                trace.Add($"Target(r=500):hit({swTarget.ElapsedMilliseconds}ms)");
                return (hitTarget, targetRect, "L2_BigMapLocal_Target");
            }

            trace.Add($"Target(r=500):miss({targetReason},{swTarget.ElapsedMilliseconds}ms)");

            // L3：全图盲搜
            var swFull = Stopwatch.StartNew();
            var full = TryLocateCenterFull(mapName, zoomForLocal, out var fullRect, updateOcclusions: updateOcclusions);
            if (full is Point2f hitFull)
            {
                trace.Add($"Full:hit({swFull.ElapsedMilliseconds}ms)");
                return (hitFull, fullRect, "L3_BigMapFull");
            }

            trace.Add($"Full:miss({swFull.ElapsedMilliseconds}ms)");
            return null;
        }

        if (TryLocateStandard(currentZoom) is { } hit)
        {
            LogLocateSummary(hit.Source, currentZoom);
            return (hit.Center, hit.VerifiedRect, hit.Source, currentZoom);
        }

        double zoomNow = currentZoom;
        if (await EnsureBigMapOpenAsync(mapName, "初始定位失败自救"))
        {
            trace.Add("ReopenBigMap");
            updateOcclusions?.Invoke(null);
            zoomNow = ReadCurrentZoomLevel();
            if (TryLocateStandard(zoomNow) is { } hitAfterReopen)
            {
                LogLocateSummary(hitAfterReopen.Source, zoomNow);
                return (hitAfterReopen.Center, hitAfterReopen.VerifiedRect, hitAfterReopen.Source, zoomNow);
            }
        }

        // 自救 1：缩放到最佳识别档（4.4 / 霜月 3.6）重试全图
        double recZoom = GetDisplayTpPointZoomLevel(mapName);
        if (Math.Abs(zoomNow - recZoom) > 0.3 && IsCurrentlyInBigMapUi())
        {
            var swRecZoom = Stopwatch.StartNew();
            updateOcclusions?.Invoke(null);
            zoomNow = await _zoomExecutor.AdjustZoomAsync(zoomNow, recZoom, ReadCurrentZoomLevel);
            await PreciseDelayHelper.DelayAsync(_runtime, 140, _ct);
            if (IsCurrentlyInBigMapUi() && TryLocateCenterFull(mapName, zoomNow, out var rectAfterZoom,
                    updateOcclusions: updateOcclusions) is Point2f hitAfterZoom)
            {
                trace.Add($"RecZoom({recZoom:0.0}):hit({swRecZoom.ElapsedMilliseconds}ms)");
                LogLocateSummary("L3_RecoveryZoom", zoomNow);
                return (hitAfterZoom, rectAfterZoom, "L3_RecoveryZoom", zoomNow);
            }

            trace.Add($"RecZoom({recZoom:0.0}):miss({swRecZoom.ElapsedMilliseconds}ms)");
        }

        // 自救 2：强制切换到目标区域再定位
        if (await EnsureBigMapOpenAsync(mapName, "强制切区自救"))
        {
            trace.Add("ReopenBeforeSwitch");
            updateOcclusions?.Invoke(null);
            zoomNow = ReadCurrentZoomLevel();
            if (TryLocateStandard(zoomNow) is { } hitBeforeSwitch)
            {
                LogLocateSummary(hitBeforeSwitch.Source, zoomNow);
                return (hitBeforeSwitch.Center, hitBeforeSwitch.VerifiedRect, hitBeforeSwitch.Source, zoomNow);
            }
        }

        var swSwitch = Stopwatch.StartNew();
        updateOcclusions?.Invoke(null);
        var (jumpedCenter, afterSwitchZoom) = await ForceJumpToTargetAreaAsync(targetX, targetY, mapName, probe: null, zoomNow);
        Rect? rectAfterSwitch = null;
        var afterSwitch = jumpedCenter is Point2f jc
            ? TryLocateCenterLocal(mapName, jc, radiusGenshin: 350, afterSwitchZoom, out rectAfterSwitch, out _,
                updateOcclusions: updateOcclusions)
            : null;
        afterSwitch ??= TryLocateCenterFull(mapName, afterSwitchZoom, out rectAfterSwitch, updateOcclusions: updateOcclusions) ?? jumpedCenter;
        if (afterSwitch is Point2f hitAfterSwitch)
        {
            trace.Add($"RecSwitch:hit({swSwitch.ElapsedMilliseconds}ms)");
            LogLocateSummary("L3_RecoverySwitch", afterSwitchZoom);
            return (hitAfterSwitch, rectAfterSwitch, "L3_RecoverySwitch", afterSwitchZoom);
        }

        trace.Add($"RecSwitch:fail({swSwitch.ElapsedMilliseconds}ms)");
        LogLocateSummary("Failed", afterSwitchZoom);
        throw new MapPositionNotRecognizedException("大地图初始位置定位与脱困均失败");
    }

    private DragLocateResult LocateCenterForDrag(
        string mapName,
        Point2f priorCenter,
        double priorRadius,
        double currentZoom,
        double strictOneNnMaxDist,
        bool allowDeadReckon,
        bool preferRect)
    {
        return TryLocateBigMapCenterCore(
            mapName,
            priorCenter,
            priorRadius,
            currentZoom,
            strictOneNnMaxDist,
            allowDeadReckon,
            preferRect,
            throwIfNotFound: false);
    }

    private DragLocateResult LocateBigMapCenter(string mapName, Point2f? priorCenter, double priorRadius, double currentZoom = 4.4)
    {
        return TryLocateBigMapCenterCore(
            mapName,
            priorCenter,
            priorRadius,
            currentZoom,
            strictOneNnMaxDist: null,
            allowDeadReckon: false,
            preferRect: false,
            throwIfNotFound: true);
    }

    private DragLocateResult TryLocateBigMapCenterCore(
        string mapName,
        Point2f? priorCenter,
        double priorRadius,
        double currentZoom,
        double? strictOneNnMaxDist,
        bool allowDeadReckon,
        bool preferRect,
        bool throwIfNotFound)
    {
        Point2f imgPos = default;
        DynamicBigMapOcclusions? occlusions = null;
        bool inMapUi = false;
        bool isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
        const int maxAttempts = 2;
        const int waitMs = 40;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            using var ra = _runtime.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            occlusions = null;
            if (scaleBtn.IsExist())
            {
                inMapUi = true;
                occlusions = BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat);
                try
                {
                    var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
                    if (priorCenter is Point2f pc && priorRadius > 0 && scene is SceneBaseMap sb)
                    {
                        if (preferRect)
                        {
                            double rectRadius = Math.Max(priorRadius, 600);
                            Rect rectRaw = isTeyvat
                                ? BigMapRegionMatcher.GetBigMapRectInRange(sb, ra.CacheGreyMat, pc, rectRadius, currentZoom)
                                : BigMapRegionMatcher.TryNonTeyvatLocalRect(sb, ra.CacheGreyMat, pc, rectRadius, currentZoom);
                            if (rectRaw != default)
                            {
                                int s = isTeyvat ? TeyvatMap.BigMap256ScaleTo2048 : 1;
                                var scaled = isTeyvat
                                    ? new Rect(rectRaw.X * s, rectRaw.Y * s, rectRaw.Width * s, rectRaw.Height * s)
                                    : rectRaw;
                                var converted = sb.ConvertImageCoordinatesToGenshinMapCoordinates(scaled);
                                if (converted is { Width: > 0, Height: > 0 } rectGenshin)
                                {
                                    var rectCenter = new Point2f(
                                        rectGenshin.X + rectGenshin.Width / 2f,
                                        rectGenshin.Y + rectGenshin.Height / 2f);
                                    if (Distance(rectCenter, pc) <= rectRadius * 1.25)
                                    {
                                        return new DragLocateResult(true, rectCenter, UsedDeadReckon: false, VerifiedRect: rectGenshin, Occlusions: occlusions);
                                    }
                                }
                            }
                        }

                        if (isTeyvat)
                        {
                            var local256 = BigMapRegionMatcher.GetBigMapPositionInRange(
                                sb,
                                ra.CacheGreyMat,
                                pc,
                                priorRadius,
                                currentZoom,
                                allowOneNnFallback: true,
                                out bool usedOneNn).Center;
                            if (!local256.IsEmpty())
                            {
                                var g = ToGenshinFrom256(sb, local256);
                                double maxDist = usedOneNn && strictOneNnMaxDist.HasValue
                                    ? Math.Min(priorRadius, strictOneNnMaxDist.Value)
                                    : priorRadius;
                                if (g is Point2f gp && Distance(gp, pc) <= maxDist)
                                {
                                    imgPos = local256;
                                }
                            }
                        }
                        else
                        {
                            imgPos = BigMapRegionMatcher.TryNonTeyvatLocalPosition(sb, ra.CacheGreyMat, pc, priorRadius, currentZoom).Center;
                        }
                    }

                    // 全图 Knn 仅在末次尝试执行最多 1 次，避免卡暗帧连续空转 6 次
                    if (imgPos.IsEmpty() && !allowDeadReckon && attempt == maxAttempts - 1)
                    {
                        if (isTeyvat && scene is SceneBaseMap sbTeyvatFull)
                        {
                            imgPos = BigMapRegionMatcher.TryTeyvatFullKnnPosition(sbTeyvatFull, ra.CacheGreyMat).Center;
                        }
                        else if (!isTeyvat && scene is SceneBaseMap sbFull)
                        {
                            imgPos = BigMapRegionMatcher.TryNonTeyvatFullKnnPosition(sbFull, ra.CacheGreyMat).Center;
                        }

                        if (imgPos.IsEmpty() && ((!isTeyvat && priorCenter is null) || scene is SeaOfBygoneErasMap))
                        {
                            imgPos = scene.GetBigMapPosition(ra.CacheGreyMat);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (throwIfNotFound)
                    {
                        throw new MapPositionNotRecognizedException("大地图特征点匹配异常：" + ex.Message, ex);
                    }

                    return new DragLocateResult(false, default, false, Occlusions: occlusions);
                }

                if (!imgPos.IsEmpty())
                {
                    break;
                }
            }

            if (attempt + 1 < maxAttempts)
            {
                Thread.Sleep(waitMs);
            }
        }

        if (!inMapUi)
        {
            throw new InvalidOperationException("当前不在地图界面");
        }

        if (imgPos.IsEmpty())
        {
            if (allowDeadReckon && priorCenter is Point2f fallbackPrior)
            {
                return new DragLocateResult(true, fallbackPrior, UsedDeadReckon: true, Occlusions: occlusions);
            }

            if (throwIfNotFound)
            {
                throw new MapPositionNotRecognizedException("大地图特征点匹配识别位置失败");
            }

            return new DragLocateResult(false, default, false, Occlusions: occlusions);
        }

        var mapObj = MapManager.GetMap(mapName, _mapMatchingMethod);
        if (isTeyvat)
        {
            imgPos = new Point2f(imgPos.X * TeyvatMap.BigMap256ScaleTo2048, imgPos.Y * TeyvatMap.BigMap256ScaleTo2048);
        }

        var genshin = mapObj.ConvertImageCoordinatesToGenshinMapCoordinates(imgPos);
        if (!genshin.HasValue)
        {
            if (throwIfNotFound)
            {
                throw new MapPositionNotRecognizedException("大地图特征点坐标转换失败");
            }

            return new DragLocateResult(false, default, false, Occlusions: occlusions);
        }

        return new DragLocateResult(true, genshin.Value, UsedDeadReckon: false, Occlusions: occlusions);
    }

    private Point2f? TryLocateCenterLocal(
        string mapName, Point2f centerGenshin, double radiusGenshin, double currentZoom,
        Action<DynamicBigMapOcclusions?> updateOcclusions)
        => TryLocateCenterLocal(mapName, centerGenshin, radiusGenshin, currentZoom, out _, out _, false, updateOcclusions);

    private Point2f? TryLocateCenterLocal(
        string mapName,
        Point2f centerGenshin,
        double radiusGenshin,
        double currentZoom,
        out Rect? verifiedRect,
        out string failReason,
        bool includeRect = true,
        Action<DynamicBigMapOcclusions?>? updateOcclusions = null)
    {
        verifiedRect = null;
        failReason = "ok";
        try
        {
            using var ra = _runtime.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                failReason = "notInBigMap";
                updateOcclusions?.Invoke(null);
                return null;
            }

            updateOcclusions?.Invoke(BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat));
            var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
            if (scene is not SceneBaseMap sb)
            {
                failReason = "noScene";
                return null;
            }

            bool isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            var (pos, rect) = isTeyvat
                ? BigMapRegionMatcher.GetBigMapPositionInRange(
                    sb, ra.CacheGreyMat, centerGenshin, radiusGenshin, currentZoom, allowOneNnFallback: false, out _, includeRect)
                : BigMapRegionMatcher.TryNonTeyvatLocalPosition(sb, ra.CacheGreyMat, centerGenshin, radiusGenshin, currentZoom, includeRect);
            if (pos.IsEmpty())
            {
                failReason = "siftEmpty";
                return null;
            }

            var g = isTeyvat ? ToGenshinFrom256(sb, pos) : sb.ConvertImageCoordinatesToGenshinMapCoordinates(pos);
            if (g is not Point2f gp)
            {
                failReason = "convNull";
                return null;
            }

            // 局部 SIFT 按缩放扩大取样窗口，距离校验也使用同一范围。
            double fetchRadius = BigMapRegionMatcher.GetLocalPositionFetchRadius(sb, currentZoom);
            double acceptRadius = Math.Max(radiusGenshin, fetchRadius) * 1.15;
            double d = Distance(gp, centerGenshin);
            if (d <= acceptRadius)
            {
                if (rect != default && BigMapRegionMatcher.IsLocalRectValid(
                        rect, sb, new Size(ra.Width, ra.Height), centerGenshin,
                        BigMapRegionMatcher.GetLocalRectRadius(sb, radiusGenshin, currentZoom), isTeyvat))
                {
                    verifiedRect = ToGenshinRect(sb, rect, isTeyvat);
                }

                return gp;
            }

            failReason = $"outOfRadius(d={d:0}>r={acceptRadius:0})";
            return null;
        }
        catch
        {
            failReason = "exception";
            return null;
        }
    }

    private int? EstimateTeyvatViewportKeyPoints(Point2f center, double zoom)
    {
        try
        {
            var teyvat = MapManager.GetMap(MapTypes.Teyvat, _mapMatchingMethod) as SceneBaseMap;
            return BigMapRegionMatcher.TryCountTeyvatViewportKeyPoints(teyvat, center, zoom, _effectiveMapScaleFactor, out int count)
                ? count
                : null;
        }
        catch
        {
            return null;
        }
    }

    private Point2f? TryLocateCenterFull(
        string mapName, double currentZoom, out Rect? verifiedRect, bool includeRect = true,
        Action<DynamicBigMapOcclusions?>? updateOcclusions = null)
    {
        verifiedRect = null;
        try
        {
            using var ra = _runtime.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                updateOcclusions?.Invoke(null);
                return null;
            }

            updateOcclusions?.Invoke(BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat));
            if (MapManager.GetMap(mapName, _mapMatchingMethod) is not SceneBaseMap scene)
            {
                return null;
            }

            bool isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            var (p, rect) = isTeyvat
                ? BigMapRegionMatcher.TryTeyvatFullKnnPosition(scene, ra.CacheGreyMat, includeRect)
                : BigMapRegionMatcher.TryNonTeyvatFullKnnPosition(scene, ra.CacheGreyMat, includeRect);
            if (p.IsEmpty() && !isTeyvat && scene is SeaOfBygoneErasMap)
            {
                p = scene.GetBigMapPosition(ra.CacheGreyMat);
            }

            if (p.IsEmpty())
            {
                return null;
            }

            var center = isTeyvat ? ToGenshinFrom256(scene, p) : scene.ConvertImageCoordinatesToGenshinMapCoordinates(p);
            if (center.HasValue && rect != default
                && ValidateFullBigMapRect(rect, mapName, scene, ra.Width, ra.Height, currentZoom,
                    priorCenter: center, maxCenterDistGenshin: GetFullRectMaxCenterDistance(mapName, ra.Width, currentZoom)))
            {
                verifiedRect = ToGenshinRect(scene, rect, isTeyvat);
            }

            return center;
        }
        catch
        {
            return null;
        }
    }

    private Rect TryGetBigMapRectQuick(string mapName, Point2f? priorCenter, double currentZoom, out DynamicBigMapOcclusions? occlusions)
    {
        occlusions = null;
        try
        {
            using var ra = _runtime.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                return default;
            }

            occlusions = BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat);
            bool isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
            Rect rect = default;

            if (priorCenter is Point2f pc && scene is SceneBaseMap sb)
            {
                rect = isTeyvat
                    ? BigMapRegionMatcher.GetBigMapRectInRange(sb, ra.CacheGreyMat, pc, 600, currentZoom)
                    : BigMapRegionMatcher.TryNonTeyvatLocalRect(sb, ra.CacheGreyMat, pc, 600, currentZoom);
            }

            if (rect == default)
            {
                var sbFull = scene as SceneBaseMap;
                if (!isTeyvat && sbFull is not null)
                {
                    rect = BigMapRegionMatcher.TryNonTeyvatFullKnnRect(sbFull, ra.CacheGreyMat);
                }

                if (rect == default)
                {
                    rect = scene.GetBigMapRect(ra.CacheGreyMat);
                }

                double? maxCenterDist = priorCenter.HasValue ? GetFullRectMaxCenterDistance(mapName, ra.Width, currentZoom) : null;
                if (!ValidateFullBigMapRect(rect, mapName, sbFull, ra.Width, ra.Height, currentZoom, priorCenter, maxCenterDist))
                {
                    return default;
                }
            }

            return ToGenshinRect(scene, rect, isTeyvat) ?? default;
        }
        catch
        {
            return default;
        }
    }

    private bool ValidateFullBigMapRect(
        Rect rawRect,
        string mapName,
        SceneBaseMap? scene,
        int captureWidth,
        int captureHeight,
        double zoomForCheck,
        Point2f? priorCenter,
        double? maxCenterDistGenshin)
    {
        return scene is not null && BigMapRegionMatcher.IsBigMapRectPlausible(
            rawRect,
            string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal),
            captureWidth,
            captureHeight,
            _zoomOutMax1080PRatio,
            zoomForCheck,
            _effectiveMapScaleFactor,
            scene,
            priorCenter,
            maxCenterDistGenshin ?? 0);
    }

    private double GetFullRectMaxCenterDistance(string mapName, int captureWidth, double zoom)
    {
        double expectedWorldWidth = 2000.0;
        if ((string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal)
             || string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal))
            && double.IsFinite(zoom) && zoom > 0 && _effectiveMapScaleFactor > 0)
        {
            double effectiveZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, zoom);
            expectedWorldWidth = captureWidth / _zoomOutMax1080PRatio * effectiveZoom / _effectiveMapScaleFactor;
        }

        return Math.Max(2400.0, expectedWorldWidth * 1.5);
    }

    private Rect GetBigMapRectInternal(
        string mapName, Point2f? priorCenter, double currentZoom, out DynamicBigMapOcclusions? occlusions)
    {
        var rectSw = Stopwatch.StartNew();
        Rect rect = default;
        DynamicBigMapOcclusions? frameOcclusions = null;
        bool layerSwitchedOnce = false;
        bool zoomChangedForRecover = false;
        double savedZoomLevel = 0;
        bool isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);

        NewRetry.Do(() =>
        {
            using var ra = _runtime.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                throw new RetryException(BigMapUiMissingMessage);
            }

            bool localRectHit = false;
            double effectiveZoomCheck = currentZoom;
            try
            {
                var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
                if (!zoomChangedForRecover && priorCenter is Point2f pc && scene is SceneBaseMap sb)
                {
                    rect = isTeyvat
                        ? BigMapRegionMatcher.GetBigMapRectInRange(sb, ra.CacheGreyMat, pc, 600, currentZoom)
                        : BigMapRegionMatcher.TryNonTeyvatLocalRect(sb, ra.CacheGreyMat, pc, 600, currentZoom);
                    localRectHit = rect != default;
                }

                if (rect == default && !isTeyvat && scene is SceneBaseMap sbFull)
                {
                    rect = BigMapRegionMatcher.TryNonTeyvatFullKnnRect(sbFull, ra.CacheGreyMat);
                }

                if (rect == default)
                {
                    rect = scene.GetBigMapRect(ra.CacheGreyMat);
                }

                if (!localRectHit && rect != default)
                {
                    if (zoomChangedForRecover || !double.IsFinite(currentZoom))
                    {
                        effectiveZoomCheck = TryGetBigMapZoomLevel(ra) ?? currentZoom;
                    }

                    double? maxCenterDist = priorCenter.HasValue
                        ? GetFullRectMaxCenterDistance(mapName, ra.Width, effectiveZoomCheck) * (zoomChangedForRecover ? 1.5 : 1.0)
                        : null;
                    if (!ValidateFullBigMapRect(rect, mapName, scene as SceneBaseMap, ra.Width, ra.Height, effectiveZoomCheck, priorCenter, maxCenterDist))
                    {
                        _logger.LogDebug("[GeminiRect] 拦截异常全图Rect(zoom={Z:0.00})，转入恢复流程", effectiveZoomCheck);
                        rect = default;
                    }
                }
            }
            catch
            {
                rect = default;
            }

            if (rect != default)
            {
                frameOcclusions = BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat);
                double elapsedMs = rectSw.Elapsed.TotalMilliseconds;
                bool slowOrRecover = _settings.DebugProbeMode && (zoomChangedForRecover || (!localRectHit && elapsedMs >= 200d));
                LogLevel level = slowOrRecover ? LogLevel.Information : LogLevel.Debug;
                string source = localRectHit ? "local" : "full";
                if (zoomChangedForRecover)
                {
                    _logger.Log(level, "[GeminiRect] source={Src} zoom={Z:0.00} ms={Ms:0} (recoverZoom)", source, effectiveZoomCheck, elapsedMs);
                }
                else
                {
                    _logger.Log(level, "[GeminiRect] source={Src} zoom={Z:0.00} ms={Ms:0}", source, effectiveZoomCheck, elapsedMs);
                }
            }
            else
            {
                if (!layerSwitchedOnce)
                {
                    using var raUnder = _runtime.CaptureToRectArea();
                    if (IsBigMapUndergroundViaAssets(raUnder))
                    {
                        using var raSw = _runtime.CaptureToRectArea();
                        raSw.Find(_assets.MapUndergroundToGroundButtonRo, rg =>
                        {
                            FastInputHelper.FastClickRegionAsync(_runtime, rg, _delays.ClickPreDownMs, _delays.ClickHoldMs, _ct).GetAwaiter().GetResult();
                        });
                        layerSwitchedOnce = true;
                        _runtime.Sleep(_delays.UndergroundToGroundDelayMs);
                    }
                }

                using var raZoom = _runtime.CaptureToRectArea();
                if (!IsInBigMapUiViaAssets(raZoom))
                {
                    throw new RetryException(BigMapUiMissingMessage);
                }

                double zoomNow = GetBigMapZoomLevel(raZoom);
                double recoverZoom = zoomNow < 5.0 ? 5.5 : 4.4;
                if (!zoomChangedForRecover && Math.Abs(zoomNow - recoverZoom) > _tpConfig.PrecisionThreshold)
                {
                    savedZoomLevel = zoomNow;
                    zoomChangedForRecover = true;
                    _zoomExecutor.AdjustBySliderAsync(zoomNow, recoverZoom, ReadCurrentZoomLevel).GetAwaiter().GetResult();
                    _runtime.Sleep(150);
                }

                throw new RetryException("识别大地图位置失败");
            }
        }, TimeSpan.FromMilliseconds(50), 5);

        if (zoomChangedForRecover && savedZoomLevel > 0)
        {
            try
            {
                using var raNow = _runtime.CaptureToRectArea();
                if (!IsInBigMapUiViaAssets(raNow))
                {
                    throw new RetryException(BigMapUiMissingMessage);
                }

                double zoomNow = GetBigMapZoomLevel(raNow);
                double targetZoom = GetDisplayTpPointZoomLevel(mapName);
                if (Math.Abs(zoomNow - targetZoom) > _tpConfig.PrecisionThreshold)
                {
                    var rectOn55 = rect;
                    rect = default;
                    frameOcclusions = null;
                    _zoomExecutor.AdjustZoomAsync(zoomNow, targetZoom, ReadCurrentZoomLevel).GetAwaiter().GetResult();

                    try
                    {
                        using var raRedo = _runtime.CaptureToRectArea();
                        using var mapScaleRedo = raRedo.Find(_assets.MapScaleButtonRo);
                        if (mapScaleRedo.IsExist())
                        {
                            var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
                            var centerFrom55 = ConvertRectToGenshin(mapName, rectOn55);
                            Rect redoRect = default;
                            if (centerFrom55 is Point2f center && scene is SceneBaseMap sbRedo)
                            {
                                redoRect = isTeyvat
                                    ? BigMapRegionMatcher.GetBigMapRectInRange(sbRedo, raRedo.CacheGreyMat, center, 600, targetZoom)
                                    : BigMapRegionMatcher.TryNonTeyvatLocalRect(sbRedo, raRedo.CacheGreyMat, center, 600, targetZoom);
                            }

                            if (redoRect == default)
                            {
                                redoRect = scene.GetBigMapRect(raRedo.CacheGreyMat);
                                if (!ValidateFullBigMapRect(redoRect, mapName, scene as SceneBaseMap, raRedo.Width, raRedo.Height, targetZoom, centerFrom55, 2400.0))
                                {
                                    redoRect = default;
                                }
                            }

                            rect = redoRect;
                            frameOcclusions = BigMapDynamicOcclusionDetector.DetectFrame(raRedo.SrcMat);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogDebug("[GeminiRect] 复原缩放后重新识别失败: {Msg}", ex.Message);
                    }
                }
                else
                {
                    frameOcclusions = BigMapDynamicOcclusionDetector.DetectFrame(raNow.SrcMat);
                }
            }
            catch (Exception ex) when (ex is not RetryException { Message: BigMapUiMissingMessage })
            {
                _logger.LogWarning("识别后复原缩放失败：{Msg}", ex.Message);
            }
        }

        if (rect == default)
        {
            throw new RetryException("多次重试后，识别当前缩放的大地图位置失败");
        }

        if (isTeyvat)
        {
            const int s = TeyvatMap.BigMap256ScaleTo2048;
            rect = new Rect(rect.X * s, rect.Y * s, rect.Width * s, rect.Height * s);
        }

        occlusions = frameOcclusions;
        return MapManager.GetMap(mapName, _mapMatchingMethod).ConvertImageCoordinatesToGenshinMapCoordinates(rect)!.Value;
    }

    #endregion

    #region 辅助操作与界面检测

    private async Task DismissNonMapOverlaySafelyAsync()
    {
        using (var ra = _runtime.CaptureToRectArea())
        {
            if (!IsInBigMapUiViaAssets(ra))
            {
                return;
            }

            using var mapClose = ra.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", ra));
            using var whiteClose = ra.Find(_assets.MapCloseButtonWhiteRo);
            using var tpBtn = ra.Find(_assets.TeleportButtonRo);
            if (mapClose.IsExist() && !whiteClose.IsExist() && !tpBtn.IsExist())
            {
                _logger.LogDebug("[GeminiConfirm] 大地图已处于干净状态，跳过冗余 ESC 避免误关大地图");
                return;
            }
        }

        _runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
        await _confirmExecutor.WaitForMapOverlayDismissalAsync(
            100,
            Math.Max(_delays.PopupDismissAfterEscDelayMs + 150, 400),
            checkTeleportButton: true);
    }

    private bool IsCurrentlyInBigMapUi()
    {
        using var ra = _runtime.CaptureToRectArea();
        return IsInBigMapUiViaAssets(ra);
    }

    private async Task<bool> EnsureBigMapOpenAsync(string mapName, string stageReason)
    {
        if (IsCurrentlyInBigMapUi())
        {
            return false;
        }

        _logger.LogWarning("[GeminiOpen] {Reason}前检测到大地图未开启（未检测到缩放条），先重新打开大地图", stageReason);
        await OpenBigMapUiUntilAppearAsync(mapName);
        return true;
    }

    private async Task CheckInBigMapUiInternal(int retryCount, string? mapName)
    {
        if (!await TryToOpenBigMapUiAsync(retryCount, mapName))
        {
            await new ReturnMainUiTask(_runtime).Start(_ct);
            await _runtime.Delay(_delays.ReturnMainUiPostDelayMs, _ct);
            if (!await TryToOpenBigMapUiAsync(retryCount, mapName))
            {
                throw new RetryException("打开大地图失败，请检查按键绑定中「打开地图」按键设置是否和原神游戏中一致！");
            }
        }
    }

    private async Task<bool> TryToOpenBigMapUiAsync(int retryCount, string? mapName)
    {
        using (var ra1 = _runtime.CaptureToRectArea())
        {
            if (IsInBigMapUiViaAssets(ra1))
            {
                return true;
            }
        }

        const int maxPress = 16;
        int swallowProbeMs = _delays.SwallowProbeMs;
        int renderToleranceMs = _delays.GetBigMapRenderToleranceMs(retryCount) + GetExtraBigMapRenderMs(mapName);
        int pressCount = 0;

        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            _runtime.Input.Foreground.SimulateAction(GIActions.OpenMap);
            pressCount++;

            bool leftMainUi = false;
            long probeDeadline = Environment.TickCount64 + swallowProbeMs;
            while (Environment.TickCount64 < probeDeadline)
            {
                _ct.ThrowIfCancellationRequested();
                using var raP = _runtime.CaptureToRectArea();
                if (IsInBigMapUiViaAssets(raP))
                {
                    return true;
                }

                if (!Bv.IsInMainUi(raP))
                {
                    leftMainUi = true;
                    break;
                }

                await PreciseDelayHelper.DelayAsync(_runtime, 12, _ct);
            }

            if (!leftMainUi)
            {
                if (pressCount >= maxPress)
                {
                    _logger.LogWarning("按 M {PressCount} 次仍在主界面，交回上层兜底", pressCount);
                    return false;
                }

                continue;
            }

            if (await WaitForBigMapUiOrTimeoutAsync(renderToleranceMs))
            {
                return true;
            }

            using var raEnd = _runtime.CaptureToRectArea();
            if (IsInBigMapUiViaAssets(raEnd))
            {
                return true;
            }

            if (Bv.IsInMainUi(raEnd))
            {
                if (pressCount >= maxPress)
                {
                    return false;
                }

                continue;
            }

            return false;
        }
    }

    private async Task<bool> WaitForBigMapUiOrTimeoutAsync(int timeoutMs, int pollMs = 10)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = _runtime.CaptureToRectArea();
                if (IsInBigMapUiViaAssets(ra))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiOpen] OpenBigMapUi 探测异常: {Msg}", ex.Message);
            }

            await PreciseDelayHelper.DelayAsync(_runtime, pollMs, _ct);
        }

        return false;
    }

    private async Task OpenBigMapUiUntilAppearAsync(string? mapName, int timeoutMs = 12_000)
    {
        using (var raInit = _runtime.CaptureToRectArea())
        {
            if (IsInBigMapUiViaAssets(raInit))
            {
                return;
            }
        }

        _runtime.Input.ReleaseAll();
        await PreciseDelayHelper.DelayAsync(_runtime, 5, _ct);

        var sw = Stopwatch.StartNew();
        long totalDeadline = Environment.TickCount64 + _delays.GetRetryOpenTotalTimeoutMs(timeoutMs) + GetExtraBigMapRenderMs(mapName);
        int pressCount = 0;
        int escRecoveryCount = 0;
        long nonMainUiSinceTick = 0;
        bool triedMapInUnknownUi = false;

        int swallowProbeMs = _delays.SwallowProbeMs;
        int renderWaitMs = _delays.RetryOpenRenderWaitMs + GetExtraBigMapRenderMs(mapName);
        int unknownTryMapDelayMs = _delays.UnknownUiTryMapDelayMs;
        int unknownEscDelayMs = _delays.UnknownUiEscDelayMs;
        double scale = _runtime.SystemInfo.ScaleTo1080PRatio;

        void LogRetryOpenSuccessIfNeeded()
        {
            if (pressCount > 1 || escRecoveryCount > 0)
            {
                _logger.LogWarning(
                    "[GeminiOpen] 重试开图经 {PressCount} 次按 M（清障 {EscCount} 次，耗时 {Ms:0}ms）后成功进入大地图",
                    pressCount, escRecoveryCount, sw.Elapsed.TotalMilliseconds);
            }
        }

        while (Environment.TickCount64 < totalDeadline)
        {
            _ct.ThrowIfCancellationRequested();

            bool inBigMap;
            bool inMainUi;
            bool isLoading;
            using (var ra = _runtime.CaptureToRectArea())
            {
                inBigMap = IsInBigMapUiViaAssets(ra);
                inMainUi = !inBigMap && Bv.IsInMainUi(ra);
                isLoading = !inBigMap && !inMainUi && TeleportLoadingDetector.IsLoadingScreen(ra.SrcMat, scale);
            }

            if (inBigMap)
            {
                LogRetryOpenSuccessIfNeeded();
                return;
            }

            if (inMainUi)
            {
                nonMainUiSinceTick = 0;
                triedMapInUnknownUi = false;

                _runtime.Input.Foreground.SimulateAction(GIActions.OpenMap);
                pressCount++;

                bool leftMainUi = false;
                long probeDeadline = Math.Min(Environment.TickCount64 + swallowProbeMs, totalDeadline);
                while (Environment.TickCount64 < probeDeadline)
                {
                    _ct.ThrowIfCancellationRequested();
                    bool probeBigMap;
                    bool probeMainUi;
                    using (var raP = _runtime.CaptureToRectArea())
                    {
                        probeBigMap = IsInBigMapUiViaAssets(raP);
                        probeMainUi = !probeBigMap && Bv.IsInMainUi(raP);
                    }

                    if (probeBigMap)
                    {
                        LogRetryOpenSuccessIfNeeded();
                        return;
                    }

                    if (!probeMainUi)
                    {
                        leftMainUi = true;
                        break;
                    }

                    await PreciseDelayHelper.DelayAsync(_runtime, 15, _ct);
                }

                if (leftMainUi)
                {
                    long renderDeadline = Math.Min(Environment.TickCount64 + renderWaitMs, totalDeadline);
                    while (Environment.TickCount64 < renderDeadline)
                    {
                        _ct.ThrowIfCancellationRequested();
                        bool waitBigMap;
                        bool waitMainUi;
                        using (var raW = _runtime.CaptureToRectArea())
                        {
                            waitBigMap = IsInBigMapUiViaAssets(raW);
                            waitMainUi = !waitBigMap && Bv.IsInMainUi(raW);
                        }

                        if (waitBigMap)
                        {
                            LogRetryOpenSuccessIfNeeded();
                            return;
                        }

                        if (waitMainUi)
                        {
                            break;
                        }

                        await PreciseDelayHelper.DelayAsync(_runtime, 15, _ct);
                    }
                }

                continue;
            }

            if (isLoading)
            {
                nonMainUiSinceTick = 0;
                triedMapInUnknownUi = false;
                await PreciseDelayHelper.DelayAsync(_runtime, 80, _ct);
                continue;
            }

            long now = Environment.TickCount64;
            if (nonMainUiSinceTick == 0)
            {
                nonMainUiSinceTick = now;
            }

            long unknownElapsed = now - nonMainUiSinceTick;
            if (!triedMapInUnknownUi && unknownElapsed >= unknownTryMapDelayMs)
            {
                triedMapInUnknownUi = true;
                _runtime.Input.Foreground.SimulateAction(GIActions.OpenMap);
                pressCount++;

                long unknownPollDeadline = Math.Min(Environment.TickCount64 + _delays.UnknownUiPollTimeoutMs, totalDeadline);
                while (Environment.TickCount64 < unknownPollDeadline)
                {
                    _ct.ThrowIfCancellationRequested();
                    bool uBigMap;
                    bool uMainUi;
                    using (var raU = _runtime.CaptureToRectArea())
                    {
                        uBigMap = IsInBigMapUiViaAssets(raU);
                        uMainUi = !uBigMap && Bv.IsInMainUi(raU);
                    }

                    if (uBigMap)
                    {
                        LogRetryOpenSuccessIfNeeded();
                        return;
                    }

                    if (uMainUi)
                    {
                        nonMainUiSinceTick = 0;
                        triedMapInUnknownUi = false;
                        break;
                    }

                    await PreciseDelayHelper.DelayAsync(_runtime, 20, _ct);
                }
            }
            else if (triedMapInUnknownUi && unknownElapsed >= unknownEscDelayMs)
            {
                escRecoveryCount++;
                if (escRecoveryCount % 3 == 1)
                {
                    await _welkinTask.Start(_ct);
                }

                bool checkBigMap;
                bool checkMainUi;
                using (var raCheck = _runtime.CaptureToRectArea())
                {
                    checkBigMap = IsInBigMapUiViaAssets(raCheck);
                    checkMainUi = !checkBigMap && Bv.IsInMainUi(raCheck);
                }

                if (checkBigMap)
                {
                    LogRetryOpenSuccessIfNeeded();
                    return;
                }

                if (checkMainUi)
                {
                    nonMainUiSinceTick = 0;
                    triedMapInUnknownUi = false;
                    continue;
                }

                _runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                nonMainUiSinceTick = 0;
                triedMapInUnknownUi = false;
                await PreciseDelayHelper.DelayAsync(_runtime, _delays.UnknownUiPostEscDelayMs, _ct);
            }
            else
            {
                await PreciseDelayHelper.DelayAsync(_runtime, 40, _ct);
            }
        }

        using (var raFinal = _runtime.CaptureToRectArea())
        {
            if (IsInBigMapUiViaAssets(raFinal))
            {
                LogRetryOpenSuccessIfNeeded();
                return;
            }
        }

        _logger.LogWarning(
            "[GeminiOpen] 重试开图持续尝试 {Ms:0}ms（按 M {PressCount} 次，清障 {EscCount} 次）仍未进入大地图",
            sw.Elapsed.TotalMilliseconds, pressCount, escRecoveryCount);
        throw new RetryException("重试传送连续尝试打开大地图超时，请检查按键绑定中「打开地图」按键设置是否和原神游戏中一致！");
    }

    private async Task WaitMapStableOrTimeoutAsync(int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        var prev = new Vec3b[MapDragExecutor.MapSamplePointCount];
        var cur = new Vec3b[MapDragExecutor.MapSamplePointCount];
        bool hasPrev = false;
        int hits = 0;

        while (Environment.TickCount64 < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = _runtime.CaptureToRectArea();
                if (IsInBigMapUiViaAssets(ra) && MapDragExecutor.TryCaptureCentralMapSamples(ra.SrcMat, cur))
                {
                    if (hasPrev && MapDragExecutor.AreMapSamplesClose(cur, prev, maxChannelDiff: 2))
                    {
                        if (++hits >= 2)
                        {
                            return;
                        }
                    }
                    else
                    {
                        hits = 0;
                    }

                    Array.Copy(cur, prev, MapDragExecutor.MapSamplePointCount);
                    hasPrev = true;
                }
                else
                {
                    hits = 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                hits = 0;
            }

            await PreciseDelayHelper.DelayAsync(_runtime, 15, _ct);
        }
    }

    private async Task EnsureGroundLayerAsync()
    {
        Rect? clickRect = null;
        int w = _captureRect.Width;
        int h = _captureRect.Height;
        using (var ra = _runtime.CaptureToRectArea())
        {
            w = ra.Width;
            h = ra.Height;
            if (IsBigMapUndergroundViaAssets(ra))
            {
                using var btn = ra.Find(_assets.MapUndergroundToGroundButtonRo);
                if (btn.IsExist())
                {
                    clickRect = new Rect(btn.X, btn.Y, btn.Width, btn.Height);
                }
            }
        }

        if (clickRect is Rect cr)
        {
            await FastInputHelper.FastClickCaptureAsync(
                _runtime,
                w,
                h,
                cr.X + cr.Width / 2.0,
                cr.Y + cr.Height / 2.0,
                preDownMs: _delays.ClickPreDownMs,
                holdMs: _delays.ClickHoldMs,
                _ct);
            await PreciseDelayHelper.DelayAsync(_runtime, _delays.UndergroundToGroundDelayMs, _ct);
        }
    }

    private static bool WillForceCrossMapSwitch(BottomRightAreaResult bottomRight, string? targetMapName)
        => !string.IsNullOrEmpty(targetMapName)
           && (bottomRight.Kind == BottomRightAreaKind.OtherNonStandardArea
               || (bottomRight.Kind == BottomRightAreaKind.MatchedKnownArea
                   && !string.Equals(bottomRight.MapName, targetMapName, StringComparison.Ordinal)));

    private async Task<(double Zoom, (Rect ButtonRect, int CapWidth, int CapHeight)? PendingGroundSwitch,
        BottomRightAreaResult BottomRightArea, DynamicBigMapOcclusions? InitialOcclusions)>
        ReadZoomAndDetectUndergroundAsync(string? mapName = null)
    {
        double? zoom = null;
        (Rect ButtonRect, int CapWidth, int CapHeight)? pendingGroundSwitch = null;
        var bottomRight = BottomRightAreaResult.Unknown;
        DynamicBigMapOcclusions? initialOcclusions = null;
        bool inBigMap;

        bool InspectFrame(ImageRegion frame)
        {
            if (!TryDetectBigMapAndZoomViaAssets(frame, out zoom))
            {
                return false;
            }

            initialOcclusions = BigMapDynamicOcclusionDetector.DetectFrame(frame.SrcMat);
            bottomRight = BigMapBottomRightAreaReader.TryRead(frame, _cultureInfo, _logger);
            if (!WillForceCrossMapSwitch(bottomRight, mapName) && IsBigMapUndergroundViaAssets(frame))
            {
                using var toGround = frame.Find(_assets.MapUndergroundToGroundButtonRo);
                if (toGround.IsExist())
                {
                    pendingGroundSwitch = (new Rect(toGround.X, toGround.Y, toGround.Width, toGround.Height), frame.Width, frame.Height);
                }
            }

            return true;
        }

        using (var ra = _runtime.CaptureToRectArea())
        {
            inBigMap = InspectFrame(ra);
        }

        if (!inBigMap)
        {
            _logger.LogWarning("[GeminiOpen] 检测到未处于大地图界面，持续重试打开大地图后再读取缩放");
            await OpenBigMapUiUntilAppearAsync(mapName);
            using var raRetry = _runtime.CaptureToRectArea();
            if (!InspectFrame(raRetry))
            {
                throw new RetryException("重新打开大地图后仍未处于大地图界面，中止后续操作");
            }
        }

        return (zoom ?? ReadCurrentZoomLevel(), pendingGroundSwitch, bottomRight, initialOcclusions);
    }

    private async Task<double> ExecutePendingGroundSwitchAsync((Rect ButtonRect, int CapWidth, int CapHeight) pending)
    {
        var (buttonRect, capW, capH) = pending;
        var sw = Stopwatch.StartNew();
        using (var frame = _runtime.CaptureToRectArea())
        {
            if (!IsBigMapUndergroundViaAssets(frame))
            {
                return GetBigMapZoomLevel(frame);
            }

            using var toGround = frame.Find(_assets.MapUndergroundToGroundButtonRo);
            if (toGround.IsExist())
            {
                buttonRect = new Rect(toGround.X, toGround.Y, toGround.Width, toGround.Height);
                capW = frame.Width;
                capH = frame.Height;
            }
        }

        await FastInputHelper.FastClickCaptureAsync(
            _runtime,
            capW,
            capH,
            buttonRect.X + buttonRect.Width / 2.0,
            buttonRect.Y + buttonRect.Height / 2.0,
            preDownMs: _delays.ClickPreDownMs,
            holdMs: _delays.ClickHoldMs,
            _ct);
        await PreciseDelayHelper.DelayAsync(_runtime, _delays.UndergroundToGroundDelayMs, _ct);
        double zoomAfter = ReadCurrentZoomLevel();
        _logger.Log(
            _settings.DebugProbeMode && sw.ElapsedMilliseconds >= 250 ? LogLevel.Information : LogLevel.Debug,
            "[GeminiLocate] 检测到地下图层，已切回地上图层 zoom={Zoom:0.00} ms={Ms:0}",
            zoomAfter,
            sw.Elapsed.TotalMilliseconds);
        return zoomAfter;
    }

    private double? TryGetBigMapZoomLevel(ImageRegion region)
    {
        try
        {
            double s = GetBigMapScaleViaAssets(region);
            return (-5 * s) + 6;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyDictionary<string, double[]> GetCalibratedCountryPositions()
    {
        var positions = new Dictionary<string, double[]>(MapLazyAssets.Get().CountryPositions, StringComparer.Ordinal);
        foreach (var (country, center) in CalibratedTeyvatCountryPositions)
        {
            positions[country] = center;
        }

        return positions;
    }

    private static bool TryFindNearestTeyvatCountry(
        double x, double y, out string countryName, out Point2f center,
        string? preferredCountry = null, IReadOnlySet<string>? excludedCountries = null)
    {
        countryName = string.Empty;
        center = default;
        double minDist = double.MaxValue;

        double DistanceTo(double[] pos) => Math.Sqrt(Math.Pow(pos[0] - x, 2) + Math.Pow(pos[1] - y, 2));

        foreach (var (country, pos) in CalibratedTeyvatCountryPositions)
        {
            if (excludedCountries?.Contains(country) == true)
            {
                continue;
            }

            double d = DistanceTo(pos);
            if (d < minDist)
            {
                minDist = d;
                countryName = country;
                center = new Point2f((float)pos[0], (float)pos[1]);
            }
        }

        if (string.IsNullOrEmpty(countryName) && excludedCountries is { Count: > 0 })
        {
            return TryFindNearestTeyvatCountry(x, y, out countryName, out center);
        }

        if (preferredCountry is not null && excludedCountries?.Contains(preferredCountry) != true
            && CalibratedTeyvatCountryPositions.TryGetValue(preferredCountry, out var preferredCenter)
            && DistanceTo(preferredCenter) <= minDist * 1.25)
        {
            countryName = preferredCountry;
            center = new Point2f((float)preferredCenter[0], (float)preferredCenter[1]);
        }

        return !string.IsNullOrEmpty(countryName);
    }

    private async Task<(Point2f? Center, double ZoomAfter)> ForceJumpToTargetAreaAsync(
        double x,
        double y,
        string mapName,
        TeleportProbeSession? probe,
        double? knownZoomBefore = null,
        string? preferredCountry = null,
        ISet<string>? triedAreas = null)
    {
        if (await EnsureBigMapOpenAsync(mapName, "强制切区"))
        {
            knownZoomBefore = ReadAreaSwitchZoomLevel();
        }

        if (string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal))
        {
            var excludedCountries = triedAreas as IReadOnlySet<string>
                ?? (triedAreas is null ? null : new HashSet<string>(triedAreas, StringComparer.Ordinal));
            if (TryFindNearestTeyvatCountry(x, y, out string targetCountry, out Point2f targetCenter, preferredCountry, excludedCountries))
            {
                var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                    targetCountry,
                    ReadAreaSwitchZoomLevel,
                    WaitMapStableOrTimeoutAsync,
                    probe,
                    knownZoomBefore);

                triedAreas?.Add(targetCountry);
                return (targetCenter, swRes.ZoomAfter);
            }

            return (null, knownZoomBefore ?? ReadCurrentZoomLevel());
        }
        else
        {
            var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                MapTypesExtensions.ParseFromName(mapName).GetDescription(),
                ReadAreaSwitchZoomLevel,
                WaitMapStableOrTimeoutAsync,
                probe,
                knownZoomBefore,
                resetIfAlreadySelected: string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal));
            Point2f? knownCenter = IndependentMapSwitchCenters.TryGetValue(mapName, out var fixedCenter)
                ? fixedCenter
                : LearnedSwitchCenters.TryGetValue(mapName, out var learnedCenter)
                    ? learnedCenter
                    : null;
            return (knownCenter, swRes.ZoomAfter);
        }
    }

    private double ReadCurrentZoomLevel() => ReadCurrentZoomLevel(DisplayTpPointZoomLevel);

    // 让切区执行器按切图类型回退，避免把识别失败当成有效的 4.4。
    private double ReadAreaSwitchZoomLevel() => ReadCurrentZoomLevel(double.NaN);

    private double ReadCurrentZoomLevel(double fallbackZoom, Action<DynamicBigMapOcclusions?>? updateOcclusions = null)
    {
        for (int i = 0; i < 3; i++)
        {
            using var ra = _runtime.CaptureToRectArea();
            try
            {
                double s = GetBigMapScaleViaAssets(ra);
                updateOcclusions?.Invoke(BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat));
                return (-5 * s) + 6;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiZoom] 获取缩放失败（{Attempt}/3）: {Msg}", i + 1, ex.Message);
            }

            Thread.Sleep(60);
        }

        updateOcclusions?.Invoke(null);
        return fallbackZoom;
    }

    private double GetBigMapScaleViaAssets(ImageRegion region)
    {
        using var scaleRa = region.Find(_assets.MapScaleButtonRo);
        if (scaleRa.IsEmpty())
        {
            throw new Exception("当前未处于大地图界面，不能读取缩放滑块");
        }

        return GetBigMapScaleFromSlider(scaleRa);
    }

    private bool TryDetectBigMapAndZoomViaAssets(ImageRegion region, out double? zoomLevel)
    {
        zoomLevel = null;
        using var scaleRa = region.Find(_assets.MapScaleButtonRo);
        if (!scaleRa.IsExist())
        {
            return false;
        }

        try
        {
            double normalized = GetBigMapScaleFromSlider(scaleRa);
            zoomLevel = (-5 * normalized) + 6;
        }
        catch (InvalidOperationException)
        {
            // 大地图已识别，缩放读数无效时由调用方回退。
        }

        return true;
    }

    private double GetBigMapScaleFromSlider(Region scaleRa)
    {
        int start = _tpConfig.ZoomStartY;
        int end = _tpConfig.ZoomEndY;
        if (end <= start)
        {
            throw new InvalidOperationException($"缩放区间无效：start={start}, end={end}");
        }

        double cur = (scaleRa.Y + scaleRa.Height / 2.0) * _zoomOutMax1080PRatio;
        double normalized = (end - cur) / (end - start);
        if (!double.IsFinite(normalized))
        {
            throw new InvalidOperationException($"大地图缩放结果无效：current={cur}");
        }

        return Math.Clamp(normalized, 0.0, 1.0);
    }

    private bool IsInBigMapUiViaAssets(ImageRegion region)
    {
        using var scaleRa = region.Find(_assets.MapScaleButtonRo);
        return scaleRa.IsExist();
    }

    private bool IsBigMapUndergroundViaAssets(ImageRegion region)
    {
        using var ra = region.Find(_assets.MapUndergroundSwitchButtonRo);
        return ra.IsExist();
    }

    private bool IsPointInBigMapWindow(
        string mapName, Rect bigMapRect, double x, double y, string? country, ref DynamicBigMapOcclusions? latestOcclusions,
        bool captureIfMissing = true)
    {
        if (!bigMapRect.Contains(x, y))
        {
            return false;
        }

        var (clickX, clickY) = ConvertToGameRegionPosition(mapName, bigMapRect, x, y);
        return IsClickInSafeZone(clickX, clickY, country, ref latestOcclusions, captureIfMissing);
    }

    private bool IsClickInSafeZone(double clickX, double clickY, string? country,
        ref DynamicBigMapOcclusions? latestOcclusions, bool captureIfMissing)
    {
        if (!TeleportClickSafeZone.IsSafelyClickable(clickX, clickY, _zoomOutMax1080PRatio,
                TeleportClickSafeZone.DirectClickScreenEdgeMargin, TeleportClickSafeZone.DirectClickUiDangerMargin, country))
        {
            return false;
        }

        return IsClickOcclusionClear1080(NormalizeClick1080((clickX, clickY)), ref latestOcclusions, captureIfMissing);
    }

    private (double X, double Y) NormalizeClick1080((double X, double Y) click)
        => (click.X * TeleportClickSafeZone.ScreenWidth1080 / _captureRect.Width,
            click.Y * TeleportClickSafeZone.ScreenHeight1080 / _captureRect.Height);

    private bool IsClickOcclusionClear1080(
        (double X, double Y) point1080, ref DynamicBigMapOcclusions? latestOcclusions, bool captureIfMissing = true)
    {
        if (!BigMapDynamicOcclusionDetector.NeedsDynamicCheck1080(point1080.X, point1080.Y)
            || !TeleportClickSafeZone.IsStandard16By9(_captureRect.Width, _captureRect.Height))
        {
            return true;
        }

        if (captureIfMissing && latestOcclusions is null)
        {
            latestOcclusions = _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height);
        }

        return latestOcclusions is not null
            && !BigMapDynamicOcclusionDetector.IsPointOccluded1080(point1080.X, point1080.Y, latestOcclusions);
    }

    private (double ClickX, double ClickY) ConvertToGameRegionPosition(string mapName, Rect bigMapRect, double x, double y)
    {
        var map = MapManager.GetMap(mapName, _mapMatchingMethod);
        var (picX, picY) = map.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f((float)x, (float)y));
        var picRect = map.ConvertGenshinMapCoordinatesToImageCoordinates(bigMapRect);
        double clickX = (picX - picRect.X) / picRect.Width * _captureRect.Width;
        double clickY = (picY - picRect.Y) / picRect.Height * _captureRect.Height;
        return (clickX, clickY);
    }

    private double ComputeClickMaxZoom(string mapName, double tpX, double tpY, double disBetweenTp, int retryTimes, string? pointType = null)
    {
        double displayZoom = GetMaxVisibleZoomForTpPoint(mapName, pointType);
        double neighborZoom = Math.Clamp(Math.Max(disBetweenTp / 30.0, _settings.MinZoomLevel), 1.0, displayZoom);

        try
        {
            var (hitSpecial, specialZoom) = SpecialAdjacentTpPointDecisions.IsSpecialAdjacentPoint(
                GetSpecialAdjacentTpPointList(),
                tpX,
                tpY,
                tolerance: 50.0,
                defaultZoom: 1.5);
            if (hitSpecial)
            {
                neighborZoom = Math.Clamp(Math.Min(neighborZoom, specialZoom), 1.0, displayZoom);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "白名单判定异常");
        }

        if (string.Equals(mapName, MapTypes.SeaOfBygoneEras.ToString(), StringComparison.Ordinal))
        {
            neighborZoom = Math.Max(neighborZoom, 2.0);
        }

        if (retryTimes >= 2)
        {
            bool isTeyvatMap = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            double retryClamp = (isTeyvatMap || disBetweenTp < 150.0) ? 2.0 : 3.0;
            neighborZoom = Math.Min(neighborZoom, retryClamp);
        }

        return Math.Clamp(neighborZoom, 1.0, displayZoom);
    }

    private (bool CanUseSecondarySelect, double SecondarySelectMaxZoom) ComputeSecondarySelectOption(
        string mapName,
        GiTpPosition targetTp,
        bool force,
        int retryTimes,
        double singleClickMaxZoom)
    {
        if (force || retryTimes > 0 || !TeleportConfirmExecutor.HasKnownChooseIconType(targetTp.Type))
        {
            return (false, singleClickMaxZoom);
        }

        double nearestIndistinguishableDist = 10_000d;
        if (MapLazyAssets.Get().ScenesDic.TryGetValue(mapName, out var sceneInfo))
        {
            foreach (var other in sceneInfo.Points)
            {
                if (string.Equals(other.Id, targetTp.Id, StringComparison.Ordinal)
                    || !TeleportConfirmExecutor.ArePointsIndistinguishableInOptionList(targetTp, other))
                {
                    continue;
                }

                double dist = Math.Sqrt(Math.Pow(other.X - targetTp.X, 2) + Math.Pow(other.Y - targetTp.Y, 2));
                if (dist < nearestIndistinguishableDist)
                {
                    nearestIndistinguishableDist = dist;
                }
            }
        }

        double displayZoom = GetMaxVisibleZoomForTpPoint(mapName, targetTp.Type);
        double secZoom = Math.Clamp(Math.Max(nearestIndistinguishableDist / 30.0, _settings.MinZoomLevel), 1.0, displayZoom);
        if (string.Equals(mapName, MapTypes.SeaOfBygoneEras.ToString(), StringComparison.Ordinal))
        {
            secZoom = Math.Max(secZoom, 2.0);
        }

        secZoom = Math.Clamp(secZoom, 1.0, displayZoom);
        return (secZoom > singleClickMaxZoom + _tpConfig.PrecisionThreshold, secZoom);
    }

    private IReadOnlyList<SpecialAdjacentTpPoint> GetSpecialAdjacentTpPointList()
    {
        var user = GetUserSpecialAdjacentTpPointList();
        var builtins = SpecialAdjacentTpPointBuiltins.List;
        if (user.Count == 0)
        {
            return builtins;
        }

        var merged = new List<SpecialAdjacentTpPoint>(builtins.Count + user.Count);
        merged.AddRange(builtins);
        merged.AddRange(user);
        return merged;
    }

    private IReadOnlyList<SpecialAdjacentTpPoint> GetUserSpecialAdjacentTpPointList()
    {
        lock (SpecialListLock)
        {
            if (_userSpecialListLoaded)
            {
                return _userSpecialListCache ?? [];
            }

            _userSpecialListLoaded = true;
            try
            {
                string path = Path.Combine(_pluginDataDirectory, "special_adjacent_tp_points.json");
                if (!File.Exists(path))
                {
                    _userSpecialListCache = [];
                    return _userSpecialListCache;
                }

                string json = File.ReadAllText(path);
                _userSpecialListCache = JsonSerializer.Deserialize<List<SpecialAdjacentTpPoint>>(json) ?? [];
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "加载用户特殊相邻传送点清单失败，本次仅使用内置清单");
                _userSpecialListCache = [];
            }

            return _userSpecialListCache;
        }
    }

    private Point2f? ConvertRectToGenshin(string mapName, Rect rect)
    {
        if (rect == default)
        {
            return null;
        }

        bool isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
        int s = isTeyvat ? TeyvatMap.BigMap256ScaleTo2048 : 1;
        var centerImg = new Point2f((rect.X + rect.Width / 2f) * s, (rect.Y + rect.Height / 2f) * s);
        return MapManager.GetMap(mapName, _mapMatchingMethod).ConvertImageCoordinatesToGenshinMapCoordinates(centerImg);
    }

    private static Point2f? ToGenshinFrom256(SceneBaseMap teyvat, Point2f p256)
    {
        if (p256.IsEmpty())
        {
            return null;
        }

        return teyvat.ConvertImageCoordinatesToGenshinMapCoordinates(
            new Point2f(p256.X * TeyvatMap.BigMap256ScaleTo2048, p256.Y * TeyvatMap.BigMap256ScaleTo2048));
    }

    private static Rect? ToGenshinRect(ISceneMap scene, Rect rect, bool isTeyvat)
    {
        if (isTeyvat)
        {
            const int s = TeyvatMap.BigMap256ScaleTo2048;
            rect = new Rect(rect.X * s, rect.Y * s, rect.Width * s, rect.Height * s);
        }

        var converted = scene.ConvertImageCoordinatesToGenshinMapCoordinates(rect);
        return converted is { Width: > 0, Height: > 0 } ? converted : null;
    }

    private static double Distance(Point2f a, Point2f b)
        => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    private static double GetDisplayTpPointZoomLevel(string? mapName)
        => string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal)
            ? MoonCanonDisplayTpPointZoomLevel
            : DisplayTpPointZoomLevel;

    private static double GetMaxVisibleZoomForTpPoint(string? mapName, string? pointType)
    {
        if (string.Equals(mapName, MapTypes.Enkanomiya.ToString(), StringComparison.Ordinal)
            || string.Equals(mapName, MapTypes.TheChasm.ToString(), StringComparison.Ordinal)
            || string.Equals(mapName, MapTypes.AncientSacredMountain.ToString(), StringComparison.Ordinal))
        {
            return AlwaysVisibleTpPointZoomLevel;
        }

        string canonicalType = TeleportConfirmExecutor.GetCanonicalTargetType(pointType);
        if (canonicalType is "Goddess" or "Domain" or "StygianOnslaught" or "Train")
        {
            return AlwaysVisibleTpPointZoomLevel;
        }

        return GetDisplayTpPointZoomLevel(mapName);
    }

    private int GetExtraBigMapRenderMs(string? mapName)
        => string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal)
            ? _delays.MoonCanonExtraBigMapRenderMs
            : 0;

    private GiTpPosition GetNearestGoddess(double x, double y)
    {
        GiTpPosition? nearest = null;
        double minDist = double.MaxValue;
        foreach (var (_, goddess) in MapLazyAssets.Get().GoddessPositions)
        {
            double d = Math.Sqrt(Math.Pow(goddess.X - x, 2) + Math.Pow(goddess.Y - y, 2));
            if (d < minDist)
            {
                minDist = d;
                nearest = goddess;
            }
        }

        return nearest ?? throw new InvalidOperationException("没找到最近的七天神像");
    }

    private static (double X, double Y) GetClosestPoint(double tranX, double tranY, double x, double y, double d)
    {
        double dx = x - tranX;
        double dy = y - tranY;
        double distance = Math.Sqrt(dx * dx + dy * dy);
        d = d > 0 ? d : 0;
        if (distance < d || distance <= 1e-6)
        {
            return (tranX, tranY);
        }

        double ratio = d / distance;
        return (x - dx * ratio, y - dy * ratio);
    }

    #endregion
}

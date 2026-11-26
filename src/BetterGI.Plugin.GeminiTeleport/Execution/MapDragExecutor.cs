using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Helpers;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;

namespace BetterGI.Plugin.GeminiTeleport;

internal readonly record struct DragLocateResult(
    bool Found,
    Point2f Center,
    bool UsedDeadReckon,
    Rect VerifiedRect = default,
    DynamicBigMapOcclusions? Occlusions = null);

internal sealed record DragStepOutcome(
    bool Succeeded,
    bool ZeroMoveDetected,
    bool BlockedByPopup,
    Point2f NewCenter,
    double ExpectedWorldDist,
    double ActualWorldDist,
    double Ratio,
    double Cosine,
    Point2d Start1080P,
    bool UsedDeadReckon = false,
    Rect VerifiedRect = default,
    DynamicBigMapOcclusions? Occlusions = null);

/// <summary>
/// 大地图单段拖动执行器：
/// 1. 数学投影避让当前视图内所有传送点图标，杜绝压中图标导致的拖动失效；
/// 2. 仿射死区阻尼模型（actualPx = slope * (intentPx - deadzone)）分图/分缩放档精确补偿并 EMA 自校准斜率；
/// 3. 按操作档位执行分步拖动与刹车，按识别档位在刹车期间并行停稳与 SIFT/Rect 定位；
/// 4. 12 点宽网格采样 + 平坦海面方差保护，避免纯海洋误判未拖动。
/// </summary>
internal sealed class MapDragExecutor
{
    internal const int MapSamplePointCount = 12;
    internal const double HighZoomThreshold = 5.2;
    internal const int MoveStepDivisorPx = 40;
    internal const int MaxMoveSteps = 40;
    private const int LongDragThresholdPx = 950;

    private const double DefaultLowZoomSlope = 0.94;
    private const double DefaultLowZoomDeadzonePx = 63.0;
    private const double DefaultHighZoomSlope = 1.00;
    private const double DefaultHighZoomDeadzonePx = 63.0;
    private const double DefaultNonTeyvatSlope = 0.96;
    private const double DefaultNonTeyvatDeadzonePx = 63.0;

    private static readonly object EfficiencyLock = new();
    private static readonly Dictionary<string, double> MapSlopeRatios = new(StringComparer.Ordinal);

    private readonly GameRuntime _runtime;
    private readonly double _effectiveMapScaleFactor;
    private readonly GeminiTeleportSettings _settings;
    private readonly GeminiTeleportAssets _assets;
    private readonly string _mapMatchingMethod;
    private readonly ILogger _logger;
    private readonly CancellationToken _ct;
    private readonly GeminiDelayProfile _delays;

    public MapDragExecutor(
        GameRuntime runtime,
        double effectiveMapScaleFactor,
        GeminiTeleportSettings settings,
        GeminiDelayProfile delays,
        GeminiTeleportAssets assets,
        string mapMatchingMethod,
        ILogger logger,
        CancellationToken ct)
    {
        _runtime = runtime;
        _effectiveMapScaleFactor = effectiveMapScaleFactor;
        _settings = settings;
        _assets = assets;
        _mapMatchingMethod = mapMatchingMethod;
        _logger = logger;
        _ct = ct;
        _delays = delays;
    }

    public static double CurrentEfficiencyRatio => GetEfficiencyRatio(MapTypes.Teyvat.ToString());

    internal static bool IsHighZoomDrag(double zoomLevel) => zoomLevel >= HighZoomThreshold;

    public static double GetEfficiencyRatio(string mapName, double zoomLevel = 4.4)
        => GetDragPhysics(mapName, zoomLevel).Slope;

    public static (double Slope, double DeadzonePx) GetDragPhysics(string mapName, double zoomLevel = 4.4)
    {
        var (key, defaultSlope, deadzonePx, _, _) = GetPhysicsProfile(mapName, zoomLevel);
        lock (EfficiencyLock)
        {
            double slope = !string.IsNullOrEmpty(key) && MapSlopeRatios.TryGetValue(key, out double ratio)
                ? ratio
                : defaultSlope;
            return (slope, deadzonePx);
        }
    }

    private static (string Key, double DefaultSlope, double DeadzonePx, double MinClamp, double MaxClamp) GetPhysicsProfile(
        string mapName,
        double zoomLevel)
    {
        if (string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal))
        {
            return IsHighZoomDrag(zoomLevel)
                ? ("Teyvat:high", DefaultHighZoomSlope, DefaultHighZoomDeadzonePx, 0.86, 1.12)
                : ("Teyvat", DefaultLowZoomSlope, DefaultLowZoomDeadzonePx, 0.78, 1.08);
        }

        if (string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal))
        {
            if (zoomLevel < 1.5)
            {
                return ("MoonCanon:low", 1.00, 60.6, 0.80, 1.12);
            }

            if (zoomLevel < 4.9)
            {
                return ("MoonCanon:mid", 0.68, 60.6, 0.55, 0.85);
            }

            return ("MoonCanon:high", 0.73, 62.0, 0.58, 0.90);
        }

        return (mapName, DefaultNonTeyvatSlope, DefaultNonTeyvatDeadzonePx, 0.65, 1.10);
    }

    public async Task<DragStepOutcome> ExecuteDragStepAsync(
        int iteration,
        string mapName,
        string? country,
        Point2f currentCenter,
        double currentZoom,
        double needWorldDx,
        double needWorldDy,
        IReadOnlyList<Point2d> failedStarts1080P,
        Func<string, Point2f, double, double, double, bool, bool, DragLocateResult> locateCenterWithPrior,
        Func<int, Task> waitMapStableAsync,
        TeleportProbeSession? probe = null,
        Point2f? finalTargetWorld = null,
        bool canDeadReckon = false,
        bool preferRectOnEnd = false,
        DynamicBigMapOcclusions? currentOcclusions = null)
    {
        bool isTeyvatMap = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
        double effectiveZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, currentZoom);

        // 1. 折算 1080p 屏幕位移，按仿射死区模型 compensatedLen = needLen / slope + deadzone 补偿起手静摩擦死区与滑动斜率
        double needDx1080 = _effectiveMapScaleFactor * needWorldDx / effectiveZoom;
        double needDy1080 = _effectiveMapScaleFactor * needWorldDy / effectiveZoom;
        double needLen1080 = Math.Sqrt(needDx1080 * needDx1080 + needDy1080 * needDy1080);
        var (slope, deadzonePx) = GetDragPhysics(mapName, currentZoom);
        double compensatedLen1080 = needLen1080 > 1e-3 ? needLen1080 / slope + deadzonePx : 0;
        double compFactor = needLen1080 > 1e-3 ? compensatedLen1080 / needLen1080 : 1.0;
        double compensatedDx1080 = needDx1080 * compFactor;
        double compensatedDy1080 = needDy1080 * compFactor;

        // 2. 纯数学投影当前视野内传送点图标为避让禁区
        IReadOnlyList<Point2d> iconCenters = [];
        if (MapLazyAssets.Get().ScenesDic.TryGetValue(mapName, out var sceneInfo))
        {
            iconCenters = DragRunwayPlanner.ProjectVisibleIconsTo1080P(
                sceneInfo.Points,
                currentCenter,
                currentZoom,
                _effectiveMapScaleFactor,
                mapName);
        }

        var (realRect, dragBounds) = GetCurrentWindowAndDragBounds();

        var runway = DragRunwayPlanner.SelectBestDragRunway(
            compensatedDx1080,
            compensatedDy1080,
            country,
            iconCenters,
            failedStarts1080P,
            realRect,
            dragBounds,
            _runtime.SystemInfo.ZoomOutMax1080PRatio,
            dpiAmplify: 1.0,
            allowRandomizeTopCandidates: true,
            allowDragOutsideWindow: _settings.AllowDragOutsideWindow,
            dynamicOcclusions: TeleportClickSafeZone.IsStandard16By9(realRect.Width, realRect.Height) ? currentOcclusions : null,
            useConservativeFallbackWhenNoOcclusions: true);

        if (!runway.Found)
        {
            return new DragStepOutcome(false, true, false, currentCenter, 0, 0, 0, 1, new Point2d(960, 540),
                Occlusions: currentOcclusions);
        }

        double dragDx1080 = runway.ClampedDx1080;
        double dragDy1080 = runway.ClampedDy1080;
        double dragLenPx = Math.Sqrt(dragDx1080 * dragDx1080 + dragDy1080 * dragDy1080);
        int steps = Math.Clamp((int)(dragLenPx / MoveStepDivisorPx), 3, MaxMoveSteps);

        var startPt = new Point2d(runway.StartX1080, runway.StartY1080);

        // 3. 按仿射物理模型预计算预期新中心与局部搜索先验半径
        double rawExpectedWorldDx = dragDx1080 * effectiveZoom / _effectiveMapScaleFactor;
        double rawExpectedWorldDy = dragDy1080 * effectiveZoom / _effectiveMapScaleFactor;
        double rawExpectedWorldDist = Math.Sqrt(rawExpectedWorldDx * rawExpectedWorldDx + rawExpectedWorldDy * rawExpectedWorldDy);
        double predActualPx = Math.Max(dragLenPx * 0.25, (dragLenPx - deadzonePx) * slope);
        double predScale = dragLenPx > 1e-3 ? Math.Min(1.05, predActualPx / dragLenPx) : 0.0;
        var predictedCenter = currentCenter + new Point2f(
            (float)(rawExpectedWorldDx * predScale),
            (float)(rawExpectedWorldDy * predScale));
        double priorRadius = Math.Clamp(rawExpectedWorldDist * 1.5 + 450, 450, 2200);

        // 4. 极速稳妥按住拖动并在左键按住刹车期间同步完成画面停稳 + 定位/Rect 获取
        bool blockedByPopup = false;
        bool midCheckZeroMove = false;
        bool noMotionAfterDrag = false;
        bool isMouseDown = false;
        bool locateFailed = false;
        bool usedDeadReckon = false;
        Point2f recognizedCenter = currentCenter;
        Rect verifiedRect = default;
        DynamicBigMapOcclusions? settledOcclusions = null;

        int stepInterval = _delays.DragStepIntervalMs;
        int preHold = _delays.DragPreHoldMs;
        int step0Hold = _delays.DragStep0HoldMs;

        MoveTo1080P(startPt.X, startPt.Y, realRect);
        await PreciseDelayHelper.DelayAsync(_runtime, preHold, _ct);

        Vec3b[] sampleBefore = new Vec3b[MapSamplePointCount];
        Vec3b[] sampleMid = new Vec3b[MapSamplePointCount];
        bool hasSample = false;
        bool sampleIsFlat = false;

        try
        {
            _runtime.Input.Foreground.Mouse.LeftButtonDown();
            isMouseDown = true;
            await PreciseDelayHelper.DelayAsync(_runtime, preHold, _ct);

            using (var snapBefore = _runtime.CaptureToRectArea())
            {
                hasSample = TryCaptureCentralMapSamples(snapBefore.SrcMat, sampleBefore);
                sampleIsFlat = hasSample && IsMapSampleFlat(sampleBefore);
            }

            double[] stepWeights = GenerateCosineStepWeights(steps);
            double accRatio = 0;
            bool midChecked = false;

            for (int i = 0; i < steps; i++)
            {
                _ct.ThrowIfCancellationRequested();
                accRatio = i == steps - 1 ? 1.0 : accRatio + stepWeights[i];
                double curX = startPt.X + dragDx1080 * accRatio;
                double curY = startPt.Y + dragDy1080 * accRatio;
                MoveTo1080P(curX, curY, realRect);

                if (i == 0)
                {
                    await PreciseDelayHelper.DelayAsync(_runtime, step0Hold, _ct);
                }

                await PreciseDelayHelper.DelayAsync(_runtime, stepInterval, _ct);

                if (!midChecked && hasSample && steps > 3 && i >= steps / 2)
                {
                    midChecked = true;
                    using var snapMid = _runtime.CaptureToRectArea();
                    if (TryCaptureCentralMapSamples(snapMid.SrcMat, sampleMid)
                        && AreMapSamplesClose(sampleMid, sampleBefore, maxChannelDiff: 2))
                    {
                        using var scaleBtn = snapMid.Find(_assets.MapScaleButtonRo);
                        using var escBtn = snapMid.Find(_assets.MapCloseButtonWhiteRo);
                        if (scaleBtn.IsExist() && escBtn.IsExist())
                        {
                            blockedByPopup = true;
                            _runtime.Input.Foreground.Mouse.LeftButtonUp();
                            isMouseDown = false;
                            await PreciseDelayHelper.DelayAsync(_runtime, _delays.WhitePanelDismissDelayMs, _ct);

                            using var snapBeforeEsc = _runtime.CaptureToRectArea();
                            using var scaleBeforeEsc = snapBeforeEsc.Find(_assets.MapScaleButtonRo);
                            using var whiteBeforeEsc = snapBeforeEsc.Find(_assets.MapCloseButtonWhiteRo);
                            if (scaleBeforeEsc.IsExist() && whiteBeforeEsc.IsExist())
                            {
                                _logger.LogWarning("[GeminiDrag] 检测到弹层遮挡拖动，按 ESC 关闭后重试");
                                _runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                                await PreciseDelayHelper.DelayAsync(_runtime, _delays.PopupDismissAfterEscDelayMs, _ct);
                            }

                            break;
                        }
                        else if (!sampleIsFlat && dragLenPx >= 120 && stepInterval > 6)
                        {
                            midCheckZeroMove = true;
                            break;
                        }
                    }
                }
            }

            if (!blockedByPopup && !midCheckZeroMove)
            {
                long dragEndTick = Stopwatch.GetTimestamp();
                bool isLongDrag = dragLenPx > LongDragThresholdPx;
                bool isHighZoom = IsHighZoomDrag(currentZoom);
                int dragMinSettleMs = _delays.GetDragMinSettleMs(isLongDrag, isHighZoom);
                int dragStableTimeoutMs = _delays.GetDragStableTimeoutMs(isLongDrag, isHighZoom);
                var settledSamples = new Vec3b[MapSamplePointCount];
                var (confirmedMotion, hasSettledSamples) = await WaitDragSettleAsync(
                    hasSample ? sampleBefore : null,
                    expectMotion: rawExpectedWorldDist > 180 && !sampleIsFlat,
                    minSettleMs: dragMinSettleMs,
                    stableTimeoutMs: dragStableTimeoutMs,
                    settledSamplesOut: settledSamples);

                if (!confirmedMotion)
                {
                    noMotionAfterDrag = true;
                    midCheckZeroMove = true;
                }
                else
                {
                    double strictOneNnMaxDist = Math.Max(220.0, rawExpectedWorldDist * 0.25);
                    double remAfterPredPx = double.PositiveInfinity;
                    if (finalTargetWorld is Point2f ftTarget)
                    {
                        double dx = (ftTarget.X - predictedCenter.X) * _effectiveMapScaleFactor / effectiveZoom;
                        double dy = (ftTarget.Y - predictedCenter.Y) * _effectiveMapScaleFactor / effectiveZoom;
                        remAfterPredPx = Math.Sqrt(dx * dx + dy * dy);
                    }

                    bool allowDeadReckonNow = canDeadReckon
                                              && isTeyvatMap
                                              && finalTargetWorld is Point2f ft
                                              && Math.Sqrt(Math.Pow(predictedCenter.X - ft.X, 2) + Math.Pow(predictedCenter.Y - ft.Y, 2)) > 450.0;
                    bool requestRect = !allowDeadReckonNow && (preferRectOnEnd || remAfterPredPx < 1150.0);

                    var locateResult = locateCenterWithPrior(
                        mapName,
                        predictedCenter,
                        priorRadius,
                        currentZoom,
                        strictOneNnMaxDist,
                        allowDeadReckonNow,
                        requestRect);

                    if (!locateResult.UsedDeadReckon && hasSettledSamples && !sampleIsFlat)
                    {
                        Vec3b[] postLocateSamples = sampleMid;
                        bool mapMoved = false;
                        try
                        {
                            using var snapAfterLocate = _runtime.CaptureToRectArea();
                            mapMoved = TryCaptureCentralMapSamples(snapAfterLocate.SrcMat, postLocateSamples)
                                       && DidMapMoveBetweenSamples(settledSamples, postLocateSamples);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogDebug("[GeminiDrag] 定位后画布复检异常: {Msg}", ex.Message);
                        }

                        if (mapMoved)
                        {
                            _logger.LogDebug(
                                "[GeminiDrag] 定位期间画布仍在移动(close={Close}/12)，等待彻底停稳后重定位",
                                CountCloseMapSamples(settledSamples, postLocateSamples, maxChannelDiff: 3));
                            await WaitDragSettleAsync(
                                sampleBefore: null,
                                expectMotion: false,
                                minSettleMs: _delays.DragMinSettleShortMs,
                                stableTimeoutMs: dragStableTimeoutMs,
                                settledSamplesOut: settledSamples,
                                initialPrevSamples: postLocateSamples);
                            locateResult = locateCenterWithPrior(
                                mapName,
                                predictedCenter,
                                priorRadius,
                                currentZoom,
                                strictOneNnMaxDist,
                                false,
                                requestRect);
                        }
                    }

                    locateFailed = !locateResult.Found;
                    usedDeadReckon = locateResult.UsedDeadReckon;
                    recognizedCenter = usedDeadReckon ? predictedCenter : locateResult.Center;
                    verifiedRect = usedDeadReckon ? default : locateResult.VerifiedRect;
                    settledOcclusions = locateResult.Occlusions;

                    double heldMs = Stopwatch.GetElapsedTime(dragEndTick).TotalMilliseconds;
                    int minBrakeMs = _delays.DragMinBrakeHoldMs;
                    if (heldMs < minBrakeMs)
                    {
                        await PreciseDelayHelper.DelayAsync(_runtime, (int)Math.Ceiling(minBrakeMs - heldMs), _ct);
                    }
                }
            }
        }
        finally
        {
            if (isMouseDown)
            {
                _runtime.Input.Foreground.Mouse.LeftButtonUp();
                isMouseDown = false;
            }
        }

        if (blockedByPopup || midCheckZeroMove)
        {
            if (noMotionAfterDrag)
            {
                _logger.LogWarning(
                    "[GeminiDrag] 拖后画面无变化（12点采样未动），跳过识别并拉黑起点({SX:0},{SY:0})重选跑道",
                    startPt.X, startPt.Y);
            }

            probe?.RecordDrag();

            return new DragStepOutcome(
                false,
                true,
                blockedByPopup,
                currentCenter,
                dragLenPx * effectiveZoom / _effectiveMapScaleFactor,
                0,
                0,
                1.0,
                startPt);
        }

        if (locateFailed)
        {
            throw new MapPositionNotRecognizedException("大地图特征点匹配识别位置失败");
        }

        if (usedDeadReckon)
        {
            double deadDx = predictedCenter.X - currentCenter.X;
            double deadDy = predictedCenter.Y - currentCenter.Y;
            double deadDist = Math.Sqrt(deadDx * deadDx + deadDy * deadDy);
            double deadRatio = rawExpectedWorldDist > 1e-3 ? deadDist / rawExpectedWorldDist : 0;
            probe?.RecordDrag();

            return new DragStepOutcome(
                true,
                false,
                false,
                predictedCenter,
                rawExpectedWorldDist,
                deadDist,
                deadRatio,
                1.0,
                startPt,
                UsedDeadReckon: true,
                Occlusions: settledOcclusions);
        }

        // 5. 计算真实世界位移与方向余弦
        double actualDx = recognizedCenter.X - currentCenter.X;
        double actualDy = recognizedCenter.Y - currentCenter.Y;
        double actualWorldDist = Math.Sqrt(actualDx * actualDx + actualDy * actualDy);
        double ratio = rawExpectedWorldDist > 1e-3 ? actualWorldDist / rawExpectedWorldDist : 0;
        double cosine = (rawExpectedWorldDist <= 1 || actualWorldDist <= 1)
            ? 1.0
            : (rawExpectedWorldDx * actualDx + rawExpectedWorldDy * actualDy) / (rawExpectedWorldDist * actualWorldDist);

        // 6. 精确判定拖动是否未生效
        bool isZeroMove = (actualWorldDist < 35 && rawExpectedWorldDist > 180)
                          || (rawExpectedWorldDist > 600 && ratio < 0.05 && actualWorldDist < 120);
        if (isZeroMove)
        {
            _logger.LogWarning(
                "[GeminiDrag] 拖动未生效（实测位移 {Actual:0}, ratio={Ratio:0.000}, 期望 {Exp:0}），拉黑起点({SX:0},{SY:0})重选跑道",
                actualWorldDist, ratio, rawExpectedWorldDist, startPt.X, startPt.Y);

            probe?.RecordDrag();

            return new DragStepOutcome(
                false,
                true,
                false,
                actualWorldDist >= 35 ? recognizedCenter : currentCenter,
                rawExpectedWorldDist,
                actualWorldDist,
                ratio,
                cosine,
                startPt,
                Occlusions: settledOcclusions);
        }

        // 7. 异常跳变拦截（基于仿射预测中心比较，杜绝误判或 1-NN 幻觉）
        double jumpFromPred = Math.Sqrt(
            Math.Pow(recognizedCenter.X - predictedCenter.X, 2) +
            Math.Pow(recognizedCenter.Y - predictedCenter.Y, 2));
        double maxJumpDist = isTeyvatMap
            ? Math.Max(350, rawExpectedWorldDist * 0.45)
            : Math.Max(350, rawExpectedWorldDist * 0.85);
        double maxRatio = isTeyvatMap ? 1.25 : 1.65;
        bool isAnomaly = jumpFromPred > maxJumpDist
                         || (rawExpectedWorldDist > 600 && (ratio > maxRatio || (actualWorldDist > 120 && cosine < 0.65)));

        if (isAnomaly)
        {
            probe?.RecordDrag();

            throw new MapPositionNotRecognizedException(
                $"拖动后定位坐标异常跳跃(dist={jumpFromPred:0}, ratio={ratio:0.00}, cos={cosine:0.00})");
        }

        // 8. 正常有效移动：分地图与缩放档 EMA 自校准仿射斜率
        var (effKey, defaultSlope, dzPx, minClamp, maxClamp) = GetPhysicsProfile(mapName, currentZoom);
        if (!string.IsNullOrEmpty(effKey) && dragLenPx >= dzPx + 120.0 && cosine >= 0.88)
        {
            double actualPx = actualWorldDist * _effectiveMapScaleFactor / effectiveZoom;
            double measuredSlope = actualPx / Math.Max(80.0, dragLenPx - dzPx);
            if (measuredSlope >= minClamp && measuredSlope <= maxClamp)
            {
                lock (EfficiencyLock)
                {
                    bool hasPrior = MapSlopeRatios.TryGetValue(effKey, out double cur);
                    double alpha = !hasPrior && dragLenPx > 350.0 ? 0.50 : 0.25;
                    double baseSlope = hasPrior ? cur : defaultSlope;
                    MapSlopeRatios[effKey] = Math.Clamp(baseSlope * (1.0 - alpha) + measuredSlope * alpha, minClamp, maxClamp);
                }
            }
        }

        probe?.RecordDrag();
        _logger.LogDebug(
            "[GeminiDrag] step={Iter} zoom={Zoom:0.00} start=({Sx:0},{Sy:0}) needPx={Need:0} dragPx={Drag:0}/{MaxR:0} actualW={ActW:0} ratio={Ratio:0.00} cos={Cos:0.00}",
            iteration + 1,
            currentZoom,
            startPt.X,
            startPt.Y,
            needLen1080,
            dragLenPx,
            runway.MaxAvailableRunwayPx1080,
            actualWorldDist,
            ratio,
            cosine);

        return new DragStepOutcome(
            true,
            false,
            false,
            recognizedCenter,
            rawExpectedWorldDist,
            actualWorldDist,
            ratio,
            cosine,
            startPt,
            UsedDeadReckon: false,
            VerifiedRect: verifiedRect,
            Occlusions: settledOcclusions);
    }

    private static double[] GenerateCosineStepWeights(int steps)
    {
        var weights = new double[steps];
        double sum = 0;
        for (int i = 0; i < steps; i++)
        {
            weights[i] = Math.Cos(i * Math.PI / (2.0 * steps));
            sum += weights[i];
        }

        for (int i = 0; i < steps; i++)
        {
            weights[i] /= sum;
        }

        return weights;
    }

    public DynamicBigMapOcclusions? CaptureCurrentOcclusions(int captureWidth, int captureHeight)
    {
        if (!TeleportClickSafeZone.IsStandard16By9(captureWidth, captureHeight))
        {
            return null;
        }

        try
        {
            using var frame = _runtime.CaptureToRectArea();
            using var scaleButton = frame.Find(_assets.MapScaleButtonRo);
            return scaleButton.IsExist() ? BigMapDynamicOcclusionDetector.DetectFrame(frame.SrcMat) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("[GeminiDrag] 读取动态遮挡帧失败: {Msg}", ex.Message);
            return null;
        }
    }

    public (RECT CaptureRect, RECT? DragBoundsRect) GetCurrentWindowAndDragBounds()
    {
        var realRect = GetRealCaptureRect();
        var dragBounds = GetEffectiveDragBounds(realRect);
        return (realRect, dragBounds);
    }

    private RECT GetRealCaptureRect()
    {
        var rect = SystemControl.GetCaptureRect(_runtime.Window.Handle);
        return rect.Width > 0 && rect.Height > 0 ? rect : _runtime.SystemInfo.CaptureAreaRect;
    }

    private RECT? GetEffectiveDragBounds(RECT realRect)
    {
        var hMon = User32.MonitorFromWindow(_runtime.Window.Handle, User32.MonitorFlags.MONITOR_DEFAULTTONEAREST);
        var mi = new User32.MONITORINFO { cbSize = (uint)Marshal.SizeOf<User32.MONITORINFO>() };
        if (!User32.GetMonitorInfo(hMon, ref mi))
        {
            return null;
        }

        return DragRunwayPlanner.ComputeEffectiveDragBounds(realRect, mi.rcMonitor, mi.rcWork);
    }

    private void MoveTo1080P(double x1080, double y1080, RECT realRect)
    {
        double realScaleX = Math.Max(1e-6, realRect.Width / 1920.0);
        double realScaleY = Math.Max(1e-6, realRect.Height / 1080.0);
        double desktopX = realRect.X + x1080 * realScaleX;
        double desktopY = realRect.Y + y1080 * realScaleY;

        var area = PrimaryScreen.WorkingArea;
        double absX = desktopX * 65535.0 / Math.Max(1, area.Width);
        double absY = desktopY * 65535.0 / Math.Max(1, area.Height);
        _runtime.Input.Foreground.Mouse.MoveMouseTo(absX, absY);
    }

    internal static bool TryCaptureCentralMapSamples(Mat srcMat, Span<Vec3b> dst)
    {
        if (srcMat is null || srcMat.Empty() || srcMat.Cols < 200 || srcMat.Rows < 200 || dst.Length < MapSamplePointCount)
        {
            return false;
        }

        int x0 = (int)(srcMat.Cols * 0.20);
        int x1 = (int)(srcMat.Cols * 0.40);
        int x2 = (int)(srcMat.Cols * 0.60);
        int x3 = (int)(srcMat.Cols * 0.80);
        int y0 = (int)(srcMat.Rows * 0.28);
        int y1 = (int)(srcMat.Rows * 0.50);
        int y2 = (int)(srcMat.Rows * 0.72);

        dst[0] = srcMat.At<Vec3b>(y0, x0);
        dst[1] = srcMat.At<Vec3b>(y0, x1);
        dst[2] = srcMat.At<Vec3b>(y0, x2);
        dst[3] = srcMat.At<Vec3b>(y0, x3);
        dst[4] = srcMat.At<Vec3b>(y1, x0);
        dst[5] = srcMat.At<Vec3b>(y1, x1);
        dst[6] = srcMat.At<Vec3b>(y1, x2);
        dst[7] = srcMat.At<Vec3b>(y1, x3);
        dst[8] = srcMat.At<Vec3b>(y2, x0);
        dst[9] = srcMat.At<Vec3b>(y2, x1);
        dst[10] = srcMat.At<Vec3b>(y2, x2);
        dst[11] = srcMat.At<Vec3b>(y2, x3);
        return true;
    }

    internal static bool IsMapSampleFlat(ReadOnlySpan<Vec3b> samples, int maxRange = 10)
    {
        if (samples.Length < MapSamplePointCount)
        {
            return false;
        }

        byte min0 = 255, min1 = 255, min2 = 255;
        byte max0 = 0, max1 = 0, max2 = 0;
        for (int i = 0; i < MapSamplePointCount; i++)
        {
            var s = samples[i];
            if (s.Item0 < min0) min0 = s.Item0;
            if (s.Item0 > max0) max0 = s.Item0;
            if (s.Item1 < min1) min1 = s.Item1;
            if (s.Item1 > max1) max1 = s.Item1;
            if (s.Item2 < min2) min2 = s.Item2;
            if (s.Item2 > max2) max2 = s.Item2;
        }

        return max0 - min0 <= maxRange
               && max1 - min1 <= maxRange
               && max2 - min2 <= maxRange;
    }

    internal static bool AreMapSamplesClose(ReadOnlySpan<Vec3b> a, ReadOnlySpan<Vec3b> b, int maxChannelDiff)
        => CountCloseMapSamples(a, b, maxChannelDiff) == MapSamplePointCount;

    internal static bool DidMapMoveBetweenSamples(
        ReadOnlySpan<Vec3b> before,
        ReadOnlySpan<Vec3b> after,
        int maxChannelDiff = 3,
        int maxCloseSamplesForMotion = 9)
        => before.Length >= MapSamplePointCount
           && after.Length >= MapSamplePointCount
           && CountCloseMapSamples(before, after, maxChannelDiff) <= maxCloseSamplesForMotion;

    internal static int CountCloseMapSamples(ReadOnlySpan<Vec3b> a, ReadOnlySpan<Vec3b> b, int maxChannelDiff)
    {
        if (a.Length < MapSamplePointCount || b.Length < MapSamplePointCount)
        {
            return 0;
        }

        int closeCount = 0;
        for (int i = 0; i < MapSamplePointCount; i++)
        {
            if (Math.Abs(a[i].Item0 - b[i].Item0) <= maxChannelDiff
                && Math.Abs(a[i].Item1 - b[i].Item1) <= maxChannelDiff
                && Math.Abs(a[i].Item2 - b[i].Item2) <= maxChannelDiff)
            {
                closeCount++;
            }
        }

        return closeCount;
    }

    private async Task<(bool ConfirmedMotion, bool HasSettledSamples)> WaitDragSettleAsync(
        Vec3b[]? sampleBefore,
        bool expectMotion,
        int minSettleMs,
        int stableTimeoutMs,
        Vec3b[] settledSamplesOut,
        Vec3b[]? initialPrevSamples = null)
    {
        long lastMotionTick = Stopwatch.GetTimestamp();
        var curSamples = new Vec3b[MapSamplePointCount];
        var prevSamples = new Vec3b[MapSamplePointCount];
        bool hasPrev = false;
        if (initialPrevSamples is { Length: >= MapSamplePointCount })
        {
            Array.Copy(initialPrevSamples, prevSamples, MapSamplePointCount);
            hasPrev = true;
        }

        // 阶段 A：确认拖动已真实触发画面滚动，避免快拖结束首帧尚未刷新就被判稳定
        if (expectMotion && sampleBefore is not null)
        {
            bool motionDetected = false;
            long motionDeadline = Environment.TickCount64 + _delays.DragMotionWaitMs;
            while (Environment.TickCount64 < motionDeadline)
            {
                _ct.ThrowIfCancellationRequested();
                try
                {
                    using var ra = _runtime.CaptureToRectArea();
                    if (TryCaptureCentralMapSamples(ra.SrcMat, curSamples)
                        && !AreMapSamplesClose(curSamples, sampleBefore, maxChannelDiff: 3))
                    {
                        lastMotionTick = Stopwatch.GetTimestamp();
                        Array.Copy(curSamples, prevSamples, MapSamplePointCount);
                        hasPrev = true;
                        motionDetected = true;
                        break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug("[GeminiDrag] 阶段A运动检测异常: {Msg}", ex.Message);
                }

                await PreciseDelayHelper.DelayAsync(_runtime, 15, _ct);
            }

            if (!motionDetected)
            {
                return (false, false);
            }
        }

        // 阶段 B：等待画面停稳，调用方在定位后补足最短刹车时长。
        const int requiredHits = 2;
        const int pollMs = 20;

        if (hasPrev)
        {
            await PreciseDelayHelper.DelayAsync(_runtime, pollMs, _ct);
        }

        long stableDeadline = Environment.TickCount64 + stableTimeoutMs;
        int hits = 0;
        while (Environment.TickCount64 < stableDeadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = _runtime.CaptureToRectArea();
                using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
                if (scaleBtn.IsExist() && TryCaptureCentralMapSamples(ra.SrcMat, curSamples))
                {
                    if (hasPrev && AreMapSamplesClose(curSamples, prevSamples, maxChannelDiff: 2))
                    {
                        if (++hits >= requiredHits
                            && Stopwatch.GetElapsedTime(lastMotionTick).TotalMilliseconds >= minSettleMs)
                        {
                            Array.Copy(curSamples, settledSamplesOut, MapSamplePointCount);
                            return (true, true);
                        }
                    }
                    else
                    {
                        hits = 0;
                        lastMotionTick = Stopwatch.GetTimestamp();
                    }

                    Array.Copy(curSamples, prevSamples, MapSamplePointCount);
                    hasPrev = true;
                }
                else
                {
                    hits = 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiDrag] 阶段B稳定检测异常: {Msg}", ex.Message);
                hits = 0;
            }

            await PreciseDelayHelper.DelayAsync(_runtime, pollMs, _ct);
        }

        if (hasPrev)
        {
            Array.Copy(prevSamples, settledSamplesOut, MapSamplePointCount);
        }

        return (true, hasPrev);
    }
}

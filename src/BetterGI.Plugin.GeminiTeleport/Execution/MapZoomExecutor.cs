using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 大地图缩放执行器：
/// 小幅度缩放优先使用滚轮，按步距偏差调整 EMA 收敛速度；大幅度缩放和滚轮兜底使用滑块。
/// 操作档位控制滚轮和滑块节奏，识别档位控制滚轮和滑块缩放后的画面停稳等待。
/// </summary>
internal sealed class MapZoomExecutor
{
    private const int ZoomButtonX1080 = 47;
    internal const int MaxWheelNotchesSingleShot = 10;
    private static readonly object CalibLock = new();
    private static double _wheelZoomPerNotch = 0.085;
    private static double _sliderBiasZoom = 0.0;

    private readonly GameRuntime _runtime;
    private readonly TpConfig _tpConfig;
    private readonly GeminiTeleportSettings _settings;
    private readonly ILogger _logger;
    private readonly CancellationToken _ct;
    private readonly GeminiDelayProfile _delays;

    public MapZoomExecutor(
        GameRuntime runtime,
        TpConfig tpConfig,
        GeminiTeleportSettings settings,
        GeminiDelayProfile delays,
        ILogger logger,
        CancellationToken ct)
    {
        _runtime = runtime;
        _tpConfig = tpConfig;
        _settings = settings;
        _logger = logger;
        _ct = ct;
        _delays = delays;
    }

    public static double CurrentWheelZoomPerNotch
    {
        get
        {
            lock (CalibLock)
            {
                return _wheelZoomPerNotch;
            }
        }
    }

    private static double CurrentSliderBiasZoom
    {
        get
        {
            lock (CalibLock)
            {
                return _sliderBiasZoom;
            }
        }
    }

    public async Task<double> AdjustZoomAsync(
        double currentZoom,
        double targetZoom,
        Func<double> measureZoom,
        TeleportProbeSession? probe = null)
    {
        targetZoom = Math.Clamp(targetZoom, 1.0d, 6.0d);
        if (!double.IsFinite(currentZoom) || currentZoom < 1.0d || currentZoom > 6.0d)
        {
            currentZoom = measureZoom();
        }

        if (Math.Abs(currentZoom - targetZoom) <= _tpConfig.PrecisionThreshold)
        {
            return currentZoom;
        }

        double delta = Math.Abs(targetZoom - currentZoom);
        int estNotches = (int)Math.Round(delta / Math.Max(0.02, CurrentWheelZoomPerNotch));
        if (_settings.EnableWheelZoom && delta <= _settings.WheelZoomMaxDelta && estNotches <= MaxWheelNotchesSingleShot)
        {
            double afterWheel = await AdjustByWheelAsync(currentZoom, targetZoom, measureZoom, probe);
            double remaining = Math.Abs(afterWheel - targetZoom);
            if (remaining <= Math.Max(_tpConfig.PrecisionThreshold, 0.12d))
            {
                return afterWheel;
            }

            // 仍未到位（如误差偏大或需要继续微调）
            if (remaining <= _settings.WheelZoomMaxDelta && Math.Abs(afterWheel - currentZoom) >= 0.03d)
            {
                afterWheel = await AdjustByWheelAsync(afterWheel, targetZoom, measureZoom, probe);
                if (Math.Abs(afterWheel - targetZoom) <= Math.Max(_tpConfig.PrecisionThreshold, 0.12d))
                {
                    return afterWheel;
                }
            }

            _logger.LogDebug("[GeminiZoom] 滚轮未完全到位({Cur:0.00}→{Target:0.00})，回退滑块补齐", afterWheel, targetZoom);
            return await AdjustBySliderAsync(afterWheel, targetZoom, measureZoom, probe);
        }

        return await AdjustBySliderAsync(currentZoom, targetZoom, measureZoom, probe);
    }

    private async Task<double> AdjustByWheelAsync(
        double currentZoom,
        double targetZoom,
        Func<double> measureZoom,
        TeleportProbeSession? probe)
    {
        var sw = Stopwatch.StartNew();

        // 光标置于地图安全中心再滚动
        MoveTo1080P(960, 540);
        await PreciseDelayHelper.DelayAsync(_runtime, _delays.WheelPreScrollDelayMs, _ct);

        // 缩放语义：1.0 最大(放大), 6.0 最小(缩小)；向下滚(-1)增大 zoomLevel，向上滚(+1)减小 zoomLevel
        int sign = targetZoom > currentZoom ? -1 : 1;
        double perNotch = CurrentWheelZoomPerNotch;
        int notches = Math.Clamp((int)Math.Round(Math.Abs(targetZoom - currentZoom) / Math.Max(0.02, perNotch)), 1, MaxWheelNotchesSingleShot);

        int intervalMs = _delays.WheelNotchIntervalMs;
        for (int i = 0; i < notches; i++)
        {
            _ct.ThrowIfCancellationRequested();
            _runtime.Input.Foreground.Mouse.VerticalScroll(sign);
            if (i + 1 < notches)
            {
                await PreciseDelayHelper.DelayAsync(_runtime, intervalMs, _ct);
            }
        }

        await PreciseDelayHelper.DelayAsync(_runtime, _delays.WheelSettleMs, _ct);
        double afterZoom = measureZoom();
        double actualDelta = afterZoom - currentZoom;

        if (actualDelta * (targetZoom - currentZoom) > 0 && Math.Abs(actualDelta) >= 0.03d)
        {
            double measuredPerNotch = Math.Clamp(Math.Abs(actualDelta) / notches, 0.02d, 0.25d);
            lock (CalibLock)
            {
                double relDiff = Math.Abs(measuredPerNotch - _wheelZoomPerNotch) / Math.Max(0.02d, _wheelZoomPerNotch);
                double alpha = relDiff > 0.25d ? 0.7d : 0.3d;
                _wheelZoomPerNotch = Math.Clamp(_wheelZoomPerNotch * (1.0d - alpha) + measuredPerNotch * alpha, 0.02d, 0.25d);
            }
        }

        sw.Stop();
        probe?.RecordZoom("wheel", currentZoom, targetZoom, afterZoom, notches, sw.Elapsed.TotalMilliseconds);
        return afterZoom;
    }

    public async Task<double> AdjustBySliderAsync(
        double currentZoom,
        double targetZoom,
        Func<double> measureZoom,
        TeleportProbeSession? probe = null)
    {
        var sw = Stopwatch.StartNew();
        currentZoom = Math.Clamp(currentZoom, 1.0d, 6.0d);
        targetZoom = Math.Clamp(targetZoom, 1.0d, 6.0d);
        double bias = (targetZoom > 1.05d && targetZoom < 5.95d) ? CurrentSliderBiasZoom : 0.0d;
        double aimedZoom = Math.Clamp(targetZoom - bias, 1.0d, 6.0d);

        double initialY = _tpConfig.ZoomStartY + (_tpConfig.ZoomEndY - _tpConfig.ZoomStartY) * (currentZoom - 1.0d) / 5.0d;
        double targetY = _tpConfig.ZoomStartY + (_tpConfig.ZoomEndY - _tpConfig.ZoomStartY) * (aimedZoom - 1.0d) / 5.0d;
        double sliderX = ZoomButtonX1080 + 10.0d;

        double zoomDelta = Math.Abs(currentZoom - targetZoom);
        var sampleBefore = new Vec3b[MapDragExecutor.MapSamplePointCount];
        bool hasSampleBefore = TryCaptureSliderCanvasSamples(sampleBefore);
        bool sampleIsFlat = hasSampleBefore && MapDragExecutor.IsMapSampleFlat(sampleBefore);
        int opDelay = _delays.OperationStepDelayMs;

        MoveTo1080P(sliderX, initialY);
        await PreciseDelayHelper.DelayAsync(_runtime, opDelay, _ct);
        try
        {
            _runtime.Input.Foreground.Mouse.LeftButtonDown();
            await PreciseDelayHelper.DelayAsync(_runtime, opDelay, _ct);
            MoveTo1080P(sliderX, targetY);
            await PreciseDelayHelper.DelayAsync(_runtime, opDelay, _ct);
        }
        finally
        {
            _runtime.Input.Foreground.Mouse.LeftButtonUp();
        }

        await PreciseDelayHelper.DelayAsync(_runtime, opDelay, _ct);
        MoveTo1080P(960, 540);
        await PreciseDelayHelper.DelayAsync(_runtime, _delays.SliderPostMoveSettleMs, _ct);
        await WaitSliderCanvasSettleAsync(hasSampleBefore ? sampleBefore : null, sampleIsFlat, zoomDelta);

        double afterZoom = measureZoom();
        if (targetZoom > 1.15d && targetZoom < 5.85d && Math.Abs(afterZoom - targetZoom) <= 0.35d)
        {
            double observedBias = Math.Clamp(afterZoom - aimedZoom, -0.18d, 0.18d);
            lock (CalibLock)
            {
                _sliderBiasZoom = Math.Clamp(_sliderBiasZoom * 0.4 + observedBias * 0.6, -0.18d, 0.18d);
            }
        }

        sw.Stop();
        probe?.RecordZoom("slider", currentZoom, targetZoom, afterZoom, 0, sw.Elapsed.TotalMilliseconds);
        return afterZoom;
    }

    private async Task WaitSliderCanvasSettleAsync(Vec3b[]? sampleBefore, bool sampleIsFlat, double zoomDelta)
    {
        if (zoomDelta < 0.15d)
        {
            return;
        }

        var curSamples = new Vec3b[MapDragExecutor.MapSamplePointCount];
        var prevSamples = new Vec3b[MapDragExecutor.MapSamplePointCount];
        bool hasPrev = false;

        // 滑块已到位时画布可能还没开始缩放，先用拖动前的样本确认运动。
        if (sampleBefore is not null && !sampleIsFlat && zoomDelta >= 0.25d)
        {
            long motionStartTick = Stopwatch.GetTimestamp();
            int motionWaitMs = _delays.SliderZoomMotionWaitMs;
            while (Stopwatch.GetElapsedTime(motionStartTick).TotalMilliseconds < motionWaitMs)
            {
                if (TryCaptureSliderCanvasSamples(curSamples)
                    && MapDragExecutor.CountCloseMapSamples(curSamples, sampleBefore, maxChannelDiff: 3) <= 9)
                {
                    (curSamples, prevSamples) = (prevSamples, curSamples);
                    hasPrev = true;
                    break;
                }

                await PreciseDelayHelper.DelayAsync(_runtime, 15, _ct);
            }

            if (!hasPrev)
            {
                return;
            }
        }

        bool isLargeZoom = zoomDelta >= 1.2d;
        int minSettleMs = _delays.GetSliderZoomMinSettleMs(isLargeZoom);
        int stableTimeoutMs = _delays.GetSliderZoomStableTimeoutMs(isLargeZoom);
        const int pollMs = 20;
        int hits = 0;
        long settleStartTick = Stopwatch.GetTimestamp();

        if (hasPrev)
        {
            await PreciseDelayHelper.DelayAsync(_runtime, pollMs, _ct);
        }

        // 相邻帧至少 10 点一致，允许少量地名或图标渐显。
        while (Stopwatch.GetElapsedTime(settleStartTick).TotalMilliseconds < stableTimeoutMs)
        {
            if (TryCaptureSliderCanvasSamples(curSamples))
            {
                hits = hasPrev && MapDragExecutor.CountCloseMapSamples(curSamples, prevSamples, maxChannelDiff: 3) >= 10
                    ? hits + 1
                    : 0;
                if (hits >= 2 && Stopwatch.GetElapsedTime(settleStartTick).TotalMilliseconds >= minSettleMs)
                {
                    return;
                }

                (curSamples, prevSamples) = (prevSamples, curSamples);
                hasPrev = true;
            }
            else
            {
                hits = 0;
                hasPrev = false;
            }

            await PreciseDelayHelper.DelayAsync(_runtime, pollMs, _ct);
        }
    }

    private bool TryCaptureSliderCanvasSamples(Span<Vec3b> samples)
    {
        _ct.ThrowIfCancellationRequested();
        try
        {
            using var snapshot = _runtime.CaptureToRectArea();
            return MapDragExecutor.TryCaptureCentralMapSamples(snapshot.SrcMat, samples);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "[GeminiZoom] 滑块缩放画布采样失败");
            return false;
        }
    }

    public void MoveTo1080P(double x1080, double y1080)
        => FastInputHelper.MoveTo1080P(_runtime, x1080, y1080);
}

using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 大地图缩放执行器：
/// - 小幅度缩放（|Δz| ≤ WheelZoomMaxDelta 且开启滚轮）优先采用鼠标滚轮并做步距 EMA 自校准（65ms 停稳）；
/// - 大幅度缩放或滚轮兜底采用实时窗口坐标滑块拖动（默认 25ms/步，约 130ms 完成）。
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
    private readonly double _extraDelayFactor;

    public MapZoomExecutor(
        GameRuntime runtime,
        TpConfig tpConfig,
        GeminiTeleportSettings settings,
        ILogger logger,
        CancellationToken ct)
    {
        _runtime = runtime;
        _tpConfig = tpConfig;
        _settings = settings;
        _logger = logger;
        _ct = ct;
        _extraDelayFactor = settings.MapZoomDistanceForce > 0 ? 1.0 + settings.MapZoomDistanceForce * 0.2 : 1.0;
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
        int estNotches = (int)Math.Round(delta / Math.Max(0.04, CurrentWheelZoomPerNotch));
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

            _logger.LogWarning("[GeminiFallback] 滚轮缩放未完全到位({Cur:0.00}→{Target:0.00})，降级走滑块补齐", afterWheel, targetZoom);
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
        await PreciseDelayHelper.DelayAsync(_runtime, ApplyExtra(10), _ct);

        // 缩放语义：1.0 最大(放大), 6.0 最小(缩小)；向下滚(-1)增大 zoomLevel，向上滚(+1)减小 zoomLevel
        int sign = targetZoom > currentZoom ? -1 : 1;
        double perNotch = CurrentWheelZoomPerNotch;
        int notches = Math.Clamp((int)Math.Round(Math.Abs(targetZoom - currentZoom) / Math.Max(0.04, perNotch)), 1, MaxWheelNotchesSingleShot);

        int intervalMs = ApplyExtra(10);
        for (int i = 0; i < notches; i++)
        {
            _ct.ThrowIfCancellationRequested();
            _runtime.Input.Foreground.Mouse.VerticalScroll(sign);
            if (i + 1 < notches)
            {
                await PreciseDelayHelper.DelayAsync(_runtime, intervalMs, _ct);
            }
        }

        await PreciseDelayHelper.DelayAsync(_runtime, ApplyExtra(65), _ct);
        double afterZoom = measureZoom();
        double actualDelta = afterZoom - currentZoom;

        if (actualDelta * (targetZoom - currentZoom) > 0 && Math.Abs(actualDelta) >= 0.03d)
        {
            double measuredPerNotch = Math.Clamp(Math.Abs(actualDelta) / notches, 0.04d, 0.20d);
            lock (CalibLock)
            {
                _wheelZoomPerNotch = _wheelZoomPerNotch * 0.7 + measuredPerNotch * 0.3;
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

        int opDelay = ApplyExtra(_settings.TeleportOperationDelayMilliseconds);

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
        await PreciseDelayHelper.DelayAsync(_runtime, ApplyExtra(15), _ct);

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

    public void MoveTo1080P(double x1080, double y1080)
        => FastInputHelper.MoveTo1080P(_runtime, x1080, y1080);

    private int ApplyExtra(int baseMs) => PreciseDelayHelper.ApplyExtraDelay(baseMs, _extraDelayFactor);
}

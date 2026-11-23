using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Helpers;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGI.Plugin.GeminiTeleport;

internal enum AreaSwitchKind
{
    StandaloneOrRecovery,
    TeyvatSameMap,
    CrossToIndependentMap,
    IndependentToTeyvat,
}

internal readonly record struct AreaSwitchResult(
    double ZoomAfter,
    long ClickDownTick,
    AreaSwitchKind Kind);

/// <summary>
/// 大地图区域切换执行器：
/// 全程使用 20ms 前景极速点击，开抽屉后直接按 15ms 轮询地区模板（约 160ms 命中），
/// 未命中则回退右侧 1/3 OCR，点击地区后按切换类型和后续动作等待解锁。
/// </summary>
internal sealed class AreaSwitchExecutor
{
    public const double IndependentToTeyvatResetZoom = 2.46d;
    public const int TeyvatDirectClickOrZoomReadyAfterClickMs = 160;
    public const int TeyvatPostDrawerCloseSettleMs = 25;
    public const int CrossMapDragOrZoomReadyAfterClickMs = 200;
    public const int CrossMapDirectClickOrLocateReadyAfterClickMs = 450;
    public const int TeyvatDragReadyAfterClickMs = 475;

    private readonly GameRuntime _runtime;
    private readonly GeminiTeleportSettings _settings;
    private readonly GeminiTeleportAssets _assets;
    private readonly SwitchAreaRegionAssets _switchAssets;
    private readonly CultureInfo _cultureInfo;
    private readonly Microsoft.Extensions.Localization.IStringLocalizer _stringLocalizer;
    private readonly ILogger _logger;
    private readonly CancellationToken _ct;
    private readonly double _extraDelayFactor;
    private readonly Rect _captureRect;

    public AreaSwitchExecutor(
        GameRuntime runtime,
        GeminiTeleportSettings settings,
        GeminiTeleportAssets assets,
        SwitchAreaRegionAssets switchAssets,
        CultureInfo cultureInfo,
        Microsoft.Extensions.Localization.IStringLocalizer stringLocalizer,
        ILogger logger,
        CancellationToken ct)
    {
        _runtime = runtime;
        _settings = settings;
        _assets = assets;
        _switchAssets = switchAssets;
        _cultureInfo = cultureInfo;
        _stringLocalizer = stringLocalizer;
        _logger = logger;
        _ct = ct;
        _extraDelayFactor = settings.MapZoomDistanceForce > 0 ? 1.0 + settings.MapZoomDistanceForce * 0.2 : 1.0;
        _captureRect = runtime.SystemInfo.ScaleMax1080PCaptureRect;
    }

    public async Task<AreaSwitchResult> SwitchAreaAsync(
        string areaName,
        Func<double> measureZoom,
        Func<int, Task> waitMapStableAsync,
        TeleportProbeSession? probe = null,
        double? knownZoomBefore = null,
        AreaSwitchKind switchKind = AreaSwitchKind.StandaloneOrRecovery)
    {
        var sw = Stopwatch.StartNew();
        double zoomBefore = knownZoomBefore ?? (probe is { Enabled: true } ? TryMeasureZoom(measureZoom, 0) : 0);

        double btnScale = _runtime.SystemInfo.ZoomOutMax1080PRatio;
        double openBtnX = _captureRect.Width - 80.0 * btnScale;
        double openBtnY = _captureRect.Height - 62.0 * btnScale;
        await FastInputHelper.FastClickCaptureAsync(
            _runtime,
            _captureRect.Width,
            _captureRect.Height,
            openBtnX,
            openBtnY,
            preDownMs: FastInputHelper.DefaultPreDownMs,
            holdMs: FastInputHelper.DefaultClickHoldMs,
            _ct);

        await PreciseDelayHelper.DelayAsync(_runtime, ApplyExtra(100), _ct);

        Rect? targetHitRect = null;
        int hitCapWidth = _captureRect.Width;
        int hitCapHeight = _captureRect.Height;
        long? whiteCloseSeenTick = null;
        long pollDeadline = Environment.TickCount64 + ApplyExtra(1000);
        bool usedOcr = false;

        while (Environment.TickCount64 < pollDeadline)
        {
            _ct.ThrowIfCancellationRequested();
            using var ra = _runtime.CaptureToRectArea();
            Rect? templateHit = _switchAssets.MatchInAllCells(ra, areaName);
            if (templateHit.HasValue)
            {
                targetHitRect = templateHit.Value;
                hitCapWidth = ra.Width;
                hitCapHeight = ra.Height;
                break;
            }

            using var closeBtn = ra.Find(_assets.MapCloseButtonWhiteRo);
            if (closeBtn.IsExist())
            {
                whiteCloseSeenTick ??= Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(whiteCloseSeenTick.Value).TotalMilliseconds >= ApplyExtra(220))
                {
                    Rect? ocrHit = TryFindAreaByOcr(ra, areaName);
                    if (ocrHit.HasValue)
                    {
                        targetHitRect = ocrHit.Value;
                        hitCapWidth = ra.Width;
                        hitCapHeight = ra.Height;
                        usedOcr = true;
                        break;
                    }
                }
            }

            await PreciseDelayHelper.DelayAsync(_runtime, 15, _ct);
        }

        if (!targetHitRect.HasValue)
        {
            using var raOcr = _runtime.CaptureToRectArea();
            Rect? ocrHit = TryFindAreaByOcr(raOcr, areaName);
            if (ocrHit.HasValue)
            {
                targetHitRect = ocrHit.Value;
                hitCapWidth = raOcr.Width;
                hitCapHeight = raOcr.Height;
                usedOcr = true;
            }
        }

        if (!targetHitRect.HasValue)
        {
            _logger.LogWarning("切换区域失败：{Country}", areaName);
            throw new Exception($"切换区域[{areaName}]失败");
        }

        _logger.LogInformation(usedOcr ? "切换区域（OCR）：{Country}" : "切换区域（模板匹配）：{Country}", areaName);

        var rect = targetHitRect.Value;
        long clickDownTick = await FastInputHelper.FastClickCaptureAsync(
            _runtime,
            hitCapWidth,
            hitCapHeight,
            rect.X + rect.Width / 2.0,
            rect.Y + rect.Height / 2.0,
            preDownMs: FastInputHelper.DefaultPreDownMs,
            holdMs: FastInputHelper.DefaultClickHoldMs,
            _ct);
        _logger.LogInformation("切换到区域：{Country}", areaName);

        await PreciseDelayHelper.DelayAsync(_runtime, ApplyExtra(85), _ct);
        await WaitMenuCloseButtonDisappearAsync(ApplyExtra(450));

        if (switchKind == AreaSwitchKind.TeyvatSameMap)
        {
            await PreciseDelayHelper.DelayAsync(_runtime, ApplyExtra(TeyvatPostDrawerCloseSettleMs), _ct);
        }
        else if (switchKind == AreaSwitchKind.StandaloneOrRecovery)
        {
            await waitMapStableAsync(ApplyExtra(350));
        }

        var result = new AreaSwitchResult(0, clickDownTick, switchKind);
        int requiredPostClickMs = switchKind switch
        {
            AreaSwitchKind.StandaloneOrRecovery => TeyvatDragReadyAfterClickMs,
            AreaSwitchKind.TeyvatSameMap => TeyvatDirectClickOrZoomReadyAfterClickMs,
            _ => CrossMapDragOrZoomReadyAfterClickMs,
        };
        await EnsurePostSwitchReadyAsync(result, requiredPostClickMs);

        double zoomAfter = switchKind switch
        {
            AreaSwitchKind.StandaloneOrRecovery => TryMeasureZoom(measureZoom, knownZoomBefore ?? IndependentToTeyvatResetZoom),
            AreaSwitchKind.IndependentToTeyvat => TryMeasureZoom(measureZoom, IndependentToTeyvatResetZoom),
            _ => knownZoomBefore is > 0 ? knownZoomBefore.Value : measureZoom(),
        };
        if (probe is { Enabled: true })
        {
            Point2f? expectedCenter = MapLazyAssets.Get().CountryPositions.TryGetValue(areaName, out var cp) && cp.Length >= 2
                ? new Point2f((float)cp[0], (float)cp[1])
                : null;
            sw.Stop();
            probe.RecordSwitchArea(
                areaName,
                knownZoomBefore ?? zoomBefore,
                zoomAfter,
                expectedCenter,
                null,
                sw.Elapsed.TotalMilliseconds);
        }

        return result with { ZoomAfter = zoomAfter };
    }

    public static int GetDirectClickOrLocateReadyAfterClickMs(AreaSwitchKind kind)
        => kind == AreaSwitchKind.TeyvatSameMap
            ? TeyvatDirectClickOrZoomReadyAfterClickMs
            : CrossMapDirectClickOrLocateReadyAfterClickMs;

    public async Task EnsurePostSwitchReadyAsync(AreaSwitchResult? lastSwitch, int requiredPostClickMs)
    {
        if (lastSwitch is not { ClickDownTick: > 0 } sw)
        {
            return;
        }

        int targetMs = ApplyExtra(requiredPostClickMs);
        double elapsedMs = Stopwatch.GetElapsedTime(sw.ClickDownTick).TotalMilliseconds;
        if (elapsedMs < targetMs)
        {
            await PreciseDelayHelper.DelayAsync(_runtime, (int)Math.Ceiling(targetMs - elapsedMs), _ct);
        }
    }

    private double TryMeasureZoom(Func<double> measureZoom, double fallback)
    {
        try
        {
            double zoom = measureZoom();
            return zoom is >= 1.0 and <= 6.0 ? zoom : fallback;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "[GeminiSwitch] 切区后读取缩放失败，使用 {Zoom:0.00}", fallback);
            return fallback;
        }
    }

    private Rect? TryFindAreaByOcr(ImageRegion ra, string areaName)
    {
        var list = ra.FindMulti(new RecognitionObject
        {
            RecognitionType = RecognitionTypes.Ocr,
            RegionOfInterest = new Rect(ra.Width * 2 / 3, 0, ra.Width / 3, ra.Height),
            ReplaceDictionary = new Dictionary<string, string[]>
            {
                ["渊下宫"] = ["渊下宮"],
            },
        });
        try
        {
            string localized = _stringLocalizer.WithCultureGet(_cultureInfo, areaName);
            var hit = list.OrderByDescending(r => r.Y).FirstOrDefault(r => r.Text.Contains(localized));
            return hit is null ? null : new Rect(hit.X, hit.Y, hit.Width, hit.Height);
        }
        finally
        {
            list.ForEach(r => r.Dispose());
        }
    }

    private async Task WaitMenuCloseButtonDisappearAsync(int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = _runtime.CaptureToRectArea();
                using var found = ra.Find(_assets.MapCloseButtonWhiteRo);
                if (!found.IsExist())
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiSwitch] 检测地区菜单关闭按钮异常: {Msg}", ex.Message);
            }

            await PreciseDelayHelper.DelayAsync(_runtime, 15, _ct);
        }
    }

    private int ApplyExtra(int baseMs) => PreciseDelayHelper.ApplyExtraDelay(baseMs, _extraDelayFactor);
}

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
/// 操作档位控制前景点击节奏。开抽屉后按 15ms 间隔轮询地区模板，未命中时回退右侧 1/3 OCR。
/// 识别档位控制抽屉检测与切区后的解锁门槛。
/// </summary>
internal sealed class AreaSwitchExecutor
{
    public const double IndependentToTeyvatResetZoom = 2.46d;

    private readonly GameRuntime _runtime;
    private readonly GeminiTeleportAssets _assets;
    private readonly SwitchAreaRegionAssets _switchAssets;
    private readonly CultureInfo _cultureInfo;
    private readonly Microsoft.Extensions.Localization.IStringLocalizer _stringLocalizer;
    private readonly ILogger _logger;
    private readonly CancellationToken _ct;
    private readonly GeminiDelayProfile _delays;
    private readonly Rect _captureRect;

    public AreaSwitchExecutor(
        GameRuntime runtime,
        GeminiDelayProfile delays,
        GeminiTeleportAssets assets,
        SwitchAreaRegionAssets switchAssets,
        CultureInfo cultureInfo,
        Microsoft.Extensions.Localization.IStringLocalizer stringLocalizer,
        ILogger logger,
        CancellationToken ct)
    {
        _runtime = runtime;
        _assets = assets;
        _switchAssets = switchAssets;
        _cultureInfo = cultureInfo;
        _stringLocalizer = stringLocalizer;
        _logger = logger;
        _ct = ct;
        _delays = delays;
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
            preDownMs: _delays.ClickPreDownMs,
            holdMs: _delays.ClickHoldMs,
            _ct);

        await PreciseDelayHelper.DelayAsync(_runtime, _delays.AreaDrawerOpenInitialDelayMs, _ct);

        Rect? targetHitRect = null;
        int hitCapWidth = _captureRect.Width;
        int hitCapHeight = _captureRect.Height;
        long? whiteCloseSeenTick = null;
        long pollDeadline = Environment.TickCount64 + _delays.AreaDrawerPollTimeoutMs;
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
                if (Stopwatch.GetElapsedTime(whiteCloseSeenTick.Value).TotalMilliseconds >= _delays.AreaDrawerOcrFallbackDelayMs)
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
            preDownMs: _delays.ClickPreDownMs,
            holdMs: _delays.ClickHoldMs,
            _ct);
        _logger.LogInformation("切换到区域：{Country}", areaName);

        await PreciseDelayHelper.DelayAsync(_runtime, _delays.AreaDrawerCloseInitialDelayMs, _ct);
        await WaitMenuCloseButtonDisappearAsync(_delays.AreaDrawerCloseTimeoutMs);

        if (switchKind == AreaSwitchKind.TeyvatSameMap)
        {
            await PreciseDelayHelper.DelayAsync(_runtime, _delays.TeyvatPostDrawerCloseSettleMs, _ct);
        }
        else if (switchKind == AreaSwitchKind.StandaloneOrRecovery)
        {
            await waitMapStableAsync(_delays.AreaStandaloneStableTimeoutMs);
        }

        var result = new AreaSwitchResult(0, clickDownTick, switchKind);
        int requiredPostClickMs = switchKind switch
        {
            AreaSwitchKind.StandaloneOrRecovery => _delays.TeyvatDragReadyAfterClickMs,
            AreaSwitchKind.TeyvatSameMap => _delays.TeyvatDirectClickOrZoomReadyAfterClickMs,
            _ => _delays.CrossMapDragOrZoomReadyAfterClickMs,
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

    public Task EnsureDirectClickOrLocateReadyAsync(AreaSwitchResult? lastSwitch)
        => lastSwitch is { } sw
            ? EnsurePostSwitchReadyAsync(sw, _delays.GetDirectClickOrLocateReadyAfterClickMs(sw.Kind))
            : Task.CompletedTask;

    public Task EnsureDragReadyAsync(AreaSwitchResult? lastSwitch)
        => lastSwitch is { } sw
            ? EnsurePostSwitchReadyAsync(sw, _delays.GetDragReadyAfterClickMs(sw.Kind))
            : Task.CompletedTask;

    public async Task EnsurePostSwitchReadyAsync(AreaSwitchResult? lastSwitch, int targetPostClickMs)
    {
        if (lastSwitch is not { ClickDownTick: > 0 } sw)
        {
            return;
        }

        double elapsedMs = Stopwatch.GetElapsedTime(sw.ClickDownTick).TotalMilliseconds;
        if (elapsedMs < targetPostClickMs)
        {
            await PreciseDelayHelper.DelayAsync(_runtime, (int)Math.Ceiling(targetPostClickMs - elapsedMs), _ct);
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
}

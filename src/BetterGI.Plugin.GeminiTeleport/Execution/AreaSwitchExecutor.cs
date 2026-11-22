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

/// <summary>
/// 大地图区域切换执行器：
/// 全程使用 20ms 前景极速点击，开抽屉后直接按 15ms 轮询地区模板（约 160ms 命中），
/// 未命中则回退右侧 1/3 OCR，并在点击起按后保证 >= 380ms（层岩巨渊 440ms）以避开切区后的输入锁定窗口。
/// </summary>
internal sealed class AreaSwitchExecutor
{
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

    public async Task<double> SwitchAreaAsync(
        string areaName,
        Func<double> measureZoom,
        Func<int, string?, Task> waitMapStableAsync,
        TeleportProbeSession? probe = null,
        double? knownZoomBefore = null)
    {
        var sw = Stopwatch.StartNew();
        double zoomBefore = knownZoomBefore ?? (probe is { Enabled: true } ? measureZoom() : 0);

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

        if (usedOcr)
        {
            _logger.LogWarning("[GeminiFallback] 切换区域[{Country}]模板未命中，降级走 OCR 识别", areaName);
        }
        else
        {
            _logger.LogInformation("切换区域（模板匹配）：{Country}", areaName);
        }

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
        await waitMapStableAsync(ApplyExtra(350), areaName);

        // 保证抽屉收起与大地图输入解锁最小间隔（实机测试 <268ms 后拖动会被吞输入，按 380ms/层岩 440ms 保底）
        int minPostClickMs = ApplyExtra(string.Equals(areaName, "层岩巨渊", StringComparison.Ordinal) ? 440 : 380);
        double elapsedSinceClick = Stopwatch.GetElapsedTime(clickDownTick).TotalMilliseconds;
        if (elapsedSinceClick < minPostClickMs)
        {
            await PreciseDelayHelper.DelayAsync(_runtime, (int)Math.Ceiling(minPostClickMs - elapsedSinceClick), _ct);
        }

        double zoomAfter = measureZoom();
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

        return zoomAfter;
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

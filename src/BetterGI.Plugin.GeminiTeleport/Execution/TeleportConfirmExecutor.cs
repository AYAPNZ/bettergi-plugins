using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Helpers;
using Fischless.GameCapture;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 传送点点击、按 F 触发传送确认及两阶段落地等待执行器：
/// - 操作档位控制前景点击节奏；
/// - 识别档位控制面板与渐变检测时机，按 F 后从同一时刻计算首次识别和补按门槛；
/// - 水下/地下跨层点击自动采用延长的面板超时；「添加标记」白底关闭按钮严禁误入二次选点，失手时原位居中补点；
/// - 触发传送后前 1200ms 零截图静默等待，随后按配置间隔（默认 200ms）轻量轮询主界面。
/// </summary>
internal sealed class TeleportConfirmExecutor
{
    private enum FastConfirmStatus
    {
        Entered,
        OptionListDetected,
        NonTeleportPanelDetected,
        Timeout,
    }

    private sealed class OptionCandidate
    {
        public required string IconType { get; init; }
        public required string Text { get; init; }
        public required Rect IconRect { get; init; }
        public required Rect ClickRect { get; init; }
    }

    private readonly GameRuntime _runtime;
    private readonly AllConfig _config;
    private readonly GeminiTeleportAssets _assets;
    private readonly BlessingOfTheWelkinMoonTask _welkinTask;
    private readonly ILogger _logger;
    private readonly CancellationToken _ct;
    private readonly GeminiDelayProfile _delays;
    private readonly Rect _captureRect;

    public TeleportConfirmExecutor(
        GameRuntime runtime,
        AllConfig config,
        GeminiDelayProfile delays,
        GeminiTeleportAssets assets,
        BlessingOfTheWelkinMoonTask welkinTask,
        ILogger logger,
        CancellationToken ct)
    {
        _runtime = runtime;
        _config = config;
        _assets = assets;
        _welkinTask = welkinTask;
        _logger = logger;
        _ct = ct;
        _delays = delays;
        _captureRect = runtime.SystemInfo.ScaleMax1080PCaptureRect;
    }

    internal static string GetCanonicalIconTypeFromFileName(string iconFileName)
    {
        return iconFileName switch
        {
            "TeleportWaypoint.png" or "MarkTransPointMoonTower.png" => "TeleportWaypoint",
            "StatueOfTheSeven.png" => "Goddess",
            "Domain.png" or "Domain2.png" => "Domain",
            "ObsidianTotemPole.png" => "NatlanObsidianTotemPole",
            "NodKraiMeetingPoint.png" => "NodKraiMeetingPoint",
            "SnezhnayaMeetingPoint.png" => "SnezhnayaMeetingPoint",
            "Train.png" => "Train",
            "TheCatsTail.png" => "TheCatsTail",
            "StygianOnslaught.png" => "StygianOnslaught",
            _ => iconFileName.Replace(".png", string.Empty, StringComparison.Ordinal),
        };
    }

    internal static string GetCanonicalTargetType(string? targetType)
    {
        return targetType switch
        {
            "OneTimeDomain" or "BlessDomain" or "ForgeryDomain" or "MasteryDomain" or "TrounceDomain" => "Domain",
            _ => targetType ?? string.Empty,
        };
    }

    internal static bool HasKnownChooseIconType(string? targetType)
    {
        return GetCanonicalTargetType(targetType) is
            "TeleportWaypoint" or
            "Goddess" or
            "Domain" or
            "NatlanObsidianTotemPole" or
            "NodKraiMeetingPoint" or
            "SnezhnayaMeetingPoint" or
            "Train" or
            "TheCatsTail" or
            "StygianOnslaught";
    }

    internal static bool ArePointsIndistinguishableInOptionList(GiTpPosition a, GiTpPosition b)
    {
        if (!string.Equals(GetCanonicalTargetType(a.Type), GetCanonicalTargetType(b.Type), StringComparison.Ordinal))
        {
            return false;
        }

        string nameA = NormalizeOptionText(a.Name);
        string nameB = NormalizeOptionText(b.Name);
        if (!string.IsNullOrEmpty(nameA) && !string.IsNullOrEmpty(nameB) && !string.Equals(nameA, nameB, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static string NormalizeOptionText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return new string(text.Where(ch =>
            !char.IsWhiteSpace(ch)
            && ch is not ('-' or '－' or '·' or '•' or '>' or '＞' or '「' or '」' or '『' or '』' or '[' or ']' or '(' or ')' or '（' or '）')).ToArray());
    }

    private static bool IsStrongNameMatch(string normalizedCandidate, string normalizedTarget)
    {
        if (string.IsNullOrEmpty(normalizedCandidate) || string.IsNullOrEmpty(normalizedTarget))
        {
            return false;
        }

        int minLen = Math.Min(normalizedCandidate.Length, normalizedTarget.Length);
        if (minLen >= 2
            && (string.Equals(normalizedCandidate, normalizedTarget, StringComparison.Ordinal)
                || normalizedCandidate.Contains(normalizedTarget, StringComparison.Ordinal)
                || normalizedTarget.Contains(normalizedCandidate, StringComparison.Ordinal)))
        {
            return true;
        }

        int overlap = normalizedCandidate.Count(ch => normalizedTarget.Contains(ch));
        return overlap >= 3 && overlap * 10 >= minLen * 6;
    }

    public void PressConfirmKey()
    {
        _runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_F);
    }

    public async Task ClickPointAndConfirmAsync(
        double clickX,
        double clickY,
        bool requireLoadingScreen,
        TeleportProbeSession? probe = null,
        GiTpPosition? targetTp = null,
        Func<Task<(double ClickX, double ClickY)?>>? recenterAndRecomputeClickAsync = null)
    {
        using (probe?.MeasureStage("ClickAndConfirm"))
        {
            await FastInputHelper.FastClickCaptureAsync(
                _runtime,
                _captureRect.Width,
                _captureRect.Height,
                clickX,
                clickY,
                preDownMs: _delays.ClickPreDownMs,
                holdMs: _delays.ClickHoldMs,
                _ct);

            var status = await FastConfirmByFKeyAsync();
            if (status == FastConfirmStatus.OptionListDetected)
            {
                await PreciseDelayHelper.DelayAsync(_runtime, _delays.OptionListPopupDelayMs, _ct);
                using var raOpt = _runtime.CaptureToRectArea();
                await ClickTpPointFromUiAsync(raOpt, targetTp, probe);
            }
            else if (status != FastConfirmStatus.Entered)
            {
                bool hasTpBtn = false;
                bool hasOptionList = false;
                bool hasTpBtnOrOptions = false;
                bool hasWhiteClose = false;
                using (var raCheck = _runtime.CaptureToRectArea())
                using (var tpBtn = raCheck.Find(_assets.TeleportButtonRo))
                using (var mapClose = raCheck.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", raCheck)))
                using (var whiteClose = raCheck.Find(_assets.MapCloseButtonWhiteRo))
                {
                    hasWhiteClose = whiteClose.IsExist();
                    hasTpBtn = tpBtn.IsExist();
                    hasOptionList = !hasTpBtn && mapClose.IsEmpty() && !hasWhiteClose && HasAnyMapChooseIcon(raCheck);
                    hasTpBtnOrOptions = hasTpBtn || hasOptionList;
                    if (hasTpBtn)
                    {
                        await ClickTpPointFromUiAsync(raCheck, targetTp, probe);
                    }
                }

                if (hasOptionList)
                {
                    await PreciseDelayHelper.DelayAsync(_runtime, _delays.OptionListPopupDelayMs, _ct);
                    using var raOptCheck = _runtime.CaptureToRectArea();
                    await ClickTpPointFromUiAsync(raOptCheck, targetTp, probe);
                }

                if (!hasTpBtnOrOptions)
                {
                    if (hasWhiteClose)
                    {
                        await DismissWhitePanelIfOpenAsync(knownWhiteCloseOpen: true);
                    }

                    double clickX1080 = clickX * 1920.0 / Math.Max(1, _captureRect.Width);
                    double clickY1080 = clickY * 1080.0 / Math.Max(1, _captureRect.Height);
                    bool isNearEdge = clickX1080 < 420.0 || clickX1080 > 1500.0 || clickY1080 < 180.0 || clickY1080 > 900.0;
                    bool confirmed = false;

                    if (!isNearEdge)
                    {
                        double fallbackY = Math.Max(1.0, clickY - 10.0 * _runtime.SystemInfo.ZoomOutMax1080PRatio);
                        _logger.LogDebug("[GeminiConfirm] 精确中心点击未命中传送面板，关闭弹层后改点微偏上方(-10px)({X:0},{Y:0})", clickX, fallbackY);
                        await FastInputHelper.FastClickCaptureAsync(
                            _runtime,
                            _captureRect.Width,
                            _captureRect.Height,
                            clickX,
                            fallbackY,
                            preDownMs: _delays.ClickPreDownMs,
                            holdMs: _delays.ClickHoldMs,
                            _ct);

                        var fallbackStatus = await FastConfirmByFKeyAsync();
                        if (fallbackStatus == FastConfirmStatus.Entered)
                        {
                            confirmed = true;
                        }
                        else if (fallbackStatus == FastConfirmStatus.OptionListDetected)
                        {
                            await PreciseDelayHelper.DelayAsync(_runtime, _delays.OptionListPopupDelayMs, _ct);
                            using var raOpt2 = _runtime.CaptureToRectArea();
                            await ClickTpPointFromUiAsync(raOpt2, targetTp, probe);
                            confirmed = true;
                        }
                        else
                        {
                            bool hasTpBtn2 = false;
                            bool hasOptionList2 = false;
                            bool canTryFallbackUi = false;
                            bool fallbackWhiteClose = false;
                            using (var raFallback2 = _runtime.CaptureToRectArea())
                            using (var tpBtn2 = raFallback2.Find(_assets.TeleportButtonRo))
                            using (var mapClose2 = raFallback2.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", raFallback2)))
                            using (var whiteClose2 = raFallback2.Find(_assets.MapCloseButtonWhiteRo))
                            {
                                fallbackWhiteClose = whiteClose2.IsExist();
                                hasTpBtn2 = tpBtn2.IsExist();
                                hasOptionList2 = !hasTpBtn2 && mapClose2.IsEmpty() && !fallbackWhiteClose && HasAnyMapChooseIcon(raFallback2);
                                canTryFallbackUi = hasTpBtn2 || hasOptionList2;
                                if (hasTpBtn2)
                                {
                                    await ClickTpPointFromUiAsync(raFallback2, targetTp, probe);
                                    confirmed = true;
                                }
                            }

                            if (hasOptionList2)
                            {
                                await PreciseDelayHelper.DelayAsync(_runtime, _delays.OptionListPopupDelayMs, _ct);
                                using var raOptFallback2 = _runtime.CaptureToRectArea();
                                await ClickTpPointFromUiAsync(raOptFallback2, targetTp, probe);
                                confirmed = true;
                            }

                            if (!confirmed && fallbackWhiteClose)
                            {
                                await DismissWhitePanelIfOpenAsync(knownWhiteCloseOpen: true);
                            }
                        }
                    }

                    if (!confirmed)
                    {
                        if (recenterAndRecomputeClickAsync is not null)
                        {
                            _logger.LogDebug("[GeminiConfirm] 点击未命中({EdgeFlag})，尝试原位拖回屏幕中心重精定位后再点",
                                isNearEdge ? "近屏幕边缘" : "已试-10px");
                            await DismissWhitePanelIfOpenAsync();
                            var recentered = await recenterAndRecomputeClickAsync();
                            if (recentered is not (double rx, double ry))
                            {
                                throw new TpPointNotActivate("原位回中重精定位未能将传送点拉入安全区");
                            }

                            await FastInputHelper.FastClickCaptureAsync(
                                _runtime,
                                _captureRect.Width,
                                _captureRect.Height,
                                rx,
                                ry,
                                preDownMs: _delays.ClickPreDownMs,
                                holdMs: _delays.ClickHoldMs,
                                _ct);

                            var recStatus = await FastConfirmByFKeyAsync();
                            if (recStatus == FastConfirmStatus.OptionListDetected)
                            {
                                await PreciseDelayHelper.DelayAsync(_runtime, _delays.OptionListPopupDelayMs, _ct);
                                using var raOpt3 = _runtime.CaptureToRectArea();
                                await ClickTpPointFromUiAsync(raOpt3, targetTp, probe);
                            }
                            else if (recStatus != FastConfirmStatus.Entered)
                            {
                                bool needOptionListDelay = false;
                                using (var raFallback3 = _runtime.CaptureToRectArea())
                                using (var tpBtn3 = raFallback3.Find(_assets.TeleportButtonRo))
                                using (var mapClose3 = raFallback3.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", raFallback3)))
                                using (var whiteClose3 = raFallback3.Find(_assets.MapCloseButtonWhiteRo))
                                {
                                    if (!tpBtn3.IsExist() && mapClose3.IsEmpty() && !whiteClose3.IsExist() && HasAnyMapChooseIcon(raFallback3))
                                    {
                                        needOptionListDelay = true;
                                    }
                                    else
                                    {
                                        await ClickTpPointFromUiAsync(raFallback3, targetTp, probe);
                                    }
                                }

                                if (needOptionListDelay)
                                {
                                    await PreciseDelayHelper.DelayAsync(_runtime, _delays.OptionListPopupDelayMs, _ct);
                                    using var raOptFallback3 = _runtime.CaptureToRectArea();
                                    await ClickTpPointFromUiAsync(raOptFallback3, targetTp, probe);
                                }
                            }
                        }
                        else
                        {
                            throw new TpPointNotActivate("点击未命中传送点或弹出非传送面板");
                        }
                    }
                }
            }
        }

        probe?.MarkActionCompleted();

        using (probe?.MeasureStage("WaitForCompletion"))
        {
            await WaitForTeleportCompletionAsync(requireLoadingScreen);
        }
    }

    private async Task DismissWhitePanelIfOpenAsync(bool knownWhiteCloseOpen = false)
    {
        using (var ra = _runtime.CaptureToRectArea())
        {
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                return;
            }

            using var whiteClose = ra.Find(_assets.MapCloseButtonWhiteRo);
            using var mapClose = ra.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", ra));
            if (!whiteClose.IsExist() && (!knownWhiteCloseOpen || mapClose.IsExist()))
            {
                return;
            }
        }

        _runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
        await WaitForMapOverlayDismissalAsync(
            Math.Min(120, _delays.WhitePanelDismissDelayMs),
            Math.Max(_delays.WhitePanelDismissDelayMs + 160, 420));
    }

    internal async Task WaitForMapOverlayDismissalAsync(int initialWaitMs, int timeoutMs, bool checkTeleportButton = false)
    {
        var sw = Stopwatch.StartNew();
        await PreciseDelayHelper.DelayAsync(_runtime, initialWaitMs, _ct);
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            using (var ra = _runtime.CaptureToRectArea())
            {
                using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
                if (!scaleBtn.IsExist())
                {
                    return;
                }

                using var whiteClose = ra.Find(_assets.MapCloseButtonWhiteRo);
                using var mapClose = ra.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", ra));
                using var tpBtn = checkTeleportButton ? ra.Find(_assets.TeleportButtonRo) : null;
                if (!whiteClose.IsExist() && mapClose.IsExist() && tpBtn?.IsExist() != true
                    && sw.ElapsedMilliseconds >= _delays.WhitePanelDismissDelayMs)
                {
                    return;
                }
            }

            await PreciseDelayHelper.DelayAsync(_runtime, 15, _ct);
        }
    }

    public async Task ClickTpPointFromUiAsync(
        ImageRegion imageRegion,
        GiTpPosition? targetTp = null,
        TeleportProbeSession? probe = null)
    {
        using (var scaleRa = imageRegion.Find(_assets.MapScaleButtonRo))
        {
            if (!scaleRa.IsExist())
            {
                throw new RetryException("不在地图界面");
            }
        }

        double baseLum = TeleportLoadingDetector.ComputeCenterLuminance(imageRegion.SrcMat, _runtime.SystemInfo.ScaleTo1080PRatio);
        using (var tpBtn = imageRegion.Find(_assets.TeleportButtonRo))
        {
            if (tpBtn.IsExist())
            {
                PressConfirmKey();
                await WaitLoadingOrMapExitWithRepressAsync(baseLum, _delays.UiConfirmRepressTimeoutMs, maxRepress: 4, stopWhenButtonDisappears: true);
                return;
            }
        }

        using var mapClose = imageRegion.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", imageRegion));
        if (!mapClose.IsEmpty())
        {
            throw new TpPointNotActivate("传送点未激活或不存在");
        }

        using (var whiteClose = imageRegion.Find(_assets.MapCloseButtonWhiteRo))
        {
            if (whiteClose.IsExist())
            {
                throw new TpPointNotActivate("检测到非传送弹层（标记面板），未命中传送点");
            }
        }

        OptionCandidate? chosenCandidate = null;
        bool directTeleportConfirmed = false;
        double directBaseLum = baseLum;
        using (probe?.MeasureStage("SecondarySelect"))
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                _ct.ThrowIfCancellationRequested();
                ImageRegion? ownedCapture = null;
                try
                {
                    ImageRegion curRegion;
                    if (attempt == 0)
                    {
                        curRegion = imageRegion;
                    }
                    else
                    {
                        await PreciseDelayHelper.DelayAsync(_runtime, _delays.OptionListRetryDelayMs, _ct);
                        ownedCapture = _runtime.CaptureToRectArea();
                        curRegion = ownedCapture;
                        directBaseLum = TeleportLoadingDetector.ComputeCenterLuminance(curRegion.SrcMat, _runtime.SystemInfo.ScaleTo1080PRatio);

                        using var tpAppear = curRegion.Find(_assets.TeleportButtonRo);
                        if (tpAppear.IsExist())
                        {
                            directTeleportConfirmed = true;
                            break;
                        }

                        using var mc = curRegion.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", curRegion));
                        if (!mc.IsEmpty())
                        {
                            break;
                        }

                        using var wc = curRegion.Find(_assets.MapCloseButtonWhiteRo);
                        if (wc.IsExist())
                        {
                            break;
                        }
                    }

                    chosenCandidate = await TryClickMapChooseCandidateAsync(curRegion, targetTp);
                    if (chosenCandidate is not null)
                    {
                        break;
                    }
                }
                finally
                {
                    ownedCapture?.Dispose();
                }
            }
        }

        if (directTeleportConfirmed)
        {
            PressConfirmKey();
            await WaitLoadingOrMapExitWithRepressAsync(directBaseLum, _delays.UiConfirmRepressTimeoutMs, maxRepress: 4, stopWhenButtonDisappears: true);
            return;
        }

        if (chosenCandidate is null)
        {
            throw new TpPointNotActivate("选项列表未找到匹配目标传送点");
        }

        bool foundBtn = false;
        double confirmBaseLum = directBaseLum;
        long lastClickAt = Environment.TickCount64;
        int reclickCount = 0;
        long appearDeadline = lastClickAt + _delays.OptionListAppearTimeoutMs;
        while (Environment.TickCount64 < appearDeadline)
        {
            _ct.ThrowIfCancellationRequested();
            Rect? reclickRect = null;
            using (var ra = _runtime.CaptureToRectArea())
            using (var tpBtn = ra.Find(_assets.TeleportButtonRo))
            {
                if (tpBtn.IsExist())
                {
                    confirmBaseLum = TeleportLoadingDetector.ComputeCenterLuminance(ra.SrcMat, _runtime.SystemInfo.ScaleTo1080PRatio);
                    foundBtn = true;
                    break;
                }

                if (reclickCount < 2 && Environment.TickCount64 - lastClickAt >= _delays.OptionListReclickGapMs)
                {
                    using var mc = ra.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", ra));
                    if (mc.IsEmpty())
                    {
                        var clampedClickRect = chosenCandidate.ClickRect.ClampTo(ra.SrcMat);
                        if (clampedClickRect.Width > 0 && clampedClickRect.Height > 0)
                        {
                            reclickRect = clampedClickRect;
                        }
                    }
                }
            }

            if (reclickRect is Rect rc)
            {
                reclickCount++;
                _logger.LogDebug("[GeminiConfirm] 选项列表点击未响应，原地补点第 {N} 次: {Option}", reclickCount, chosenCandidate.Text);
                await FastInputHelper.FastClickCaptureAsync(
                    _runtime,
                    _captureRect.Width,
                    _captureRect.Height,
                    rc.X + rc.Width / 2.0,
                    rc.Y + rc.Height / 2.0,
                    preDownMs: _delays.OptionListReclickPreDownMs,
                    holdMs: _delays.ClickHoldMs,
                    _ct);
                lastClickAt = Environment.TickCount64;
            }

            await PreciseDelayHelper.DelayAsync(_runtime, 20, _ct);
        }

        if (!foundBtn)
        {
            throw new TpPointNotActivate("选项列表的传送点未激活");
        }

        PressConfirmKey();
        await WaitLoadingOrMapExitWithRepressAsync(confirmBaseLum, _delays.UiConfirmRepressTimeoutMs, maxRepress: 4, stopWhenButtonDisappears: true);
    }

    private async Task<FastConfirmStatus> FastConfirmByFKeyAsync()
    {
        int basePopupTimeoutMs = _delays.BasePopupTimeoutMs;
        int extendedPopupTimeoutMs = _delays.ExtendedPopupTimeoutMs;
        int loadingTimeoutMs = _delays.LoadingConfirmTimeoutMs;
        int nonTpDetectDelayMs = _delays.NonTpDetectDelayMs;

        long startTick = Stopwatch.GetTimestamp();
        long popupDeadline = Environment.TickCount64 + basePopupTimeoutMs;
        bool extendedForLayerSwitch = false;
        bool firstPressed = false;
        double baseLum = 0.0;

        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            bool lastMapCloseEmpty = false;
            bool lastWhiteCloseExist = false;

            try
            {
                using var ra = _runtime.CaptureToRectArea();
                using var found = ra.Find(_assets.TeleportButtonRo);
                if (found.IsExist())
                {
                    baseLum = TeleportLoadingDetector.ComputeCenterLuminance(ra.SrcMat, _runtime.SystemInfo.ScaleTo1080PRatio);
                    PressConfirmKey();
                    firstPressed = true;
                    break;
                }

                double elapsedMs = Stopwatch.GetElapsedTime(startTick).TotalMilliseconds;
                using var mapClose = ra.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", ra));
                if (mapClose.IsEmpty())
                {
                    lastMapCloseEmpty = true;
                    using var whiteClose = ra.Find(_assets.MapCloseButtonWhiteRo);
                    lastWhiteCloseExist = whiteClose.IsExist();

                    if (lastWhiteCloseExist)
                    {
                        if (elapsedMs >= nonTpDetectDelayMs)
                        {
                            return FastConfirmStatus.NonTeleportPanelDetected;
                        }
                    }
                    else if (HasAnyMapChooseIcon(ra))
                    {
                        return FastConfirmStatus.OptionListDetected;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiConfirm] 探测传送按钮异常: {Msg}", ex.Message);
            }

            long now = Environment.TickCount64;
            if (now >= popupDeadline)
            {
                if (!extendedForLayerSwitch && lastMapCloseEmpty && !lastWhiteCloseExist)
                {
                    // 水下/地下跨层传送会先播放约 700~900ms 切层动画再弹出面板，自动放宽一次超时避免误判
                    extendedForLayerSwitch = true;
                    popupDeadline = Environment.TickCount64 + (extendedPopupTimeoutMs - basePopupTimeoutMs);
                    _logger.LogDebug("[GeminiConfirm] 疑似触发水下/地下跨层动画，宽限等待传送面板弹出");
                }
                else
                {
                    break;
                }
            }

            await PreciseDelayHelper.DelayAsync(_runtime, 20, _ct);
        }

        if (!firstPressed)
        {
            return FastConfirmStatus.Timeout;
        }

        bool entered = await WaitLoadingOrMapExitWithRepressAsync(
            baseLum,
            loadingTimeoutMs,
            maxRepress: 3,
            stopWhenButtonDisappears: false);
        return entered ? FastConfirmStatus.Entered : FastConfirmStatus.Timeout;
    }

    private async Task<bool> WaitLoadingOrMapExitWithRepressAsync(
        double baseLum,
        int timeoutMs,
        int maxRepress,
        bool stopWhenButtonDisappears)
    {
        // 首次检测等待计入按键后的补按间隔与加载超时。
        long lastPressAt = Environment.TickCount64;
        long loadingDeadline = lastPressAt + timeoutMs;
        await PreciseDelayHelper.DelayAsync(_runtime, _delays.FadeFirstDelayMs, _ct);

        int repressGapMs = _delays.RepressGapMs;
        int repressCount = 0;

        while (Environment.TickCount64 < loadingDeadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = _runtime.CaptureToRectArea();
                double scale = _runtime.SystemInfo.ScaleTo1080PRatio;
                double curLum = TeleportLoadingDetector.ComputeCenterLuminance(ra.SrcMat, scale);
                double lumDelta = Math.Abs(curLum - baseLum);
                if (lumDelta >= 20.0 || TeleportLoadingDetector.IsLoadingScreen(ra.SrcMat, scale))
                {
                    return true;
                }

                using var found = ra.Find(_assets.TeleportButtonRo);
                if (stopWhenButtonDisappears && !found.IsExist())
                {
                    return true;
                }

                long now = Environment.TickCount64;
                if (found.IsExist()
                    && lumDelta < 12.0
                    && repressCount < maxRepress
                    && now - lastPressAt >= repressGapMs)
                {
                    PressConfirmKey();
                    repressCount++;
                    lastPressAt = now;
                    _logger.LogDebug("[GeminiConfirm] 阶段 2 亮度未变化，容错重按 F 键（第 {N} 次）", repressCount);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiConfirm] 阶段 2 异常: {Msg}", ex.Message);
            }

            await PreciseDelayHelper.DelayAsync(_runtime, 20, _ct);
        }

        return false;
    }

    private bool HasAnyMapChooseIcon(ImageRegion imageRegion)
    {
        var roi = _assets.MapChooseIconRoi;
        if (roi.Width <= 0
            || roi.Height <= 0
            || roi.X < 0
            || roi.Y < 0
            || roi.X + roi.Width > imageRegion.CacheGreyMat.Cols
            || roi.Y + roi.Height > imageRegion.CacheGreyMat.Rows)
        {
            return false;
        }

        bool isHdrCapture = _config.CaptureMode == nameof(CaptureModes.WindowsGraphicsCaptureHdr);
        double defaultThreshold = isHdrCapture ? 0.7 : 0.75;
        using var mapChooseIconRoi = imageRegion.CacheGreyMat[roi].Clone();
        int count = Math.Min(_assets.MapChooseIconGreyMatList.Count, _assets.MapChooseIconRoList.Count);
        for (int i = 0; i < count; i++)
        {
            double roThreshold = _assets.MapChooseIconRoList[i].Threshold;
            double threshold = roThreshold > 0 ? Math.Min(defaultThreshold, roThreshold) : defaultThreshold;
            var hits = MatchTemplateHelper.MatchOnePicForOnePic(
                mapChooseIconRoi,
                _assets.MapChooseIconGreyMatList[i],
                null,
                threshold);
            if (hits.Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    private async Task WaitForTeleportCompletionAsync(bool requireLoadingScreen)
    {
        if (requireLoadingScreen)
        {
            bool seen = await WaitForLoadingScreenAsync(timeoutMs: 6000, intervalMs: 200);
            if (!seen)
            {
                _logger.LogWarning("[传送] 未观察到传送过渡页，疑似传送被打断");
                throw new TeleportLoadingTimeoutException("阶段 1 在 6s 内未观察到传送过渡页");
            }
        }
        else
        {
            // 两阶段低 CPU 等待：触发传送后前 1200ms 零截图静默等待，随后每 200ms 轻量轮询主界面
            await _runtime.Delay(1200, _ct);
        }

        const int pollMs = GeminiTeleportSettings.DefaultCompletionPollIntervalMilliseconds;
        const int maxAttempts = 60_000 / pollMs;
        var waitSw = Stopwatch.StartNew();

        for (int i = 0; i < maxAttempts; i++)
        {
            _ct.ThrowIfCancellationRequested();
            bool runHeavyChecks = i == 0 || i % 5 == 0;
            bool shouldCheckWelkin = !requireLoadingScreen && waitSw.ElapsedMilliseconds >= 4000 && i % 8 == 0;
            bool buttonFound = false;

            using (var capture = _runtime.CaptureToRectArea())
            {
                if (requireLoadingScreen && GeminiVision.IsInRevivePrompt(capture))
                {
                    _logger.LogWarning("[传送] 传送过程中检测到复苏弹窗，疑似角色死亡");
                    throw new TeleportLoadingTimeoutException("传送中检测到复苏弹窗，传送失败");
                }

                if (Bv.IsInMainUi(capture))
                {
                    _logger.LogInformation("传送完成，返回主界面");
                    return;
                }

                if (runHeavyChecks)
                {
                    using var btn = capture.Find(_assets.TeleportButtonRo);
                    buttonFound = btn.IsExist();
                }
            }

            if (buttonFound)
            {
                PressConfirmKey();
            }

            await _runtime.Delay(pollMs, _ct);
            if (shouldCheckWelkin)
            {
                await _welkinTask.Start(_ct);
            }
        }

        _logger.LogWarning("传送等待超时");
    }

    private async Task<bool> WaitForLoadingScreenAsync(int timeoutMs, int intervalMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            if (RunnerContext.Instance.IsSuspend)
            {
                return true;
            }

            using var capture = _runtime.CaptureToRectArea();
            if (GeminiVision.IsInRevivePrompt(capture))
            {
                throw new TeleportLoadingTimeoutException("传送中检测到复苏弹窗，传送失败");
            }

            if (TeleportLoadingDetector.IsLoadingScreen(capture.SrcMat, _runtime.SystemInfo.ScaleTo1080PRatio))
            {
                return true;
            }

            await _runtime.Delay(intervalMs, _ct);
        }

        return false;
    }

    private async Task<OptionCandidate?> TryClickMapChooseCandidateAsync(ImageRegion curRegion, GiTpPosition? targetTp)
    {
        var roi = _assets.MapChooseIconRoi;
        if (roi.Width <= 0
            || roi.Height <= 0
            || roi.X < 0
            || roi.Y < 0
            || roi.X + roi.Width > curRegion.CacheGreyMat.Cols
            || roi.Y + roi.Height > curRegion.CacheGreyMat.Rows)
        {
            return null;
        }

        bool isHdrCapture = _config.CaptureMode == nameof(CaptureModes.WindowsGraphicsCaptureHdr);
        double defaultThreshold = isHdrCapture ? 0.7 : 0.72;
        double assetScale = curRegion.Width / 1920.0;
        var candidates = new List<OptionCandidate>();
        string? preferredCanonicalType = targetTp is not null && HasKnownChooseIconType(targetTp.Type)
            ? GetCanonicalTargetType(targetTp.Type)
            : null;

        using var mapChooseIconRoi = curRegion.CacheGreyMat[roi].Clone();
        int count = Math.Min(_assets.MapChooseIconGreyMatList.Count, _assets.MapChooseIconRoList.Count);

        void CollectIcons(bool onlyMatchingPreferredType)
        {
            for (int i = 0; i < count; i++)
            {
                var iconRo = _assets.MapChooseIconRoList[i];
                string iconFileName = (iconRo.Name ?? string.Empty).Replace("MapChooseIcon", string.Empty, StringComparison.Ordinal);
                string iconType = GetCanonicalIconTypeFromFileName(iconFileName);
                bool matchesPreferred = preferredCanonicalType is not null
                                        && string.Equals(iconType, preferredCanonicalType, StringComparison.Ordinal);
                if (preferredCanonicalType is not null && onlyMatchingPreferredType != matchesPreferred)
                {
                    continue;
                }

                double threshold = iconRo.Threshold > 0 ? Math.Min(defaultThreshold, iconRo.Threshold) : defaultThreshold;
                var hits = MatchTemplateHelper.MatchOnePicForOnePic(
                    mapChooseIconRoi,
                    _assets.MapChooseIconGreyMatList[i],
                    null,
                    threshold);

                foreach (var relativeIconRect in hits.OrderBy(r => r.Y))
                {
                    var iconRect = new Rect(
                        roi.X + relativeIconRect.X,
                        roi.Y + relativeIconRect.Y,
                        relativeIconRect.Width,
                        relativeIconRect.Height);

                    if (candidates.Any(c => Math.Abs(c.IconRect.X - iconRect.X) <= 6 && Math.Abs(c.IconRect.Y - iconRect.Y) <= 6))
                    {
                        continue;
                    }

                    int tx = Math.Clamp(iconRect.X + iconRect.Width, 0, Math.Max(0, curRegion.SrcMat.Cols - 1));
                    int ty = Math.Clamp(iconRect.Y - (int)Math.Round(8 * assetScale), 0, Math.Max(0, curRegion.SrcMat.Rows - 1));
                    int tw = Math.Clamp((int)Math.Round(280 * assetScale), 0, curRegion.SrcMat.Cols - tx);
                    int th = Math.Clamp(iconRect.Height + (int)Math.Round(16 * assetScale), 0, curRegion.SrcMat.Rows - ty);
                    if (tw <= 10 || th <= 8)
                    {
                        continue;
                    }

                    string cleanText = TryReadOptionText(curRegion, tx, ty, tw, th, isHdrCapture);
                    if (cleanText.Length <= 1)
                    {
                        continue;
                    }

                    candidates.Add(new OptionCandidate
                    {
                        IconType = iconType,
                        Text = cleanText,
                        IconRect = iconRect,
                        ClickRect = new Rect(tx, ty, tw, th),
                    });
                }
            }
        }

        OptionCandidate? chosen = null;
        if (preferredCanonicalType is not null)
        {
            CollectIcons(onlyMatchingPreferredType: true);
            chosen = candidates.Count > 0 ? ChooseBestCandidate(candidates, targetTp) : null;
        }

        if (chosen is null)
        {
            CollectIcons(onlyMatchingPreferredType: false);
            chosen = candidates.Count > 0 ? ChooseBestCandidate(candidates, targetTp) : null;
        }

        if (chosen is null && targetTp is not null)
        {
            chosen = TryFindCandidateByTargetName(curRegion, targetTp, isHdrCapture);
        }

        if (chosen is null)
        {
            return null;
        }

        _logger.LogInformation("传送：点击 {Option} (type={Type})", chosen.Text, chosen.IconType);
        using var clickRa = curRegion.DeriveCrop(chosen.ClickRect);
        await FastInputHelper.FastClickRegionAsync(
            _runtime,
            clickRa,
            preDownMs: _delays.OptionListClickPreDownMs,
            holdMs: _delays.ClickHoldMs,
            _ct);
        return chosen;
    }

    private OptionCandidate? TryFindCandidateByTargetName(ImageRegion curRegion, GiTpPosition targetTp, bool isHdrCapture)
    {
        string normalizedTargetName = NormalizeOptionText(targetTp.Name);
        if (string.IsNullOrEmpty(normalizedTargetName))
        {
            return null;
        }

        double assetScale = curRegion.Width / 1920.0;
        var roi = _assets.MapChooseIconRoi;
        var textSearchRect = new Rect(
            roi.Right - (int)Math.Round(12 * assetScale),
            roi.Y,
            (int)Math.Round(280 * assetScale),
            roi.Height).ClampTo(curRegion.SrcMat);
        if (textSearchRect.Width <= 10 || textSearchRect.Height <= 8)
        {
            return null;
        }

        // 先用常规整列 OCR；仅当未唯一命中且非 HDR 时再补一次 HLS 亮字过滤整列 OCR
        OptionCandidate? match = TryMatchUniqueOptionInColumn(
            curRegion,
            targetTp,
            normalizedTargetName,
            textSearchRect,
            assetScale,
            useHlsFilter: false);
        if (match is null && !isHdrCapture)
        {
            match = TryMatchUniqueOptionInColumn(
                curRegion,
                targetTp,
                normalizedTargetName,
                textSearchRect,
                assetScale,
                useHlsFilter: true);
        }

        return match;
    }

    private OptionCandidate? TryMatchUniqueOptionInColumn(
        ImageRegion curRegion,
        GiTpPosition targetTp,
        string normalizedTargetName,
        Rect textSearchRect,
        double assetScale,
        bool useHlsFilter)
    {
        var matches = new List<(string Text, Rect TextRect)>();
        if (!useHlsFilter)
        {
            var textRegions = curRegion.FindMulti(RecognitionObject.Ocr(textSearchRect));
            try
            {
                foreach (var region in textRegions)
                {
                    string clean = CleanOptionDisplayText(region.Text);
                    if (clean.Length > 1 && clean.Length <= 24 && IsStrongNameMatch(NormalizeOptionText(clean), normalizedTargetName))
                    {
                        matches.Add((clean, region.ToRect().ClampTo(curRegion.SrcMat)));
                    }
                }
            }
            finally
            {
                textRegions.ForEach(region => region.Dispose());
            }
        }
        else
        {
            using var cropped = new Mat(curRegion.SrcMat, textSearchRect);
            using var hlsMat = new Mat();
            Cv2.CvtColor(cropped, hlsMat, ColorConversionCodes.BGR2HLS);
            using var maskMat = new Mat();
            Cv2.InRange(hlsMat, new Scalar(0, 230, 0), new Scalar(180, 255, 30), maskMat);
            var ocrResult = OcrFactory.Paddle.OcrResult(maskMat);
            foreach (var ocrRegion in ocrResult.Regions)
            {
                string clean = CleanOptionDisplayText(ocrRegion.Text);
                if (clean.Length > 1 && clean.Length <= 24 && IsStrongNameMatch(NormalizeOptionText(clean), normalizedTargetName))
                {
                    var localRect = ocrRegion.Rect.BoundingRect().ClampTo(cropped);
                    if (localRect.Width > 0 && localRect.Height > 0)
                    {
                        matches.Add((clean, (localRect + textSearchRect.Location).ClampTo(curRegion.SrcMat)));
                    }
                }
            }
        }

        if (matches.Count != 1 || matches[0].TextRect.Width <= 0 || matches[0].TextRect.Height <= 0)
        {
            return null;
        }

        var textRect = matches[0].TextRect;
        int horizontalPadding = (int)Math.Round(12 * assetScale);
        int verticalPadding = (int)Math.Round(8 * assetScale);
        int minClickWidth = (int)Math.Round(220 * assetScale);
        var clickRect = new Rect(
            textRect.X - horizontalPadding,
            textRect.Y - verticalPadding,
            Math.Max(minClickWidth, textRect.Width + horizontalPadding * 2),
            textRect.Height + verticalPadding * 2).ClampTo(curRegion.SrcMat);
        if (clickRect.Width <= 10 || clickRect.Height <= 8)
        {
            return null;
        }

        return new OptionCandidate
        {
            IconType = GetCanonicalTargetType(targetTp.Type),
            Text = matches[0].Text,
            IconRect = new Rect(_assets.MapChooseIconRoi.X, clickRect.Y, _assets.MapChooseIconRoi.Width, clickRect.Height),
            ClickRect = clickRect,
        };
    }

    private static string TryReadOptionText(ImageRegion curRegion, int x, int y, int width, int height, bool isHdrCapture)
    {
        using var ra = curRegion.DeriveCrop(x, y, width, height);
        if (!isHdrCapture)
        {
            using var hlsRegion = ra.Find(new RecognitionObject
            {
                RecognitionType = RecognitionTypes.ColorRangeAndOcr,
                ColorConversionCode = ColorConversionCodes.BGR2HLS,
                LowerColor = new Scalar(0, 230, 0),
                UpperColor = new Scalar(180, 255, 30),
            });
            string hlsText = CleanOptionDisplayText(hlsRegion.Text);
            if (hlsText.Length > 1)
            {
                return hlsText;
            }
        }

        using var plainRegion = ra.Find(new RecognitionObject
        {
            RecognitionType = RecognitionTypes.Ocr,
        });
        return CleanOptionDisplayText(plainRegion.Text);
    }

    private static string CleanOptionDisplayText(string? text)
        => string.IsNullOrEmpty(text)
            ? string.Empty
            : text.Replace(">", string.Empty, StringComparison.Ordinal)
                .Replace("＞", string.Empty, StringComparison.Ordinal)
                .Trim();

    private static OptionCandidate? ChooseBestCandidate(List<OptionCandidate> candidates, GiTpPosition? targetTp)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var ordered = candidates.OrderBy(c => c.IconRect.Y).ToList();
        if (targetTp is null)
        {
            return ordered[0];
        }

        string canonicalTargetType = GetCanonicalTargetType(targetTp.Type);
        bool hasKnownType = HasKnownChooseIconType(targetTp.Type);
        string normalizedTargetName = NormalizeOptionText(targetTp.Name);
        OptionCandidate? best = null;
        int bestScore = int.MinValue;

        foreach (var candidate in ordered)
        {
            bool typeMatches = hasKnownType
                               && string.Equals(candidate.IconType, canonicalTargetType, StringComparison.Ordinal);
            string normalizedCand = NormalizeOptionText(candidate.Text);
            bool strongName = IsStrongNameMatch(normalizedCand, normalizedTargetName);
            if (!typeMatches && !strongName)
            {
                continue;
            }

            int nameOverlapChars = string.IsNullOrEmpty(normalizedTargetName)
                ? 0
                : normalizedCand.Count(ch => normalizedTargetName.Contains(ch));
            int score = (typeMatches ? 100 : 0) + (strongName ? 50 : 0) + nameOverlapChars;
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        return best;
    }
}

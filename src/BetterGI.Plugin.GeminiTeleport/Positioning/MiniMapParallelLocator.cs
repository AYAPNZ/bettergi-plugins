using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGI.Plugin.GeminiTeleport;

internal sealed record MiniMapLocateResult(
    Point2f GenshinPos,
    Point2f ImagePos,
    bool UsedNavPrior,
    double? NavCacheAgeMs,
    bool NearEdge,
    double ElapsedMs);

/// <summary>
/// L1 并行小地图定位器：
/// 在按 M 打开大地图之前截取主界面小地图区域副本，在后台与按 M 开图动画并发执行局部先验模板匹配，
/// 将原先开图后串行定位耗时掩盖到开图动画时间内（带空白渐入帧方差门控与落地半径校验，绝不走耗时全局匹配）。
/// </summary>
internal static class MiniMapParallelLocator
{
    private const double NavPriorMaxAgeMs = 10_000d;
    private const double EdgeMarginRatio = 0.08d;
    private const double BlankMiniMapMinStdDev = 12.0d;
    private const double LastLandingMaxDriftGenshin = 65.0d;

    /// <summary>
    /// 启动前先检查当前帧状态：若已在大地图界面则标记并返回 null；若在主界面则截小地图后立刻起后台任务。
    /// </summary>
    public static Task<MiniMapLocateResult?>? TryStartBeforeOpenMap(
        GameRuntime runtime,
        GeminiTeleportAssets assets,
        string mapName,
        string mapMatchingMethod,
        ILogger logger,
        out bool alreadyInBigMap)
    {
        alreadyInBigMap = false;
        Mat? miniMapCopy = null;

        try
        {
            using var ra = runtime.CaptureToRectArea();
            using var scaleBtn = ra.Find(assets.MapScaleButtonRo);
            if (scaleBtn.IsExist())
            {
                alreadyInBigMap = true;
                return null;
            }

            if (!Bv.IsInMainUi(ra))
            {
                return null;
            }

            Rect miniRect = MapAssets.Get(ra).MimiMapRect;
            int x = Math.Clamp(miniRect.X, 0, Math.Max(0, ra.SrcMat.Cols - 1));
            int y = Math.Clamp(miniRect.Y, 0, Math.Max(0, ra.SrcMat.Rows - 1));
            int w = Math.Clamp(miniRect.Width, 0, ra.SrcMat.Cols - x);
            int h = Math.Clamp(miniRect.Height, 0, ra.SrcMat.Rows - y);
            if (w < 32 || h < 32)
            {
                return null;
            }

            using var sub = new Mat(ra.SrcMat, new Rect(x, y, w, h));
            miniMapCopy = sub.Clone();
        }
        catch (Exception ex)
        {
            miniMapCopy?.Dispose();
            logger.LogDebug(ex, "[GeminiLocate] 开图前小地图截图失败，跳过 L1 并行定位");
            return null;
        }

        Mat capturedMini = miniMapCopy;
        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using (capturedMini)
                {
                    // 空白雾帧/黑屏渐入保护：若小地图方差过低（< 12.0），直接放弃以免模板匹配漂移
                    Cv2.MeanStdDev(capturedMini, out _, out var stdDev);
                    double avgStdDev = (stdDev.Val0 + stdDev.Val1 + stdDev.Val2) / 3.0d;
                    if (avgStdDev < BlankMiniMapMinStdDev)
                    {
                        return null;
                    }

                    var sceneMap = MapManager.GetMap(mapName, mapMatchingMethod);
                    if (sceneMap is not SceneBaseMapByTemplateMatch)
                    {
                        return null;
                    }

                    bool usedNavPrior = false;
                    double? navAgeMs = null;
                    Point2f? usedLastLandingPrior = null;
                    Point2f imgPos = default;

                    // 先验 1：导航实时小地图广播先验（~30ms 局部模板匹配，校验实时小地图画面）
                    if (NavigationPositionCache.TryGetNavImagePrior(NavPriorMaxAgeMs, out var navImg, out var ageMs)
                        && sceneMap is SceneBaseMap sbNav
                        && IsPointWithinMapBounds(navImg, sbNav.MapSize)
                        && navImg.X > 1
                        && navImg.Y > 1)
                    {
                        usedNavPrior = true;
                        navAgeMs = ageMs;
                        imgPos = sceneMap.GetMiniMapPosition(capturedMini, navImg.X, navImg.Y);
                    }

                    // 先验 2：同图上次传送落地坐标仅作局部模板搜索提示（不作 L0 盲信；严格校验偏移 ≤ 65u）
                    if (imgPos == default
                        && sceneMap is SceneBaseMap sbLanding
                        && NavigationPositionCache.TryGetLastLandingGenshinPrior(mapName, out var lastLandingGenshin))
                    {
                        var landingImg = sbLanding.ConvertGenshinMapCoordinatesToImageCoordinates(lastLandingGenshin);
                        if (float.IsFinite(landingImg.X)
                            && float.IsFinite(landingImg.Y)
                            && landingImg.X > 1
                            && landingImg.Y > 1
                            && IsPointWithinMapBounds(landingImg, sbLanding.MapSize))
                        {
                            usedNavPrior = false;
                            navAgeMs = null;
                            usedLastLandingPrior = lastLandingGenshin;
                            imgPos = sceneMap.GetMiniMapPosition(capturedMini, landingImg.X, landingImg.Y);
                        }
                    }

                    if (imgPos == default || !float.IsFinite(imgPos.X) || !float.IsFinite(imgPos.Y))
                    {
                        return null;
                    }

                    if (sceneMap is SceneBaseMap baseMap && !IsPointWithinMapBounds(imgPos, baseMap.MapSize))
                    {
                        return null;
                    }

                    var genshinNullable = sceneMap.ConvertImageCoordinatesToGenshinMapCoordinates(imgPos);
                    if (genshinNullable is not Point2f genshinPos
                        || !float.IsFinite(genshinPos.X)
                        || !float.IsFinite(genshinPos.Y))
                    {
                        return null;
                    }

                    if (usedLastLandingPrior is Point2f lp)
                    {
                        double dx = genshinPos.X - lp.X;
                        double dy = genshinPos.Y - lp.Y;
                        if (Math.Sqrt(dx * dx + dy * dy) > LastLandingMaxDriftGenshin)
                        {
                            return null;
                        }
                    }

                    bool nearEdge = sceneMap is SceneBaseMap edgeMap && IsNearMapEdge(edgeMap, imgPos);
                    return new MiniMapLocateResult(
                        genshinPos,
                        imgPos,
                        usedNavPrior,
                        navAgeMs,
                        nearEdge,
                        sw.Elapsed.TotalMilliseconds);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "[GeminiLocate] L1 小地图并行定位异常");
                return null;
            }
        });
    }

    /// <summary>
    /// 等待后台小地图任务结束并返回结果；即使触发 softTimeout 也继续等待至任务退出，
    /// 确保不会在 <c>Tp()</c> 返回后仍残留后台任务与宿主导航竞争 <c>SceneBaseMapByTemplateMatch.PrevSuccessResult</c>。
    /// </summary>
    public static async Task<MiniMapLocateResult?> AwaitSafelyAsync(
        Task<MiniMapLocateResult?>? task,
        int extraWaitBudgetMs,
        ILogger logger,
        CancellationToken ct)
    {
        if (task is null)
        {
            return null;
        }

        if (!task.IsCompleted && extraWaitBudgetMs > 0)
        {
            await Task.WhenAny(task, Task.Delay(extraWaitBudgetMs, ct));
        }

        if (!task.IsCompleted)
        {
            logger.LogDebug("[GeminiLocate] L1 小地图仍在收尾，同步等待其安全退出避免状态竞争");
        }

        return await task;
    }

    private static bool IsPointWithinMapBounds(Point2f imgPos, Size mapSize)
        => mapSize.Width > 0 && mapSize.Height > 0
           && imgPos.X > 0 && imgPos.Y > 0
           && imgPos.X < mapSize.Width && imgPos.Y < mapSize.Height;

    private static bool IsNearMapEdge(SceneBaseMap map, Point2f imgPos)
    {
        if (map.MapSize.Width <= 0 || map.MapSize.Height <= 0)
        {
            return false;
        }

        double mx = map.MapSize.Width * EdgeMarginRatio;
        double my = map.MapSize.Height * EdgeMarginRatio;
        return imgPos.X < mx
               || imgPos.X > map.MapSize.Width - mx
               || imgPos.Y < my
               || imgPos.Y > map.MapSize.Height - my;
    }
}

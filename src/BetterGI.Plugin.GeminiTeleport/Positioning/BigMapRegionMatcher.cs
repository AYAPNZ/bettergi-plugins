using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.Core.Recognition.OpenCv.FeatureMatch;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Layer;
using BetterGenshinImpact.Helpers.Extensions;
using OpenCvSharp;
using System;
using System.Collections.Generic;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 大地图局部区块 SIFT 定位器：
/// 1. 提瓦特 256 尺度区块限定中心匹配 <see cref="GetBigMapPositionInRange"/>；
/// 2. 提瓦特 256 尺度区块限定矩形匹配 <see cref="GetBigMapRectInRange"/>（将 ~425ms 全图 KnnMatchRect 压至 ~50ms）；
/// 3. 非提瓦特独立地图特征子集中心/矩形匹配（含旧日之海 0.5x 快速降采样匹配，避开宿主未赋值的 <c>SceneBaseMap.MapImageBlockWidth</c>）。
/// </summary>
internal static class BigMapRegionMatcher
{
    internal const int MinReliableTeyvatViewportKeyPoints = 260;
    internal const int CriticalLowTeyvatViewportKeyPoints = 160;

    public static bool TryCountTeyvatViewportKeyPoints(
        SceneBaseMap? teyvat, Point2f centerGenshin, double zoomLevel, double mapScaleFactor, out int keyPointCount)
    {
        keyPointCount = 0;
        if (teyvat is null || !float.IsFinite(centerGenshin.X) || !float.IsFinite(centerGenshin.Y)
            || !(zoomLevel >= 1.0 && zoomLevel <= 6.0) || !double.IsFinite(mapScaleFactor) || mapScaleFactor <= 0)
        {
            return false;
        }

        try
        {
            var blocks = BigMapTeyvat256Layer.GetInstance(teyvat).SplitBlocks;
            const int scaleTo2048 = BigMapTeyvat256Layer.BigMap256ScaleTo2048;
            var mapSize = new Size(teyvat.MapSize.Width / scaleTo2048, teyvat.MapSize.Height / scaleTo2048);
            var center = teyvat.ConvertGenshinMapCoordinatesToImageCoordinates(centerGenshin);
            double imageScale = GetMapImageBlockWidthScale(teyvat);
            if (blocks.Length == 0 || blocks[0].Length == 0 || imageScale <= 0
                || !float.IsFinite(center.X) || !float.IsFinite(center.Y))
            {
                return false;
            }

            // 提瓦特的有效缩放即滑块档位。先按 1080p 视口求浮点边界，再用整数外接框选区块。
            double worldPixelTo256 = zoomLevel * imageScale / scaleTo2048 / mapScaleFactor;
            double left = center.X / scaleTo2048 - 960.0 * worldPixelTo256;
            double right = center.X / scaleTo2048 + 960.0 * worldPixelTo256;
            double top = center.Y / scaleTo2048 - 540.0 * worldPixelTo256;
            double bottom = center.Y / scaleTo2048 + 540.0 * worldPixelTo256;
            int x0 = (int)Math.Clamp(Math.Floor(left), 0, mapSize.Width);
            int x1 = (int)Math.Clamp(Math.Ceiling(right), 0, mapSize.Width);
            int y0 = (int)Math.Clamp(Math.Floor(top), 0, mapSize.Height);
            int y1 = (int)Math.Clamp(Math.Ceiling(bottom), 0, mapSize.Height);
            var (rowStart, rowEnd, colStart, colEnd) = KeyPointFeatureBlockHelper.GetCellRange(
                mapSize, blocks.Length, blocks[0].Length, new Rect(x0, y0, x1 - x0, y1 - y0));

            int count = 0;
            for (int row = rowStart; row <= rowEnd; row++)
            {
                for (int col = colStart; col <= colEnd; col++)
                {
                    if (blocks[row][col] is not { } block)
                    {
                        continue;
                    }

                    foreach (var kp in block.KeyPointList)
                    {
                        if (kp.Pt.X >= left && kp.Pt.X <= right && kp.Pt.Y >= top && kp.Pt.Y <= bottom)
                        {
                            count++;
                        }
                    }
                }
            }

            keyPointCount = count;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 通过坐标变换差分精确推算“图像坐标系相对原神 1024 坐标系的缩放比例”（提瓦特 = 2.0，其余 1024 块独立图 = 1.0）。
    /// </summary>
    public static double GetMapImageBlockWidthScale(SceneBaseMap? scene)
    {
        if (scene is null)
        {
            return 0;
        }

        var p0 = scene.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f(0, 0));
        var p1 = scene.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f(100, 0));
        var scale = Math.Abs(p0.X - p1.X) / 100.0;
        return double.IsFinite(scale) && scale > 0 ? scale : 0;
    }

    /// <summary>
    /// 提瓦特全图 Lowe 比例检验中心定位（返回 256 尺度图像中心坐标，杜绝黑海/黑雾帧 1-NN 幻觉，失败返回 default）。
    /// </summary>
    public static (Point2f Center, Rect Rect) TryTeyvatFullKnnPosition(
        SceneBaseMap teyvat, Mat greyBigMapMat, bool includeRect = false)
    {
        if (teyvat is null || greyBigMapMat is null || greyBigMapMat.Empty())
        {
            return default;
        }

        var layer = BigMapTeyvat256Layer.GetInstance(teyvat);
        if (layer.TrainKeyPoints.Length < 7 || layer.TrainDescriptors.Empty())
        {
            return default;
        }

        using var greyResized = ResizeHelper.Resize(greyBigMapMat, 1d / 4);
        var match = MatchPosition(teyvat, layer.TrainKeyPoints, layer.TrainDescriptors, greyResized, includeRect);
        return float.IsFinite(match.Center.X) && float.IsFinite(match.Center.Y) && !match.Center.IsEmpty() ? match : default;
    }

    /// <summary>
    /// 提瓦特局部区块中心定位（含是否命中 1-NN 兜底标记，供上层对单目 1-NN 施加更严格的漂移门控）。
    /// </summary>
    public static (Point2f Center, Rect Rect) GetBigMapPositionInRange(
        SceneBaseMap teyvat,
        Mat greyBigMapMat,
        Point2f genshinCenter,
        double genshinRadius,
        double currentZoom,
        bool allowOneNnFallback,
        out bool usedOneNn,
        bool includeRect = false)
    {
        usedOneNn = false;
        double fetchRadius = genshinRadius > 0 ? Math.Max(genshinRadius, GetLocalPositionFetchRadius(teyvat, currentZoom)) : 0;
        if (!TryBuildTeyvatMergedBlock(teyvat, greyBigMapMat, genshinCenter, fetchRadius, out var merged, out _))
        {
            return default;
        }

        using var mergedDescriptor = merged.Descriptor;
        if (mergedDescriptor is null || mergedDescriptor.Empty() || merged.KeyPointArray.Length < 7)
        {
            return default;
        }

        using var greyResized = ResizeHelper.Resize(greyBigMapMat, 1d / 4);
        var match = MatchPosition(teyvat, merged.KeyPointArray, mergedDescriptor, greyResized, includeRect);
        if (!match.Center.IsEmpty() || !allowOneNnFallback)
        {
            return match;
        }

        try
        {
            var oneNn = teyvat.SiftMatcher.Match(merged.KeyPointArray, mergedDescriptor, greyResized);
            if (float.IsFinite(oneNn.X) && float.IsFinite(oneNn.Y) && !oneNn.IsEmpty())
            {
                usedOneNn = true;
                return (oneNn, default);
            }

            return default;
        }
        catch
        {
            return default;
        }
    }

    /// <summary>
    /// 提瓦特局部区块矩形定位（返回 256 尺度视野矩形；若几何校验不过则返回 default 由上层降级全图）。
    /// </summary>
    public static Rect GetBigMapRectInRange(
        SceneBaseMap teyvat,
        Mat greyBigMapMat,
        Point2f genshinCenter,
        double genshinRadius,
        double currentZoom)
    {
        double effectiveRadius = GetLocalRectRadius(teyvat, genshinRadius, currentZoom);

        if (!TryBuildTeyvatMergedBlock(teyvat, greyBigMapMat, genshinCenter, effectiveRadius, out var merged, out _))
        {
            return default;
        }

        using var mergedDescriptor = merged.Descriptor;
        if (mergedDescriptor is null || mergedDescriptor.Empty() || merged.KeyPointArray.Length < 7)
        {
            return default;
        }

        using var greyResized = ResizeHelper.Resize(greyBigMapMat, 1d / 4);
        var rect256 = teyvat.SiftMatcher.KnnMatchRect(merged.KeyPointArray, mergedDescriptor, greyResized);
        return IsLocalRectValid(rect256, teyvat, greyBigMapMat.Size(), genshinCenter, effectiveRadius, isTeyvat: true)
            ? rect256
            : default;
    }

    /// <summary>
    /// 非提瓦特独立地图局部中心定位（返回本图图像坐标；旧日之海仅走 0.5x 降采样快速通道，未命中直接交由其原生锚点构型处理）。
    /// </summary>
    public static (Point2f Center, Rect Rect) TryNonTeyvatLocalPosition(
        SceneBaseMap scene,
        Mat greyBigMapMat,
        Point2f priorGenshin,
        double radiusGenshin,
        double currentZoom,
        bool includeRect = false)
    {
        double effectiveRadius = radiusGenshin > 0 || scene is MoonCanonMap
            ? Math.Max(radiusGenshin, GetLocalPositionFetchRadius(scene, currentZoom))
            : 0;

        if (!TryBuildNonTeyvatSubFeatures(scene, priorGenshin, effectiveRadius, minKeyPoints: 7, out var subKps, out var subDesc))
        {
            return default;
        }

        using (subDesc)
        {
            return MatchPositionWithDownscaleFallback(
                scene,
                subKps,
                subDesc,
                greyBigMapMat,
                includeRect,
                allowFullResFallback: scene is not SeaOfBygoneErasMap);
        }
    }

    /// <summary>
    /// 非提瓦特独立地图全图 Lowe 比例检验中心定位（优先 0.5x 降采样提速，使用 KnnMatch 替代宿主 1-NN，防止暗边误匹配反转）。
    /// </summary>
    public static (Point2f Center, Rect Rect) TryNonTeyvatFullKnnPosition(
        SceneBaseMap scene, Mat greyBigMapMat, bool includeRect = false)
    {
        if (scene is null
            || greyBigMapMat is null
            || greyBigMapMat.Empty()
            || scene.Layers.Count == 0)
        {
            return default;
        }

        var layer = scene.Layers[0];
        if (layer.TrainKeyPoints.Length < 7 || layer.TrainDescriptors.Empty())
        {
            return default;
        }

        return MatchPositionWithDownscaleFallback(
            scene,
            layer.TrainKeyPoints,
            layer.TrainDescriptors,
            greyBigMapMat,
            includeRect,
            allowFullResFallback: scene is not SeaOfBygoneErasMap);
    }

    /// <summary>
    /// 非提瓦特独立地图全图 Lowe 比例检验矩形定位（优先 0.5x 降采样提速，带长宽比合理性校验）。
    /// </summary>
    public static Rect TryNonTeyvatFullKnnRect(SceneBaseMap scene, Mat greyBigMapMat)
    {
        if (scene is null
            || greyBigMapMat is null
            || greyBigMapMat.Empty()
            || scene.Layers.Count == 0)
        {
            return default;
        }

        var layer = scene.Layers[0];
        if (layer.TrainKeyPoints.Length < 10 || layer.TrainDescriptors.Empty())
        {
            return default;
        }

        return MatchRectWithDownscaleFallback(
            scene,
            layer.TrainKeyPoints,
            layer.TrainDescriptors,
            greyBigMapMat,
            rect => IsRectSizeAndAspectValid(rect, minWidth: 40, minHeight: 25, greyBigMapMat.Width, greyBigMapMat.Height),
            allowFullResFallback: scene is not SeaOfBygoneErasMap);
    }

    /// <summary>
    /// 非提瓦特独立地图局部矩形定位（返回本图图像视野矩形；旧日之海仅尝试 0.5x 快速 SIFT，未命中不走高耗时全分辨率）。
    /// </summary>
    public static Rect TryNonTeyvatLocalRect(
        SceneBaseMap scene,
        Mat greyBigMapMat,
        Point2f priorGenshin,
        double radiusGenshin,
        double currentZoom)
    {
        double effectiveRadius = GetLocalRectRadius(scene, radiusGenshin, currentZoom);

        if (!TryBuildNonTeyvatSubFeatures(scene, priorGenshin, effectiveRadius, minKeyPoints: 10, out var subKps, out var subDesc))
        {
            return default;
        }

        using (subDesc)
        {
            return MatchRectWithDownscaleFallback(
                scene,
                subKps,
                subDesc,
                greyBigMapMat,
                rect => IsLocalRectValid(rect, scene, greyBigMapMat.Size(), priorGenshin, effectiveRadius, isTeyvat: false),
                allowFullResFallback: scene is not SeaOfBygoneErasMap);
        }
    }

    internal static double GetLocalPositionFetchRadius(SceneBaseMap scene, double currentZoom)
    {
        double zoom = double.IsFinite(currentZoom) ? Math.Clamp(currentZoom, 1.5, 6.0) : 4.4;
        return scene is MoonCanonMap
            ? 480.0 * TeleportClickSafeZone.GetEffectiveZoom(MapTypes.MoonCanon.ToString(), zoom)
            : 450.0 * zoom;
    }

    internal static double GetLocalRectRadius(SceneBaseMap scene, double radiusGenshin, double currentZoom)
    {
        double zoom = double.IsFinite(currentZoom) ? Math.Clamp(currentZoom, 1.5, 6.0) : 4.4;
        double viewportRadius = scene is MoonCanonMap
            ? 500.0 * TeleportClickSafeZone.GetEffectiveZoom(MapTypes.MoonCanon.ToString(), zoom)
            : 480.0 * zoom;
        return Math.Max(radiusGenshin, viewportRadius);
    }

    private static (Point2f Center, Rect Rect) MatchPositionWithDownscaleFallback(
        SceneBaseMap scene,
        KeyPoint[] kps,
        Mat desc,
        Mat greyBigMapMat,
        bool includeRect,
        bool allowFullResFallback)
    {
        if (greyBigMapMat.Width > 1000)
        {
            using var halfGrey = ResizeHelper.Resize(greyBigMapMat, 0.5);
            var match = MatchPosition(scene, kps, desc, halfGrey, includeRect);
            if (!match.Center.IsEmpty())
            {
                return match;
            }
        }

        return allowFullResFallback
            ? MatchPosition(scene, kps, desc, greyBigMapMat, includeRect)
            : default;
    }

    private static (Point2f Center, Rect Rect) MatchPosition(
        SceneBaseMap scene, KeyPoint[] kps, Mat desc, Mat query, bool includeRect)
    {
        return includeRect
            ? GetViewportFromCorners(scene.SiftMatcher.KnnMatchCorners(kps, desc, query))
            : (scene.SiftMatcher.KnnMatch(kps, desc, query), default);
    }

    internal static (Point2f Center, Rect Rect) GetViewportFromCorners(Point2f[] corners)
    {
        if (corners.Length != 4)
        {
            return default;
        }

        // 单应性保持直线相交。两条对角线的交点就是 KnnMatch 投影的原图中心。
        var p0 = corners[0];
        var p1 = corners[1];
        double ax = (double)corners[2].X - p0.X;
        double ay = (double)corners[2].Y - p0.Y;
        double bx = (double)corners[3].X - p1.X;
        double by = (double)corners[3].Y - p1.Y;
        double dx = (double)p1.X - p0.X;
        double dy = (double)p1.Y - p0.Y;
        double determinant = ax * by - ay * bx;
        double t = (dx * by - dy * bx) / determinant;
        double u = (dx * ay - dy * ax) / determinant;
        var center = new Point2f((float)(p0.X + t * ax), (float)(p0.Y + t * ay));
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y))
        {
            return default;
        }

        // 跨越投影奇点时交点在对角线段之外，不能把四角外接框用于点击。
        var rect = t is > 0 and < 1 && u is > 0 and < 1 ? Cv2.BoundingRect(corners) : default;
        return (center, rect);
    }

    private static Rect MatchRectWithDownscaleFallback(
        SceneBaseMap scene,
        KeyPoint[] kps,
        Mat desc,
        Mat greyBigMapMat,
        Func<Rect, bool> validator,
        bool allowFullResFallback)
    {
        if (greyBigMapMat.Width > 1000)
        {
            using var halfGrey = ResizeHelper.Resize(greyBigMapMat, 0.5);
            var fastRect = scene.SiftMatcher.KnnMatchRect(kps, desc, halfGrey);
            if (validator(fastRect))
            {
                return fastRect;
            }
        }

        if (!allowFullResFallback)
        {
            return default;
        }

        var fullRect = scene.SiftMatcher.KnnMatchRect(kps, desc, greyBigMapMat);
        return validator(fullRect) ? fullRect : default;
    }

    private static bool TryBuildTeyvatMergedBlock(
        SceneBaseMap teyvat,
        Mat greyBigMapMat,
        Point2f genshinCenter,
        double genshinRadius,
        out BetterGenshinImpact.Core.Recognition.OpenCv.Model.KeyPointFeatureBlock merged,
        out double blockWidthScale)
    {
        merged = default!;
        blockWidthScale = 0;

        if (teyvat is null
            || greyBigMapMat is null
            || greyBigMapMat.Empty()
            || genshinRadius <= 0
            || !float.IsFinite(genshinCenter.X)
            || !float.IsFinite(genshinCenter.Y))
        {
            return false;
        }

        var layer = BigMapTeyvat256Layer.GetInstance(teyvat);
        var splitBlocks = layer.SplitBlocks;
        if (splitBlocks is null || splitBlocks.Length == 0 || splitBlocks[0].Length == 0 || layer.TrainDescriptors.Empty())
        {
            return false;
        }

        int rows = splitBlocks.Length;
        int cols = splitBlocks[0].Length;

        const int scaleTo2048 = BigMapTeyvat256Layer.BigMap256ScaleTo2048;
        var mapSize256 = new Size(teyvat.MapSize.Width / scaleTo2048, teyvat.MapSize.Height / scaleTo2048);
        if (mapSize256.Width <= 0 || mapSize256.Height <= 0)
        {
            return false;
        }

        var centerImg2048 = teyvat.ConvertGenshinMapCoordinatesToImageCoordinates(genshinCenter);
        if (!float.IsFinite(centerImg2048.X) || !float.IsFinite(centerImg2048.Y))
        {
            return false;
        }

        double cx256 = centerImg2048.X / scaleTo2048;
        double cy256 = centerImg2048.Y / scaleTo2048;
        blockWidthScale = GetMapImageBlockWidthScale(teyvat);
        if (blockWidthScale <= 0)
        {
            return false;
        }

        double r256 = genshinRadius * blockWidthScale / scaleTo2048;
        if (cx256 + r256 < 0 || cy256 + r256 < 0 || cx256 - r256 >= mapSize256.Width || cy256 - r256 >= mapSize256.Height)
        {
            return false;
        }

        var priorRect = new Rect(
            (int)Math.Floor(cx256 - r256),
            (int)Math.Floor(cy256 - r256),
            Math.Max(1, (int)Math.Ceiling(r256 * 2)),
            Math.Max(1, (int)Math.Ceiling(r256 * 2)));

        var (rowStart, rowEnd, colStart, colEnd) = KeyPointFeatureBlockHelper.GetCellRange(mapSize256, rows, cols, priorRect);
        merged = KeyPointFeatureBlockHelper.MergeFeaturesInRange(
            splitBlocks,
            layer.TrainDescriptors,
            rowStart - 1,
            rowEnd + 1,
            colStart - 1,
            colEnd + 1);
        return true;
    }

    private static bool TryBuildNonTeyvatSubFeatures(
        SceneBaseMap scene,
        Point2f priorGenshin,
        double radiusGenshin,
        int minKeyPoints,
        out KeyPoint[] subKps,
        out Mat subDesc)
    {
        subKps = [];
        subDesc = null!;

        if (scene is null
            || scene.Layers.Count == 0
            || !float.IsFinite(priorGenshin.X)
            || !float.IsFinite(priorGenshin.Y)
            || radiusGenshin <= 0)
        {
            return false;
        }

        var layer = scene.Layers[0];
        if (layer.TrainKeyPoints.Length == 0 || layer.TrainDescriptors.Empty())
        {
            return false;
        }

        var centerImg = scene.ConvertGenshinMapCoordinatesToImageCoordinates(priorGenshin);
        if (!float.IsFinite(centerImg.X) || !float.IsFinite(centerImg.Y))
        {
            return false;
        }

        double blockWidthScale = GetMapImageBlockWidthScale(scene);
        if (blockWidthScale <= 0)
        {
            return false;
        }

        double rImg = radiusGenshin * blockWidthScale;
        if (centerImg.X + rImg < 0 || centerImg.Y + rImg < 0
            || centerImg.X - rImg > scene.MapSize.Width || centerImg.Y - rImg > scene.MapSize.Height)
        {
            return false;
        }

        var idx = new List<int>();
        for (int i = 0; i < layer.TrainKeyPoints.Length; i++)
        {
            var kp = layer.TrainKeyPoints[i].Pt;
            if (Math.Abs(kp.X - centerImg.X) <= rImg && Math.Abs(kp.Y - centerImg.Y) <= rImg)
            {
                idx.Add(i);
            }
        }

        if (idx.Count < minKeyPoints)
        {
            return false;
        }

        subKps = new KeyPoint[idx.Count];
        subDesc = new Mat(idx.Count, layer.TrainDescriptors.Cols, MatType.CV_32FC1);
        for (int j = 0; j < idx.Count; j++)
        {
            subKps[j] = layer.TrainKeyPoints[idx[j]];
            layer.TrainDescriptors.Row(idx[j]).CopyTo(subDesc.Row(j));
        }

        return true;
    }

    internal static bool IsBigMapRectPlausible(
        Rect rect,
        bool isTeyvat,
        int captureWidth,
        int captureHeight,
        double zoomOutMax1080PRatio,
        double currentZoom,
        double mapScaleFactor,
        SceneBaseMap scene,
        Point2f? expectedCenterGenshin,
        double maxCenterDistGenshin)
    {
        if (!IsRectSizeAndAspectValid(
                rect,
                minWidth: isTeyvat ? 20 : 40,
                minHeight: isTeyvat ? 12 : 25,
                captureWidth,
                captureHeight,
                minAspectRatio: isTeyvat ? 0.80 : 0.65,
                maxAspectRatio: isTeyvat ? 1.25 : 1.45))
        {
            return false;
        }

        int scale = isTeyvat ? BigMapTeyvat256Layer.BigMap256ScaleTo2048 : 1;
        var scaledRect = new Rect(rect.X * scale, rect.Y * scale, rect.Width * scale, rect.Height * scale);
        if (scene.ConvertImageCoordinatesToGenshinMapCoordinates(scaledRect) is not { Width: > 0, Height: > 0 } converted)
        {
            return false;
        }

        if ((isTeyvat || scene is MoonCanonMap)
            && currentZoom is >= 1.0 and <= 6.0 && mapScaleFactor > 0 && zoomOutMax1080PRatio > 0)
        {
            double effectiveZoom = TeleportClickSafeZone.GetEffectiveZoom(
                isTeyvat ? MapTypes.Teyvat.ToString() : MapTypes.MoonCanon.ToString(), currentZoom);
            double expectedWorldWidth = captureWidth / zoomOutMax1080PRatio * effectiveZoom / mapScaleFactor;
            if (converted.Width < expectedWorldWidth * 0.65 || converted.Width > expectedWorldWidth * 1.50)
            {
                return false;
            }
        }

        if (expectedCenterGenshin is Point2f prior && maxCenterDistGenshin > 0)
        {
            var center = new Point2f(converted.X + converted.Width / 2f, converted.Y + converted.Height / 2f);
            double distance = Math.Sqrt(Math.Pow(center.X - prior.X, 2) + Math.Pow(center.Y - prior.Y, 2));
            return distance <= maxCenterDistGenshin;
        }

        return true;
    }

    private static bool IsRectSizeAndAspectValid(
        Rect rect,
        int minWidth,
        int minHeight,
        int captureWidth,
        int captureHeight,
        double minAspectRatio = 0.65,
        double maxAspectRatio = 1.45)
    {
        if (rect == default || rect.Width <= minWidth || rect.Height <= minHeight)
        {
            return false;
        }

        double targetAspect = captureWidth / (double)Math.Max(1, captureHeight);
        double foundAspect = rect.Width / (double)rect.Height;
        double aspectRatio = foundAspect / targetAspect;
        return double.IsFinite(aspectRatio) && aspectRatio >= minAspectRatio && aspectRatio <= maxAspectRatio;
    }

    internal static bool IsLocalRectValid(
        Rect rect,
        SceneBaseMap scene,
        Size captureSize,
        Point2f expectedCenterGenshin,
        double effectiveRadius,
        bool isTeyvat)
    {
        if (!IsRectSizeAndAspectValid(
                rect,
                minWidth: isTeyvat ? 20 : 40,
                minHeight: isTeyvat ? 12 : 25,
                captureSize.Width,
                captureSize.Height,
                minAspectRatio: isTeyvat ? 0.80 : 0.65,
                maxAspectRatio: isTeyvat ? 1.25 : 1.45))
        {
            return false;
        }

        int scaleTo2048 = isTeyvat ? BigMapTeyvat256Layer.BigMap256ScaleTo2048 : 1;
        var centerImg = new Point2f(
            (rect.X + rect.Width / 2f) * scaleTo2048,
            (rect.Y + rect.Height / 2f) * scaleTo2048);
        var foundGenshin = scene.ConvertImageCoordinatesToGenshinMapCoordinates(centerImg);
        if (foundGenshin is not Point2f fg)
        {
            return false;
        }

        double dist = Math.Sqrt(
            Math.Pow(fg.X - expectedCenterGenshin.X, 2) +
            Math.Pow(fg.Y - expectedCenterGenshin.Y, 2));
        return double.IsFinite(dist) && dist <= effectiveRadius * 1.25;
    }
}

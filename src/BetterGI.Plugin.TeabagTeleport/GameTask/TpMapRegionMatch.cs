using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.Core.Recognition.OpenCv.FeatureMatch;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Layer;
using OpenCvSharp;
using System;

namespace BetterGI.Plugin.TeabagTeleport;

/// <summary>
/// 茶包快速拖动传送（TpTaskFastDrag）专属的大地图范围内匹配定位器。
/// 基于宿主公开的 <see cref="BigMapTeyvat256Layer"/>、<see cref="KeyPointFeatureBlockHelper"/> 与
/// <see cref="SceneBaseMap"/> 还原“按先验区块限定范围”的局部匹配能力，供提瓦特大地图分层先验与
/// 拖动先验调用；同时提供统一的坐标缩放换算助手，避免依赖未赋值的 <c>SceneBaseMap.MapImageBlockWidth</c>。
/// </summary>
public static class TpMapRegionMatch
{
    /// <summary>
    /// 通过 <see cref="SceneBaseMap.ConvertGenshinMapCoordinatesToImageCoordinates(Point2f?)"/> 推算
    /// “图像坐标系相对原神 1024 坐标系的缩放比例”（提瓦特 2048 块为 2.0，其余 1024 块独立地图为 1.0）。
    /// 宿主 <c>SceneBaseMap.MapImageBlockWidth</c> 属性在构造后未赋值（恒为 0），改用坐标换算可精确还原。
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
    /// 按区块限定范围定位（返回 256 尺度图像坐标中心点）。
    /// </summary>
    /// <param name="teyvat">大地图 SceneBaseMap。</param>
    /// <param name="greyBigMapMat">大地图灰度图。</param>
    /// <param name="genshinCenter">先验中心（原神坐标）。</param>
    /// <param name="genshinRadius">先验半径（原神坐标）。</param>
    /// <returns>256 尺度图像坐标中心点；范围无效、区块特征不足或异常时返回 default，由调用方降级。</returns>
    public static Point2f GetBigMapPositionInRange(SceneBaseMap teyvat, Mat greyBigMapMat, Point2f genshinCenter, double genshinRadius)
    {
        if (teyvat is null
            || greyBigMapMat is null
            || greyBigMapMat.Empty()
            || genshinRadius <= 0
            || !float.IsFinite(genshinCenter.X)
            || !float.IsFinite(genshinCenter.Y))
        {
            return default;
        }

        var layer = BigMapTeyvat256Layer.GetInstance(teyvat);
        var splitBlocks = layer.SplitBlocks;
        if (splitBlocks is null || splitBlocks.Length == 0 || splitBlocks[0].Length == 0 || layer.TrainDescriptors.Empty())
        {
            return default;
        }

        int rows = splitBlocks.Length;
        int cols = splitBlocks[0].Length;

        const int scaleTo2048 = BigMapTeyvat256Layer.BigMap256ScaleTo2048;
        var mapSize256 = new Size(teyvat.MapSize.Width / scaleTo2048, teyvat.MapSize.Height / scaleTo2048);
        if (mapSize256.Width <= 0 || mapSize256.Height <= 0)
        {
            return default;
        }

        var centerImg2048 = teyvat.ConvertGenshinMapCoordinatesToImageCoordinates(genshinCenter);
        if (!float.IsFinite(centerImg2048.X) || !float.IsFinite(centerImg2048.Y))
        {
            return default;
        }

        double cx256 = centerImg2048.X / scaleTo2048;
        double cy256 = centerImg2048.Y / scaleTo2048;
        double blockWidthScale = GetMapImageBlockWidthScale(teyvat);
        if (blockWidthScale <= 0)
        {
            return default;
        }

        double r256 = genshinRadius * blockWidthScale / scaleTo2048;
        if (cx256 + r256 < 0 || cy256 + r256 < 0 || cx256 - r256 >= mapSize256.Width || cy256 - r256 >= mapSize256.Height)
        {
            return default;
        }

        var priorRect = new Rect(
            (int)Math.Floor(cx256 - r256),
            (int)Math.Floor(cy256 - r256),
            Math.Max(1, (int)Math.Ceiling(r256 * 2)),
            Math.Max(1, (int)Math.Ceiling(r256 * 2)));

        var (rowStart, rowEnd, colStart, colEnd) = KeyPointFeatureBlockHelper.GetCellRange(mapSize256, rows, cols, priorRect);
        rowStart -= 1;
        rowEnd += 1;
        colStart -= 1;
        colEnd += 1;

        var merged = KeyPointFeatureBlockHelper.MergeFeaturesInRange(splitBlocks, layer.TrainDescriptors, rowStart, rowEnd, colStart, colEnd);
        using var mergedDescriptor = merged.Descriptor;
        if (mergedDescriptor is null || mergedDescriptor.Empty() || merged.KeyPointArray.Length < 4)
        {
            return default;
        }

        using var greyResized = ResizeHelper.Resize(greyBigMapMat, 1d / 4);
        return teyvat.SiftMatcher.Match(merged.KeyPointArray, mergedDescriptor, greyResized);
    }
}

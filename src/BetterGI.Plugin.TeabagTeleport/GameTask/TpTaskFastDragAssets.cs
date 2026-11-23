using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Model.Assets;
using BetterGenshinImpact.GameTask.QuickTeleport.Assets;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Drawing;

namespace BetterGI.Plugin.TeabagTeleport;

/// <summary>
/// 茶包快速拖动传送（TpTaskFastDrag）专属资产封装。
/// 自持加载 TpTaskFastDrag 需要的 5 个自持模板
/// （GoTeleport / MapCloseButtonWhite / MapScaleButtonFastDrag / MapUndergroundToGroundButtonFastDrag / MapUndergroundSwitchButtonFastDrag）；
/// MapChooseIcon 相关成员（Roi / GreyMatList）为公版 QuickTeleportAssets 也存在的基础成员，此处继续转发复用。
/// </summary>
public sealed class TpTaskFastDragAssets
{
    /// <summary>按插件目录 + 捕获分辨率缓存。</summary>
    private static readonly AssetsCache<(string PluginDirectory, CaptureSize CaptureSize), TpTaskFastDragAssets> Cache =
        new(static key => new TpTaskFastDragAssets(key.PluginDirectory, key.CaptureSize));

    private readonly QuickTeleportAssets _publicAssets;

    private TpTaskFastDragAssets(string pluginDirectory, CaptureSize captureSize)
    {
        if (string.IsNullOrWhiteSpace(pluginDirectory))
        {
            throw new ArgumentException("插件目录不能为空", nameof(pluginDirectory));
        }

        // 复用公版 QuickTeleportAssets 的分辨率资产实例（取 MapChooseIcon 成员，公版也有）。
        _publicAssets = QuickTeleportAssets.Get(captureSize.Width, captureSize.Height);

        Rect captureRect = captureSize.CaptureRect;
        double scale = captureSize.AssetScale;

        MapScaleButtonRo = new RecognitionObject
        {
            Name = "MapScaleButtonFastDrag",
            RecognitionType = RecognitionTypes.TemplateMatch,
            TemplateImageMat = TeabagAssetLoader.LoadAssetImage(pluginDirectory, "QuickTeleport", "MapScaleButtonFastDrag.png", captureSize.Width, captureSize.Height),
            RegionOfInterest = new Rect((int)(30 * scale),
                (int)(440 * scale),
                (int)(40 * scale),
                (int)(200 * scale)),
            UseMask = true,
            MaskColor = Color.FromArgb(0, 255, 0),
            DrawOnWindow = true,
            Use3Channels = true,
            TemplateMatchMode = TemplateMatchModes.SqDiffNormed,
            Threshold = 0.95
        }.InitTemplate();

        TeleportButtonRo = new RecognitionObject
        {
            Name = "GoTeleport",
            RecognitionType = RecognitionTypes.TemplateMatch,
            TemplateImageMat = TeabagAssetLoader.LoadAssetImage(pluginDirectory, "QuickTeleport", "GoTeleport.png", captureSize.Width, captureSize.Height),
            RegionOfInterest = new Rect((int)(1440 * scale),
                captureRect.Height - (int)(120 * scale),
                (int)(100 * scale),
                (int)(120 * scale)),
            DrawOnWindow = false
        }.InitTemplate();

        MapCloseButtonWhiteRo = new RecognitionObject
        {
            Name = "MapCloseButton",
            RecognitionType = RecognitionTypes.TemplateMatch,
            TemplateImageMat = TeabagAssetLoader.LoadAssetImage(pluginDirectory, "QuickTeleport", "MapCloseButtonWhite.png", captureSize.Width, captureSize.Height),
            RegionOfInterest = new Rect(captureRect.Width - (int)(80 * scale),
                (int)(5 * scale),
                (int)(70 * scale),
                (int)(70 * scale)),
            DrawOnWindow = true
        }.InitTemplate();

        MapUndergroundToGroundButtonRo = new RecognitionObject
        {
            Name = "MapUndergroundToGroundButtonFastDrag",
            RecognitionType = RecognitionTypes.TemplateMatch,
            TemplateImageMat = TeabagAssetLoader.LoadAssetImage(pluginDirectory, "QuickTeleport", "MapUndergroundToGroundButtonFastDrag.png", captureSize.Width, captureSize.Height),
            RegionOfInterest = new Rect(captureRect.Width - (int)(120 * scale),
                (int)(250 * scale),
                (int)(90 * scale),
                (int)(570 * scale)),
            UseMask = true,
            Use3Channels = true,
            MaskColor = Color.FromArgb(0, 255, 0),
            DrawOnWindow = true,
            Threshold = 0.85
        }.InitTemplate();

        MapUndergroundSwitchButtonRo = new RecognitionObject
        {
            Name = "MapUndergroundSwitchButtonFastDrag",
            RecognitionType = RecognitionTypes.TemplateMatch,
            TemplateImageMat = TeabagAssetLoader.LoadAssetImage(pluginDirectory, "QuickTeleport", "MapUndergroundSwitchButtonFastDrag.png", captureSize.Width, captureSize.Height),
            RegionOfInterest = new Rect(captureRect.Width - (int)(120 * scale),
                (int)(250 * scale),
                (int)(90 * scale),
                (int)(570 * scale)),
            Use3Channels = true,
            UseMask = true,
            MaskColor = Color.FromArgb(0, 255, 0),
            DrawOnWindow = true,
            Threshold = 0.8
        }.InitTemplate();
    }

    /// <summary>传送按钮（"快速传送"触发按钮）。茶包自持加载。</summary>
    public RecognitionObject TeleportButtonRo { get; }

    /// <summary>大地图缩放滑轨按钮。茶包自持加载。</summary>
    public RecognitionObject MapScaleButtonRo { get; }

    /// <summary>弹出层（含地区菜单）的白色 X 关闭按钮。茶包自持加载。</summary>
    public RecognitionObject MapCloseButtonWhiteRo { get; }

    /// <summary>地下切回地上图层按钮。茶包自持加载。</summary>
    public RecognitionObject MapUndergroundToGroundButtonRo { get; }

    /// <summary>大地图地下图层开关（检测是否在地下）。茶包自持加载。</summary>
    public RecognitionObject MapUndergroundSwitchButtonRo { get; }

    /// <summary>传送点选择图标的 ROI 区域。复用自 <see cref="QuickTeleportAssets.MapChooseIconRoi"/>。</summary>
    public Rect MapChooseIconRoi => _publicAssets.MapChooseIconRoi;

    /// <summary>传送点选择图标灰度图列表。复用自 <see cref="QuickTeleportAssets.MapChooseIconGreyMatList"/>。</summary>
    public IReadOnlyList<Mat> MapChooseIconGreyMatList => _publicAssets.MapChooseIconGreyMatList;

    /// <summary>按插件目录和捕获区获取资产。</summary>
    public static TpTaskFastDragAssets Get(string pluginDirectory, BetterGenshinImpact.GameTask.Model.Area.Region region)
        => Cache.Get((pluginDirectory, CaptureSize.From(region)));

    /// <summary>按插件目录和捕获宽高获取资产。</summary>
    public static TpTaskFastDragAssets Get(string pluginDirectory, int captureWidth, int captureHeight)
        => Cache.Get((pluginDirectory, new CaptureSize(captureWidth, captureHeight)));
}

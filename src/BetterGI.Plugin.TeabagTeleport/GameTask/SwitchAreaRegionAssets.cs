using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Model.Assets;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Drawing;

namespace BetterGI.Plugin.TeabagTeleport;

/// <summary>
/// SwitchArea 地区菜单模板资产（switch-area-template-match spec）。
/// 加载全部地区模板，建 areaName → RecognitionObject 映射（Use3Channels，无掩码）。
/// 模板文件缺失 / 加载失败 → 该地区跳过（Get 返回 null），走 OCR 兜底，不抛异常。
/// 按（插件目录, 捕获分辨率）缓存。
/// </summary>
internal sealed class SwitchAreaRegionAssets
{
    private static readonly AssetsCache<(string PluginDirectory, CaptureSize CaptureSize), SwitchAreaRegionAssets> Cache =
        new(static key => new SwitchAreaRegionAssets(key.PluginDirectory, key.CaptureSize));

    /// <summary>
    /// 全部 16 个地区名（8 大区 + 6 独立地图 + 尘歌壶/千星奇域）。
    /// 保持中文名，作为 _byAreaName / Get() / AreaNames 的 key。
    /// </summary>
    private static readonly string[] AllAreaNames =
    [
        "蒙德", "璃月", "稻妻", "须弥", "枫丹", "纳塔", "挪德卡莱", "至冬",
        "层岩巨渊", "渊下宫", "旧日之海", "远古圣山", "空之神殿", "霜月",
        "尘歌壶", "千星奇域"
    ];

    /// <summary>
    /// 中文地区名 → 英文模板文件名（避免 OpenCV 读取中文路径异常）。
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> AreaNameToTemplateFile = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["蒙德"] = "switch\\mengde.png",
        ["璃月"] = "switch\\liyue.png",
        ["稻妻"] = "switch\\daozhi.png",
        ["须弥"] = "switch\\xumi.png",
        ["枫丹"] = "switch\\fengdan.png",
        ["纳塔"] = "switch\\nata.png",
        ["挪德卡莱"] = "switch\\nuodekalai.png",
        ["至冬"] = "switch\\zhidong.png",
        ["层岩巨渊"] = "switch\\cengyanjuyuan.png",
        ["渊下宫"] = "switch\\yuanxiagong.png",
        ["旧日之海"] = "switch\\jiurizhihai.png",
        ["远古圣山"] = "switch\\yuangushanshan.png",
        ["空之神殿"] = "switch\\kongzhishendian.png",
        ["霜月"] = "switch\\shuangyue.png",
        ["尘歌壶"] = "switch\\chengehu.png",
        ["千星奇域"] = "switch\\qianxingqiyu.png",
    };

    private readonly IReadOnlyDictionary<string, RecognitionObject> _byAreaName;
    private readonly IReadOnlyDictionary<string, RecognitionObject> _byAreaNameB;

    private SwitchAreaRegionAssets(string pluginDirectory, CaptureSize captureSize)
    {
        if (string.IsNullOrWhiteSpace(pluginDirectory))
        {
            throw new ArgumentException("插件目录不能为空", nameof(pluginDirectory));
        }

        int w = captureSize.Width;
        int h = captureSize.Height;
        // ROI = 右 1/3，与 SwitchArea 现有 OCR 分支一致
        Rect roi = new(w * 2 / 3, 0, w / 3, h);

        var dict = new Dictionary<string, RecognitionObject>();
        var dictB = new Dictionary<string, RecognitionObject>();
        foreach (var areaName in AllAreaNames)
        {
            if (AreaNameToTemplateFile.TryGetValue(areaName, out var primaryFile)
                && TryBuildFile(pluginDirectory, areaName, primaryFile, w, h, roi) is { } ro)
            {
                dict[areaName] = ro;
            }

            if (GetBFile(areaName) is { } bFile
                && TryBuildFile(pluginDirectory, areaName, bFile, w, h, roi) is { } roB)
            {
                dictB[areaName] = roB;
            }
        }
        _byAreaName = dict;
        _byAreaNameB = dictB;
    }

    private static string? GetBFile(string areaName)
    {
        if (!AreaNameToTemplateFile.TryGetValue(areaName, out var primaryFile))
        {
            return null;
        }

        int idx = primaryFile.LastIndexOf('\\');
        string fileName = idx >= 0 ? primaryFile[(idx + 1)..] : primaryFile;
        string baseName = fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^4]
            : fileName;
        return $"switch\\{baseName}b.png";
    }

    private static RecognitionObject? TryBuildFile(string pluginDirectory, string areaName, string templateFile, int w, int h, Rect roi)
    {
        try
        {
            var mat = TeabagAssetLoader.LoadAssetImage(pluginDirectory, "QuickTeleport", templateFile, w, h);
            return new RecognitionObject
            {
                Name = areaName,
                RecognitionType = RecognitionTypes.TemplateMatch,
                TemplateImageMat = mat,
                RegionOfInterest = roi,
                Use3Channels = true,
                DrawOnWindow = false,
                Threshold = 0.8
            }.InitTemplate();
        }
        catch
        {
            return null;
        }
    }

    public RecognitionObject? Get(string areaName) => _byAreaName.TryGetValue(areaName, out var ro) ? ro : null;

    public bool Contains(string areaName) => _byAreaName.ContainsKey(areaName);

    public IReadOnlyCollection<string> AreaNames => AllAreaNames;

    public static SwitchAreaRegionAssets Get(string pluginDirectory, int captureWidth, int captureHeight)
        => Cache.Get((pluginDirectory, new CaptureSize(captureWidth, captureHeight)));

    public Rect? MatchInAllCells(ImageRegion ra, string areaName)
    {
        if (TryMatch(ra, Get(areaName)) is { } hit1)
        {
            return hit1;
        }

        if (TryMatch(ra, GetB(areaName)) is { } hit2)
        {
            return hit2;
        }

        return null;
    }

    private Rect? TryMatch(ImageRegion ra, RecognitionObject? templateRo)
    {
        if (templateRo == null)
        {
            return null;
        }

        using var hit = ra.Find(templateRo);
        double score = hit.MatchScore ?? 0d;
        if (hit.IsExist() && SwitchAreaTemplateMatchDecisions.IsHit(score, templateRo.Threshold))
        {
            return new Rect(hit.X, hit.Y, hit.Width, hit.Height);
        }

        return null;
    }

    public RecognitionObject? GetB(string areaName) => _byAreaNameB.TryGetValue(areaName, out var ro) ? ro : null;
}

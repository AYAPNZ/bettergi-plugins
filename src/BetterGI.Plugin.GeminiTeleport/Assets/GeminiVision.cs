using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 多语言复苏弹窗检测器（替代主程序 internal 的 Bv.IsInRevivePrompt）。
/// </summary>
internal static class GeminiVision
{
    private static readonly IReadOnlyList<string> ReviveKeywords =
    [
        "复苏",
        "復甦",
        "revival",
        "réanimation",
        "Rianima",
    ];

    public static bool IsInRevivePrompt(ImageRegion region)
    {
        using var confirmRectArea = region.Find(RecognitionAssets.Get("AutoFight", "Confirm", region));
        if (!confirmRectArea.IsEmpty())
        {
            var list = region.FindMulti(new RecognitionObject
            {
                RecognitionType = RecognitionTypes.Ocr,
                RegionOfInterest = new Rect(0, 0, region.Width, region.Height / 2)
            });

            if (list.Any(r => ReviveKeywords.Any(k => r.Text.Contains(k, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }
}

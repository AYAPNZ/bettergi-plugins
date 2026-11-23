using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGI.Plugin.TeabagTeleport;

/// <summary>
/// 插件侧的视觉判定补充。
///
/// 【为什么需要】茶包版传送依赖 <c>Bv.IsInRevivePrompt</c>，该成员在茶包版与宿主中均为
/// <c>internal</c>，插件不可见。此处按原实现复刻：先找 AutoFight 的 Confirm 图标，
/// 命中后对屏幕上半部分 OCR，文本含「复苏」即判定为复苏弹窗。
///
/// 【语言覆盖】原实现按 <c>OtherConfig.GameCultureInfoName</c> 走本地化器取「复苏」的译文。
/// 插件无法访问宿主 DI 容器与本地化器，故直接内置宿主 BvResxHelper 中 5 种语言的实际译文
/// （取自 zh-Hans / zh-Hant / en / fr / it 的 .resx），覆盖范围与原实现一致。
/// </summary>
internal static class TeabagVision
{
    /// <summary>
    /// 「复苏」在宿主 BvResxHelper 各语言资源中的实际译文。
    /// 逐条取自 <c>GameTask\Common\BgiVision\BvResxHelper.{lang}.resx</c>。
    /// </summary>
    private static readonly IReadOnlyList<string> ReviveKeywords =
    [
        "复苏",     // zh-Hans
        "復甦",     // zh-Hant
        "revival",  // en
        "réanimation", // fr
        "Rianima",  // it
    ];

    /// <summary>
    /// 是否出现复苏提示。
    /// 原实现：先找 AutoFight 的 Confirm 图标，命中后对屏幕上 OCR，文本含「复苏」即判定为复苏弹窗。
    /// </summary>
    /// <param name="region">当前截图。</param>
    /// <returns>出现复苏提示时为 true。</returns>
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

            // 任一语言的「复苏」译文命中即判定为复苏弹窗（大小写不敏感，兼顾 OCR 大小写抖动）。
            if (list.Any(r => ReviveKeywords.Any(k =>
                    r.Text.Contains(k, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }
}

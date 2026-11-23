using System;
using System.IO;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using OpenCvSharp;

namespace BetterGI.Plugin.TeabagTeleport;

/// <summary>
/// 插件侧的素材加载器，等价替代主程序的 <c>GameTaskManager.LoadAssetImage</c>。
///
/// 【为什么需要】主程序的 GameTaskManager 为 internal，插件不可见；而茶包快速传送的
/// 按钮与切区模板原本经由 <c>GameTaskManager.LoadAssetImage("QuickTeleport", name, w, h)</c> 加载。
/// 这里按主程序原实现语义复刻：
///  1. 从随包分发的插件目录 Assets/{featName}/{fileName} 读取；
///  2. 用 <see cref="Mat.FromStream(Stream, ImreadModes)"/> 以 Color 模式解码；
///  3. 仅当宽度小于 1920 时按 <c>width / 1920</c> 缩小（与主程序及 <see cref="CaptureSize.AssetScale"/> 一致，只缩不放）。
///
/// 素材文件由插件自身以 <c>BgiPluginContent</c> 随包分发，位于插件目录的 Assets 下，
/// 因此不依赖主程序安装目录中的素材，插件可独立部署。
/// </summary>
internal static class TeabagAssetLoader
{
    /// <summary>基准素材宽度（素材本身按 1920×1080 采集）。</summary>
    private const int BaseWidth = 1920;

    /// <summary>
    /// 从插件目录加载一张 1920×1080 素材，并在宽度小于 1920 时按目标宽度等比缩小。
    /// </summary>
    /// <param name="pluginDirectory">插件安装目录（含 Assets 子目录）。</param>
    /// <param name="featName">主程序素材特性名（保持与原调用一致，如 QuickTeleport）。</param>
    /// <param name="fileName">素材文件名（如 MapScaleButtonFastDrag.png）。</param>
    /// <param name="width">当前捕获区域宽度。</param>
    /// <param name="height">当前捕获区域高度。</param>
    /// <returns>按目标捕获尺寸适配的素材；文件缺失时抛 <see cref="FileNotFoundException"/>，与主程序一致。</returns>
    public static Mat LoadAssetImage(string pluginDirectory, string featName, string fileName, int width, int height)
    {
        // 插件素材随包布局：<plugin>/Assets/{featName}/{fileName}
        var filePath = Path.Combine(pluginDirectory, "Assets", featName, fileName);
        if (!File.Exists(filePath))
        {
            // 回退：部分素材直接位于 Assets 根（打包布局差异容错）
            var fallback = Path.Combine(pluginDirectory, "Assets", fileName);
            if (File.Exists(fallback))
            {
                filePath = fallback;
            }
            else
            {
                throw new FileNotFoundException($"未找到{featName}中的{fileName}文件", filePath);
            }
        }

        Mat mat;
        using (var stream = File.OpenRead(filePath))
        {
            mat = Mat.FromStream(stream, ImreadModes.Color);
        }

        // 与主程序 GameTaskManager.LoadAssetImage 及 CaptureSize.AssetScale 一致：只缩不放
        if (width < BaseWidth)
        {
            var scale = width / (double)BaseWidth;
            var resized = ResizeHelper.Resize(mat, scale);
            if (!ReferenceEquals(resized, mat))
            {
                mat.Dispose();
                mat = resized;
            }
        }

        return mat;
    }
}

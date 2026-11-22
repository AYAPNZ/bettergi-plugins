using System.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Plugins;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Runtime;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 基米传送任务工厂（实现标识 gemini_teleport.gemini）。
/// </summary>
[PluggableImpl("gemini", "基米传送",
    Description = "基于小地图并行定位、局部区块匹配与耗时代价最短路规划的极速高稳传送插件（支持前景极速点击、小幅度滚轮缩放与内置 Debug 性能探测）。")]
public sealed class GeminiTpTaskFactory(IPluginContext plugin) : ITpTaskFactory
{
    /// <inheritdoc />
    public ITpTask Create(GameRuntime runtime, AllConfig config, CancellationToken ct)
    {
        var settings = plugin.Settings.Load<GeminiTeleportSettings>().Normalize();
        return new GeminiTpTask(
            runtime,
            config,
            ct,
            settings,
            plugin.Logger,
            plugin.PluginDirectory,
            plugin.DataDirectory);
    }
}

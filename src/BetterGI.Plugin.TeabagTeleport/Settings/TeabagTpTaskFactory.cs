using System.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Plugins;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Runtime;

namespace BetterGI.Plugin.TeabagTeleport;

/// <summary>
/// 茶包快速拖动传送，实现标识为 teabag_teleport.fast_drag：创建 <see cref="TpTaskFastDrag"/>。
/// 传送参数读主程序 <c>AllConfig.TpConfig</c>（用户在「传送」设置页的改动即刻生效）；
/// 仅 3 个茶包专属参数读插件设置 <see cref="TeabagTeleportSettings"/>。
/// </summary>
/// <param name="plugin">插件上下文：设置、插件目录、数据目录和日志。</param>
[PluggableImpl("fast_drag", "茶包快速传送",
    Description = "来自茶包版（oldteabag）的快速拖动传送：保留原版拖动、缩放与区域切换流程，按 F 键触发传送。基础参数沿用 BGI「传送」设置页，专属参数可在插件设置中调整。")]
public sealed class TeabagTpTaskFactory(IPluginContext plugin) : ITpTaskFactory
{
    /// <inheritdoc />
    public ITpTask Create(GameRuntime runtime, AllConfig config, CancellationToken ct)
    {
        // 每次创建都重新读设置，使设置界面的修改对之后创建的任务生效。
        var settings = plugin.Settings.Load<TeabagTeleportSettings>();
        return new TpTaskFastDrag(
            runtime,
            config,
            ct,
            settings,
            plugin.Logger,
            plugin.PluginDirectory,
            plugin.DataDirectory);
    }
}

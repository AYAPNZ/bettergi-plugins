using System.Windows.Controls;

namespace BetterGI.Plugin.TeabagTeleport;

/// <summary>
/// 茶包快速传送的设置界面，DataContext 为 <see cref="TeabagTeleportSettingsViewModel"/>。
/// </summary>
public partial class TeabagTeleportSettingsView : UserControl
{
    /// <summary>创建设置界面。</summary>
    public TeabagTeleportSettingsView() => InitializeComponent();
}

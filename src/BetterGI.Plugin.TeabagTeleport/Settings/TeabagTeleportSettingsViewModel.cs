using System;
using System.ComponentModel;
using BetterGenshinImpact.Core.Plugins;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterGI.Plugin.TeabagTeleport;

/// <summary>
/// 茶包快速传送的设置界面 VM，在插件页点击本插件的“设置”按钮后显示在弹窗中。
/// 属性变化后立即持久化，下一次传送时生效。
/// </summary>
[PluginSettingsView(typeof(TeabagTeleportSettingsView))]
public sealed partial class TeabagTeleportSettingsViewModel : ObservableObject
{
    private readonly IPluginContext _plugin;
    private bool _loading;

    /// <summary>地图缩小最小距离（像素，600~5000）。</summary>
    [ObservableProperty]
    private int _mapZoomOutDistance;

    /// <summary>地图放大最大距离（像素，200~600）。</summary>
    [ObservableProperty]
    private int _mapZoomInDistance;

    /// <summary>最大缩放等级（1.0~6.0）。</summary>
    [ObservableProperty]
    private double _maxZoomLevel;

    /// <summary>最小缩放等级（1.0~6.0）。</summary>
    [ObservableProperty]
    private double _minZoomLevel;

    /// <summary>鼠标移动的时间间隔（毫秒，1~100）。</summary>
    [ObservableProperty]
    private int _stepIntervalMilliseconds;

    /// <summary>传送操作延时（毫秒，10~200）。</summary>
    [ObservableProperty]
    private int _teleportOperationDelayMilliseconds;

    /// <summary>传送整体识别延时（0~5，0 为动态跑道，&gt;0 附加 1 + 0.2×v 延时倍率）。</summary>
    [ObservableProperty]
    private double _mapZoomDistanceForce;

    /// <summary>创建设置 VM 并读取已保存的插件设置。</summary>
    public TeabagTeleportSettingsViewModel(IPluginContext plugin)
    {
        _plugin = plugin;
        Apply(plugin.Settings.Load<TeabagTeleportSettings>());
    }

    /// <summary>实时展示当前延时模式与倍率说明。</summary>
    public string DelayModeDescription
    {
        get
        {
            double v = ClampForce(MapZoomDistanceForce);
            return v <= 0
                ? "当前模式：动态跑道（无额外延时，倍率 1.00×）"
                : $"当前模式：动态跑道 + 额外延时（倍率 {1.0 + v * 0.2:0.00}×）";
        }
    }

    /// <summary>恢复默认参数并立即保存。</summary>
    [RelayCommand]
    private void ResetToDefaults()
    {
        Apply(new TeabagTeleportSettings());
        Save();
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(DelayModeDescription))
        {
            return;
        }

        if (e.PropertyName == nameof(MapZoomDistanceForce))
        {
            OnPropertyChanged(nameof(DelayModeDescription));
        }

        if (!_loading)
        {
            Save();
        }
    }

    private void Apply(TeabagTeleportSettings settings)
    {
        _loading = true;
        try
        {
            double minZoom = ClampZoom(settings.MinZoomLevel, TeabagTeleportSettings.DefaultMinZoomLevel);
            double maxZoom = Math.Max(minZoom, ClampZoom(settings.MaxZoomLevel, TeabagTeleportSettings.DefaultMaxZoomLevel));

            MapZoomOutDistance = ClampMapZoomOutDistance(settings.MapZoomOutDistance);
            MapZoomInDistance = ClampMapZoomInDistance(settings.MapZoomInDistance);
            MinZoomLevel = minZoom;
            MaxZoomLevel = maxZoom;
            StepIntervalMilliseconds = ClampStepInterval(settings.StepIntervalMilliseconds);
            TeleportOperationDelayMilliseconds = ClampOperationDelay(settings.TeleportOperationDelayMilliseconds);
            MapZoomDistanceForce = ClampForce(settings.MapZoomDistanceForce);
        }
        finally
        {
            _loading = false;
        }

        OnPropertyChanged(nameof(DelayModeDescription));
    }

    private void Save()
    {
        double minZoom = ClampZoom(MinZoomLevel, TeabagTeleportSettings.DefaultMinZoomLevel);
        double maxZoom = Math.Max(minZoom, ClampZoom(MaxZoomLevel, TeabagTeleportSettings.DefaultMaxZoomLevel));

        _plugin.Settings.Save(new TeabagTeleportSettings
        {
            MapZoomOutDistance = ClampMapZoomOutDistance(MapZoomOutDistance),
            MapZoomInDistance = ClampMapZoomInDistance(MapZoomInDistance),
            MinZoomLevel = minZoom,
            MaxZoomLevel = maxZoom,
            StepIntervalMilliseconds = ClampStepInterval(StepIntervalMilliseconds),
            TeleportOperationDelayMilliseconds = ClampOperationDelay(TeleportOperationDelayMilliseconds),
            MapZoomDistanceForce = ClampForce(MapZoomDistanceForce),
        });
    }

    private static int ClampMapZoomOutDistance(int value)
        => Math.Clamp(value, 600, 5000);

    private static int ClampMapZoomInDistance(int value)
        => Math.Clamp(value, 200, 600);

    private static double ClampZoom(double value, double fallback)
        => double.IsFinite(value) ? Math.Clamp(value, 1.0d, 6.0d) : fallback;

    private static int ClampStepInterval(int value)
        => Math.Clamp(value, 1, 100);

    private static int ClampOperationDelay(int value)
        => Math.Clamp(value, 10, 200);

    private static double ClampForce(double value)
        => double.IsFinite(value) ? Math.Clamp(value, 0d, 5d) : TeabagTeleportSettings.DefaultMapZoomDistanceForce;
}

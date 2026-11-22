using System;
using System.ComponentModel;
using BetterGenshinImpact.Core.Plugins;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 基米传送设置界面 ViewModel。属性变更后即时持久化，下一次传送时生效。
/// </summary>
[PluginSettingsView(typeof(GeminiTeleportSettingsView))]
public sealed partial class GeminiTeleportSettingsViewModel : ObservableObject
{
    private readonly IPluginContext _plugin;
    private GeminiTeleportSettings _costWeightsSnapshot = new();
    private bool _loading;

    [ObservableProperty]
    private double _maxZoomLevel;

    [ObservableProperty]
    private double _minZoomLevel;

    [ObservableProperty]
    private int _stepIntervalMilliseconds;

    [ObservableProperty]
    private int _teleportOperationDelayMilliseconds;

    [ObservableProperty]
    private double _mapZoomDistanceForce;

    [ObservableProperty]
    private bool _enableWheelZoom;

    [ObservableProperty]
    private double _wheelZoomMaxDelta;

    [ObservableProperty]
    private bool _allowDragOutsideWindow;

    [ObservableProperty]
    private int _completionPollIntervalMilliseconds;

    [ObservableProperty]
    private bool _debugProbeMode;

    public GeminiTeleportSettingsViewModel(IPluginContext plugin)
    {
        _plugin = plugin;
        Apply(plugin.Settings.Load<GeminiTeleportSettings>());
    }

    /// <summary>实时展示当前延时模式与倍率说明。</summary>
    public string DelayModeDescription
    {
        get
        {
            double v = double.IsFinite(MapZoomDistanceForce) ? Math.Clamp(MapZoomDistanceForce, 0d, 5d) : 0d;
            return v <= 0
                ? "当前模式：无额外延时（倍率 1.00×）"
                : $"当前模式：附加整体识别延时（倍率 {1.0 + v * 0.2:0.00}×）";
        }
    }

    [RelayCommand]
    private void ResetToDefaults()
    {
        var defaults = new GeminiTeleportSettings();
        _costWeightsSnapshot = defaults;
        Apply(defaults);
        Save();
    }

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

    private void Apply(GeminiTeleportSettings rawSettings)
    {
        var settings = (rawSettings ?? new GeminiTeleportSettings()).Normalize();
        _costWeightsSnapshot = settings;
        _loading = true;
        try
        {
            MaxZoomLevel = settings.MaxZoomLevel;
            MinZoomLevel = settings.MinZoomLevel;
            StepIntervalMilliseconds = settings.StepIntervalMilliseconds;
            TeleportOperationDelayMilliseconds = settings.TeleportOperationDelayMilliseconds;
            MapZoomDistanceForce = settings.MapZoomDistanceForce;
            EnableWheelZoom = settings.EnableWheelZoom;
            WheelZoomMaxDelta = settings.WheelZoomMaxDelta;
            AllowDragOutsideWindow = settings.AllowDragOutsideWindow;
            CompletionPollIntervalMilliseconds = settings.CompletionPollIntervalMilliseconds;
            DebugProbeMode = settings.DebugProbeMode;
        }
        finally
        {
            _loading = false;
        }

        OnPropertyChanged(nameof(DelayModeDescription));
    }

    private void Save()
    {
        var normalized = new GeminiTeleportSettings
        {
            MaxZoomLevel = MaxZoomLevel,
            MinZoomLevel = MinZoomLevel,
            StepIntervalMilliseconds = StepIntervalMilliseconds,
            TeleportOperationDelayMilliseconds = TeleportOperationDelayMilliseconds,
            MapZoomDistanceForce = MapZoomDistanceForce,
            EnableWheelZoom = EnableWheelZoom,
            WheelZoomMaxDelta = WheelZoomMaxDelta,
            AllowDragOutsideWindow = AllowDragOutsideWindow,
            CompletionPollIntervalMilliseconds = CompletionPollIntervalMilliseconds,
            DebugProbeMode = DebugProbeMode,
            CostModelVersion = _costWeightsSnapshot.CostModelVersion,
            CostSwitchAreaMs = _costWeightsSnapshot.CostSwitchAreaMs,
            CostZoomSliderBaseMs = _costWeightsSnapshot.CostZoomSliderBaseMs,
            CostZoomWheelBaseMs = _costWeightsSnapshot.CostZoomWheelBaseMs,
            CostDragFixedMs = _costWeightsSnapshot.CostDragFixedMs,
            CostDragMsPer100Px = _costWeightsSnapshot.CostDragMsPer100Px,
            CostLocalLocateMs = _costWeightsSnapshot.CostLocalLocateMs,
            CostSecondarySelectMs = _costWeightsSnapshot.CostSecondarySelectMs,
        }.Normalize();

        _plugin.Settings.Save(normalized);
    }
}

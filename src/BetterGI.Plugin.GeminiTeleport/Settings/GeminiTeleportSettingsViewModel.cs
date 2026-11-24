using System.ComponentModel;
using System.Globalization;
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
    private double _operationDelayScale;

    [ObservableProperty]
    private double _recognitionDelayScale;

    [ObservableProperty]
    private bool _enableWheelZoom;

    [ObservableProperty]
    private double _wheelZoomMaxDelta;

    [ObservableProperty]
    private bool _allowDragOutsideWindow;

    [ObservableProperty]
    private bool _debugProbeMode;

    public GeminiTeleportSettingsViewModel(IPluginContext plugin)
    {
        _plugin = plugin;
        Apply(plugin.Settings.Load<GeminiTeleportSettings>());
    }

    public string OperationDelayTierLabel => FormatDelayTierLabel(OperationDelayScale, "稳健 / 45帧", "低帧 / 30帧");

    public string RecognitionDelayTierLabel => FormatDelayTierLabel(RecognitionDelayScale, "稳健", "低配 / 低帧");

    private static string FormatDelayTierLabel(double scale, string stableLabel, string slowLabel)
    {
        double value = GeminiTeleportSettings.NormalizeDelayScale(scale);
        string tier = value switch
        {
            <= 0.25d => "极限极速",
            <= 0.85d => "偏快",
            <= 1.05d => "默认均衡",
            <= 1.65d => stableLabel,
            <= 2.25d => slowLabel,
            _ => "超保守兜底",
        };
        return $"{value.ToString("0.0", CultureInfo.InvariantCulture)}× · {tier}";
    }

    [RelayCommand]
    private void ResetToDefaults()
    {
        var defaults = new GeminiTeleportSettings();
        Apply(defaults);
        Save();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(OperationDelayTierLabel) or nameof(RecognitionDelayTierLabel))
        {
            return;
        }

        if (e.PropertyName == nameof(OperationDelayScale))
        {
            OnPropertyChanged(nameof(OperationDelayTierLabel));
        }
        else if (e.PropertyName == nameof(RecognitionDelayScale))
        {
            OnPropertyChanged(nameof(RecognitionDelayTierLabel));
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
            OperationDelayScale = settings.OperationDelayScale;
            RecognitionDelayScale = settings.RecognitionDelayScale;
            EnableWheelZoom = settings.EnableWheelZoom;
            WheelZoomMaxDelta = settings.WheelZoomMaxDelta;
            AllowDragOutsideWindow = settings.AllowDragOutsideWindow;
            DebugProbeMode = settings.DebugProbeMode;
        }
        finally
        {
            _loading = false;
        }
    }

    private void Save()
    {
        var normalized = new GeminiTeleportSettings
        {
            MaxZoomLevel = MaxZoomLevel,
            MinZoomLevel = MinZoomLevel,
            OperationDelayScale = OperationDelayScale,
            RecognitionDelayScale = RecognitionDelayScale,
            DelaySettingsVersion = GeminiTeleportSettings.CurrentDelaySettingsVersion,
            EnableWheelZoom = EnableWheelZoom,
            WheelZoomMaxDelta = WheelZoomMaxDelta,
            AllowDragOutsideWindow = AllowDragOutsideWindow,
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

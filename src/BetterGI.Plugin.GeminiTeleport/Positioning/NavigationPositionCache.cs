using BetterGenshinImpact.Helpers.Extensions;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using OpenCvSharp;
using System;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 坐标先验缓存（全局静态，跨每次 ITpTask 实例保留）：
/// 1. 订阅宿主 <c>NavigationInstance</c> 广播的 <c>SendCurrentPosition</c>（仅作 L1 小地图局部匹配加速及 L2 大地图先验）；
/// 2. 独立维护上一次传送成功的目标地图名及落地坐标（绝不作 L0 实时位置直接信任，仅用于跨图判定与 L2 宽半径兜底）。
/// </summary>
internal static class NavigationPositionCache
{
    private static readonly object NavLock = new();
    private static readonly object LandingLock = new();
    private static readonly object MessengerRecipient = new();

    private static Point2f _navImagePos;
    private static DateTime _navTimestampUtc = DateTime.MinValue;

    private static Point2f? _lastLandingGenshin;
    private static string? _lastLandingMapName;
    private static DateTime _lastLandingTimestampUtc = DateTime.MinValue;
    private static string? _lastSuccessfulTeleportMapName;

    static NavigationPositionCache()
    {
        WeakReferenceMessenger.Default.Register<PropertyChangedMessage<object>>(MessengerRecipient, static (_, msg) =>
        {
            if (msg.PropertyName == "SendCurrentPosition"
                && msg.NewValue is Point2f p
                && !p.IsEmpty()
                && float.IsFinite(p.X)
                && float.IsFinite(p.Y)
                && p.X > 0
                && p.Y > 0)
            {
                lock (NavLock)
                {
                    _navImagePos = p;
                    _navTimestampUtc = DateTime.UtcNow;
                }
            }
        });
    }

    /// <summary>
    /// 读取新鲜的导航小地图图像坐标先验（来自 <c>NavigationInstance</c> 广播）。
    /// </summary>
    public static bool TryGetNavImagePrior(double maxAgeMs, out Point2f imagePos, out double ageMs)
    {
        lock (NavLock)
        {
            if (_navTimestampUtc != DateTime.MinValue && _navImagePos.X > 0 && _navImagePos.Y > 0)
            {
                ageMs = (DateTime.UtcNow - _navTimestampUtc).TotalMilliseconds;
                if (ageMs >= 0 && ageMs <= maxAgeMs)
                {
                    imagePos = _navImagePos;
                    return true;
                }
            }
        }

        imagePos = default;
        ageMs = double.PositiveInfinity;
        return false;
    }

    /// <summary>
    /// 记录本次传送成功落地后的坐标与地图名（取 tp.json 的 TranX/TranY）。
    /// 注意：仅用于 L2 大地图弱先验与同图跳过切区，绝不直接替代当前实时坐标。
    /// </summary>
    public static void RecordTeleportSuccess(string mapName, Point2f landedGenshin)
    {
        lock (LandingLock)
        {
            _lastSuccessfulTeleportMapName = mapName;
            _lastLandingMapName = mapName;
            _lastLandingGenshin = landedGenshin;
            _lastLandingTimestampUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// 仅当上次成功传送在同一张地图时，返回落地坐标作为 L2 宽半径兜底先验。
    /// </summary>
    public static bool TryGetLastLandingGenshinPrior(string mapName, out Point2f genshinPos)
    {
        lock (LandingLock)
        {
            if (_lastLandingGenshin is Point2f pos
                && string.Equals(_lastLandingMapName, mapName, StringComparison.Ordinal)
                && float.IsFinite(pos.X)
                && float.IsFinite(pos.Y))
            {
                genshinPos = pos;
                return true;
            }
        }

        genshinPos = default;
        return false;
    }

    public static string? LastSuccessfulTeleportMapName
    {
        get
        {
            lock (LandingLock)
            {
                return _lastSuccessfulTeleportMapName;
            }
        }
    }

    public static void ResetLastSuccessfulTeleportMap()
    {
        lock (LandingLock)
        {
            _lastSuccessfulTeleportMapName = null;
        }
    }
}

using BetterGenshinImpact.Helpers.Extensions;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using OpenCvSharp;
using System;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 订阅宿主 <c>NavigationInstance</c> 广播的 <c>SendCurrentPosition</c>，供 L1 和 L2 局部定位使用。
/// </summary>
internal static class NavigationPositionCache
{
    private static readonly object NavLock = new();
    private static readonly object MessengerRecipient = new();

    private static Point2f _navImagePos;
    private static DateTime _navTimestampUtc = DateTime.MinValue;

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
}

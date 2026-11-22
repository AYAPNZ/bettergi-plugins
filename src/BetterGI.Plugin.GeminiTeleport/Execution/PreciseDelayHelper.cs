using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 高精度短延时与整体延时倍率辅助器：
/// &lt; 15 ms 绕过 Windows 默认 ~15.6ms 系统计时器精度限制（使用 Stopwatch + SpinWait）；
/// &gt;= 15 ms 使用宿主 <see cref="GameRuntime.Delay"/> 避免空占 CPU。
/// </summary>
internal static class PreciseDelayHelper
{
    public static int ApplyExtraDelay(int baseDelayMs, double extraDelayFactor)
    {
        if (baseDelayMs <= 0)
        {
            return 0;
        }

        return extraDelayFactor <= 1.0
            ? baseDelayMs
            : (int)Math.Round(baseDelayMs * extraDelayFactor);
    }

    public static async Task DelayAsync(GameRuntime runtime, int ms, CancellationToken ct)
    {
        if (ms <= 0)
        {
            return;
        }

        if (ms >= 15)
        {
            await runtime.Delay(ms, ct);
            return;
        }

        var sw = Stopwatch.StartNew();
        var target = TimeSpan.FromMilliseconds(ms);
        while (sw.Elapsed < target)
        {
            ct.ThrowIfCancellationRequested();
            Thread.SpinWait(200);
        }
    }
}

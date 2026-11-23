using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;
using System;
using System.Collections.Concurrent;
using System.Threading;

namespace BetterGI.Plugin.TeabagTeleport;

/// <summary>
/// 捕获区尺寸，附带 1080p 换算比例。
/// 迁移说明：主程序的同名类型是 internal，插件不可见，此处按原实现逐行复刻。
/// </summary>
internal readonly record struct CaptureSize
{
    /// <summary>捕获宽度。</summary>
    public int Width { get; }

    /// <summary>捕获高度。</summary>
    public int Height { get; }

    /// <summary>相对 1920 宽的缩放比例，最大为 1。</summary>
    public double AssetScale => Math.Min(Width / 1920d, 1d);

    /// <summary>以左上角为原点的捕获矩形。</summary>
    public Rect CaptureRect => new(0, 0, Width, Height);

    /// <summary>按宽高构造。</summary>
    public CaptureSize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        Width = width;
        Height = height;
    }

    /// <summary>从截图区域取尺寸。</summary>
    public static CaptureSize From(Region region)
    {
        ArgumentNullException.ThrowIfNull(region);
        return new CaptureSize(region.Width, region.Height);
    }
}

/// <summary>
/// 按键缓存的资产表。
/// 迁移说明：主程序的同名类型是 internal，插件不可见，此处按原实现逐行复刻。
/// </summary>
internal sealed class AssetsCache<TKey, TAssets>
    where TKey : notnull
    where TAssets : class
{
    private readonly ConcurrentDictionary<TKey, Lazy<TAssets>> _cache = new();
    private readonly Func<TKey, TAssets> _factory;

    /// <summary>按工厂构造缓存。</summary>
    public AssetsCache(Func<TKey, TAssets> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
    }

    /// <summary>取缓存，不存在时用工厂创建；创建抛异常时移除缓存项，下次重试。</summary>
    public TAssets Get(TKey key)
    {
        var lazy = _cache.GetOrAdd(
            key,
            cacheKey => new Lazy<TAssets>(
                () => _factory(cacheKey),
                LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return lazy.Value;
        }
        catch
        {
            if (_cache.TryGetValue(key, out var cachedLazy) && ReferenceEquals(cachedLazy, lazy))
            {
                _cache.TryRemove(key, out _);
            }

            throw;
        }
    }
}

/// <summary>
/// 按捕获分辨率缓存的资产表。
/// 迁移说明：主程序的同名类型是 internal，插件不可见，此处按原实现逐行复刻。
/// </summary>
internal sealed class CaptureAssetsCache<TAssets>
    where TAssets : class
{
    private readonly AssetsCache<CaptureSize, TAssets> _cache;

    /// <summary>按工厂构造缓存。</summary>
    public CaptureAssetsCache(Func<CaptureSize, TAssets> factory)
    {
        _cache = new AssetsCache<CaptureSize, TAssets>(factory);
    }

    /// <summary>按截图区域取资产。</summary>
    public TAssets Get(Region region)
    {
        return _cache.Get(CaptureSize.From(region));
    }

    /// <summary>按捕获宽高取资产。</summary>
    public TAssets Get(int captureWidth, int captureHeight)
    {
        return _cache.Get(new CaptureSize(captureWidth, captureHeight));
    }
}

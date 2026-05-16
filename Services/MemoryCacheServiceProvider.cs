using System.Collections.Concurrent;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.Extensions.Caching.Memory;

namespace RedisEFCacheApi.Services;

// Custom IEFCacheServiceProvider backed by IMemoryCache.
// EFCoreSecondLevelCacheInterceptor v5+ requires you to supply your own provider.
public class MemoryCacheServiceProvider : IEFCacheServiceProvider
{
    private readonly IMemoryCache _memoryCache;
    private readonly ILogger<MemoryCacheServiceProvider> _logger;

    // Tracks which cache entry keys belong to each table dependency
    // ConcurrentBag is used for the values because HashSet is not thread-safe
    private static readonly ConcurrentDictionary<string, ConcurrentBag<string>> _dependencyMap = new();

    public MemoryCacheServiceProvider(IMemoryCache memoryCache, ILogger<MemoryCacheServiceProvider> logger)
    {
        _memoryCache = memoryCache;
        _logger = logger;
    }

    public EFCachedData? GetValue(EFCacheKey cacheKey, EFCachePolicy cachePolicy)
    {
        if (_memoryCache.TryGetValue(cacheKey.KeyHash, out EFCachedData? value))
        {
            _logger.LogInformation("[EF L2 HIT] KeyHash:{KeyHash} — served from EF Second-Level Cache (no SQL query)", cacheKey.KeyHash);
            return value;
        }

        return null;
    }

    public void InsertValue(EFCacheKey cacheKey, EFCachedData? value, EFCachePolicy cachePolicy)
    {
        if (value is null) return;

        var entryOptions = new MemoryCacheEntryOptions();

        if (cachePolicy.CacheTimeout.HasValue)
        {
            if (cachePolicy.CacheExpirationMode == CacheExpirationMode.Absolute)
                entryOptions.AbsoluteExpirationRelativeToNow = cachePolicy.CacheTimeout;
            else
                entryOptions.SlidingExpiration = cachePolicy.CacheTimeout;
        }

        _memoryCache.Set(cacheKey.KeyHash, value, entryOptions);

        // Register the entry under each table dependency for targeted invalidation
        foreach (var dependency in cacheKey.CacheDependencies)
        {
            _dependencyMap.AddOrUpdate(
                dependency,
                _ => new ConcurrentBag<string> { cacheKey.KeyHash },
                (_, existing) =>
                {
                    existing.Add(cacheKey.KeyHash);
                    return existing;
                });
        }
    }

    public void InvalidateCacheDependencies(EFCacheKey cacheKey)
    {
        foreach (var dependency in cacheKey.CacheDependencies)
        {
            if (_dependencyMap.TryRemove(dependency, out var affectedKeys))
            {
                foreach (var key in affectedKeys)
                    _memoryCache.Remove(key);
            }
        }
    }

    public void ClearAllCachedEntries()
    {
        var allKeys = _dependencyMap.Values.SelectMany(k => k).ToList();
        foreach (var key in allKeys)
            _memoryCache.Remove(key);

        _dependencyMap.Clear();
    }
}

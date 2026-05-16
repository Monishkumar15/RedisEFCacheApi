using System.Text.Json;
using RedisEFCacheApi.Models;
using RedisEFCacheApi.Models.DTOs;
using RedisEFCacheApi.Repositories;
using StackExchange.Redis;

namespace RedisEFCacheApi.Services;

public class ProductService : IProductService
{
    private readonly IProductRepository _repository;
    private readonly IDatabase _redisDb;
    private readonly ILogger<ProductService> _logger;
    private readonly string _instanceName;
    private readonly int _cacheDurationMinutes;

    public ProductService(
        IProductRepository repository,
        IConnectionMultiplexer redis,
        IConfiguration configuration,
        ILogger<ProductService> logger)
    {
        _repository = repository;
        _redisDb = redis.GetDatabase();
        _logger = logger;
        _instanceName = configuration["Redis:InstanceName"] ?? "RedisEFCacheApi:";
        _cacheDurationMinutes = int.Parse(configuration["Redis:CacheDurationMinutes"] ?? "5");
    }

    public async Task<ProductDto?> GetByIdAsync(int id)
    {
        var cacheKey = $"product:{id}";

        // Step 1 — Check Redis (L1 cache)
        try
        {
            var cached = await _redisDb.StringGetAsync(_instanceName + cacheKey);
            if (cached.HasValue)
            {
                _logger.LogInformation("[REDIS HIT] {CacheKey} — served from Redis", cacheKey);
                return JsonSerializer.Deserialize<ProductDto>(cached!);
            }

            _logger.LogInformation("[REDIS MISS] {CacheKey} — not in Redis, querying via EF", cacheKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[REDIS DOWN] Redis unavailable — falling back to database. Error: {Error}", ex.Message);
        }

        // Step 2 — Call repository (EF L2 cache or SQL Server)
        var product = await _repository.GetByIdAsync(id);
        if (product is null) return null;

        var dto = MapToDto(product);

        // Step 3 — Store in Redis for next request
        await SetInRedisAsync(cacheKey, dto);

        return dto;
    }

    public async Task<List<ProductDto>> GetAllAsync()
    {
        const string cacheKey = "products:all";

        try
        {
            var cached = await _redisDb.StringGetAsync(_instanceName + cacheKey);
            if (cached.HasValue)
            {
                _logger.LogInformation("[REDIS HIT] {CacheKey} — served from Redis", cacheKey);
                return JsonSerializer.Deserialize<List<ProductDto>>(cached!) ?? [];
            }

            _logger.LogInformation("[REDIS MISS] {CacheKey} — not in Redis, querying via EF", cacheKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[REDIS DOWN] Redis unavailable — falling back to database. Error: {Error}", ex.Message);
        }

        var products = await _repository.GetAllAsync();
        var dtos = products.Select(MapToDto).ToList();

        await SetInRedisAsync(cacheKey, dtos);

        return dtos;
    }

    public async Task<ProductDto> CreateAsync(CreateProductDto dto)
    {
        var product = new Product
        {
            Name = dto.Name,
            Description = dto.Description,
            Price = dto.Price,
            Stock = dto.Stock,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var created = await _repository.CreateAsync(product);

        // Invalidate the all-products list cache since a new product was added
        await InvalidateRedisKeyAsync("products:all");

        _logger.LogInformation("[CACHE INVALIDATED] products:all — new product created (Id: {Id})", created.Id);

        return MapToDto(created);
    }

    public async Task<ProductDto?> UpdateAsync(int id, UpdateProductDto dto)
    {
        var updated = new Product
        {
            Name = dto.Name,
            Description = dto.Description,
            Price = dto.Price,
            Stock = dto.Stock
        };

        var result = await _repository.UpdateAsync(id, updated);
        if (result is null) return null;

        // Invalidate both the individual product key and the list key
        await InvalidateRedisKeyAsync($"product:{id}");
        await InvalidateRedisKeyAsync("products:all");

        _logger.LogInformation("[CACHE INVALIDATED] product:{Id} and products:all — product updated", id);

        return MapToDto(result);
    }

    public async Task<bool> DeleteAsync(int id)
    {
        var deleted = await _repository.DeleteAsync(id);
        if (!deleted) return false;

        await InvalidateRedisKeyAsync($"product:{id}");
        await InvalidateRedisKeyAsync("products:all");

        _logger.LogInformation("[CACHE INVALIDATED] product:{Id} and products:all — product deleted", id);

        return true;
    }

    // Stores a value in Redis — silently skips if Redis is down
    private async Task SetInRedisAsync<T>(string cacheKey, T value)
    {
        try
        {
            var json = JsonSerializer.Serialize(value);
            await _redisDb.StringSetAsync(
                _instanceName + cacheKey,
                json,
                TimeSpan.FromMinutes(_cacheDurationMinutes));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[REDIS DOWN] Could not write to Redis for {CacheKey}. Error: {Error}", cacheKey, ex.Message);
        }
    }

    // Removes a key from Redis — silently skips if Redis is down
    private async Task InvalidateRedisKeyAsync(string cacheKey)
    {
        try
        {
            await _redisDb.KeyDeleteAsync(_instanceName + cacheKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[REDIS DOWN] Could not invalidate {CacheKey}. Error: {Error}", cacheKey, ex.Message);
        }
    }

    private static ProductDto MapToDto(Product p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Description = p.Description,
        Price = p.Price,
        Stock = p.Stock
    };
}

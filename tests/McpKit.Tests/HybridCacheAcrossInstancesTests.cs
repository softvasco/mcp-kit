using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace McpKit.Tests;

// why ToolCacheTags keys on a generation (ADR 0018); once HybridCache fixes this, these fail
public class HybridCacheAcrossInstancesTests(RedisContainer redis) : IClassFixture<RedisContainer>
{
    private static readonly TimeSpan LocalExpiry = TimeSpan.FromSeconds(1);

    private readonly string _key = $"balance-{Guid.NewGuid():N}";
    private readonly string _tag = $"account-{Guid.NewGuid():N}";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Remove_by_tag_on_one_instance_leaves_the_other_serving_its_memory_copy()
    {
        await using var first = Instance();
        await using var second = Instance();
        await Read(second, "old");
        await StoredInRedis(second);

        await Cache(first).RemoveByTagAsync(_tag, Token);

        Assert.Equal("old", await Read(second, "new"));
    }

    [Fact]
    public async Task An_instance_that_saw_the_tag_before_keeps_serving_the_invalidated_redis_entry()
    {
        await using var first = Instance();
        await using var second = Instance();
        await Read(second, "old");
        await StoredInRedis(second);

        await Cache(first).RemoveByTagAsync(_tag, Token);
        await Task.Delay(LocalExpiry * 2, Token);
        await using var fresh = Instance();

        Assert.Equal("old", await Read(second, "new"));
        Assert.Equal("new", await Read(fresh, "new"));
    }

    private ServiceProvider Instance()
    {
        var services = new ServiceCollection();
        services.AddStackExchangeRedisCache(options => options.Configuration = redis.ConnectionString);
        services.AddHybridCache(options => options.DefaultEntryOptions = new HybridCacheEntryOptions
        {
            Expiration = TimeSpan.FromMinutes(5),
            LocalCacheExpiration = LocalExpiry,
        });
        return services.BuildServiceProvider();
    }

    private static HybridCache Cache(ServiceProvider instance) => instance.GetRequiredService<HybridCache>();

    private async Task<string> Read(ServiceProvider instance, string valueIfMissing) =>
        await Cache(instance).GetOrCreateAsync(
            _key, _ => ValueTask.FromResult(valueIfMissing), tags: [_tag], cancellationToken: Token);

    // HybridCache hands the value back before its Redis write finishes
    private async Task StoredInRedis(ServiceProvider instance)
    {
        var redisCache = instance.GetRequiredService<IDistributedCache>();
        while (await redisCache.GetAsync(_key, Token) is null)
        {
            await Task.Delay(10, Token);
        }
    }
}

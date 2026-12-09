using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using McpKit.Testing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Testcontainers.Redis;

namespace McpKit.Tests;

public sealed class RedisContainer : IAsyncLifetime
{
    private readonly Testcontainers.Redis.RedisContainer _redis = new RedisBuilder("redis:7.4-alpine").Build();

    public string ConnectionString => _redis.GetConnectionString();

    public async ValueTask InitializeAsync() => await _redis.StartAsync();

    public async ValueTask DisposeAsync() => await _redis.DisposeAsync();
}

// two API instances behind one Redis, as when the API is scaled out
public class RedisToolCacheTests(RedisContainer redis) : IClassFixture<RedisContainer>
{
    private readonly string _account = $"acc-{Guid.NewGuid():N}";
    private int _balanceReads;
    private decimal _balance = 25m;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_read_cached_by_one_instance_is_served_to_the_other_from_redis()
    {
        await using var first = await StartInstance();
        await using var second = await StartInstance();
        await using var firstClient = await Connect(first);
        await using var secondClient = await Connect(second);

        await firstClient.CallToolAsync("get_balance", Account(), cancellationToken: Token);
        await StoredInRedis(first);
        var fromSecond = await secondClient.CallToolAsync("get_balance", Account(), cancellationToken: Token);

        Assert.Equal(25m, Body(fromSecond).GetProperty("balance").GetDecimal());
        Assert.Equal(1, _balanceReads);
    }

    [Fact]
    public async Task A_write_on_one_instance_makes_the_other_read_again()
    {
        await using var first = await StartInstance();
        await using var second = await StartInstance();
        await using var firstClient = await Connect(first);
        await using var secondClient = await Connect(second);
        await secondClient.CallToolAsync("get_balance", Account(), cancellationToken: Token);

        var deposit = await firstClient.CallToolAsync(
            "deposit", new Dictionary<string, object?> { ["id"] = _account, ["amount"] = 10m }, cancellationToken: Token);
        var after = await secondClient.CallToolAsync("get_balance", Account(), cancellationToken: Token);

        Assert.NotEqual(true, deposit.IsError);
        Assert.Equal(35m, Body(after).GetProperty("balance").GetDecimal());
        Assert.Equal(2, _balanceReads);
    }

    private Dictionary<string, object?> Account() => new() { ["id"] = _account };

    // HybridCache hands the value back before its Redis write finishes
    private async Task StoredInRedis(WebApplication app)
    {
        var arguments = new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement(_account) };
        var key = $"mcpkit:get_balance:agent-1:{CallFingerprint.Arguments(arguments)}:0";
        var redisCache = app.Services.GetRequiredService<IDistributedCache>();
        while (await redisCache.GetAsync(key, Token) is null)
        {
            await Task.Delay(10, Token);
        }
    }

    private static JsonElement Body(CallToolResult result) =>
        JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text).RootElement;

    private async Task<WebApplication> StartInstance()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddStackExchangeRedisCache(options => options.Configuration = redis.ConnectionString);
        builder.Services.AddAuthentication(Agent.Name).AddScheme<AuthenticationSchemeOptions, Agent>(Agent.Name, null);
        builder.Services.AddMcpKit(options => options.AllowWriteTools = true);

        var app = builder.Build();
        app.UseAuthentication();
        app.MapGet("/accounts/{id}/balance", (string id) =>
            {
                Interlocked.Increment(ref _balanceReads);
                return Results.Ok(new { id, balance = _balance });
            })
            .WithName("GetBalance")
            .AsMcpTool()
            .WithMcpCache(TimeSpan.FromMinutes(5), "account:{id}");
        app.MapPost("/accounts/{id}/deposits", (string id, DepositRequest deposit) =>
            {
                _balance += deposit.Amount;
                return Results.NoContent();
            })
            .WithName("Deposit")
            .AsMcpWriteTool()
            .InvalidatesMcpCache("account:{id}");
        app.MapMcpKit();

        await app.StartAsync(Token);
        return app;
    }

    private static async Task<McpClient> Connect(WebApplication app) =>
        await McpTestClient.ConnectAsync(app.GetTestClient(), cancellationToken: Token);

    private sealed record DepositRequest(decimal Amount);

    // every call comes from the same agent, so both instances build the same cache key
    private sealed class Agent(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "Agent";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "agent-1")], Name)), Name)));
    }
}

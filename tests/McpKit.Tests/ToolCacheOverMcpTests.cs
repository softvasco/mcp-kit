using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using McpKit.Testing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace McpKit.Tests;

public class ToolCacheOverMcpTests
{
    private int _balanceReads;
    private int _statementReads;
    private decimal _balance = 25m;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Account(string id) => new() { ["id"] = id };

    [Fact]
    public async Task Repeated_identical_reads_run_the_endpoint_once()
    {
        await using var app = await StartHost();
        await using var client = await Connect(app, "ana");

        for (var i = 0; i < 3; i++)
        {
            var result = await client.CallToolAsync("get_balance", Account("acc-1"), cancellationToken: Token);
            Assert.Equal(25m, Body(result).GetProperty("balance").GetDecimal());
        }

        Assert.Equal(1, _balanceReads);
    }

    [Fact]
    public async Task Different_arguments_are_cached_separately()
    {
        await using var app = await StartHost();
        await using var client = await Connect(app, "ana");

        await client.CallToolAsync("get_balance", Account("acc-1"), cancellationToken: Token);
        var other = await client.CallToolAsync("get_balance", Account("acc-2"), cancellationToken: Token);

        Assert.Equal("acc-2", Body(other).GetProperty("id").GetString());
        Assert.Equal(2, _balanceReads);
    }

    [Fact]
    public async Task Two_callers_never_share_an_entry()
    {
        await using var app = await StartHost();
        await using var ana = await Connect(app, "ana");
        await using var rui = await Connect(app, "rui");

        await ana.CallToolAsync("get_balance", Account("acc-1"), cancellationToken: Token);
        await rui.CallToolAsync("get_balance", Account("acc-1"), cancellationToken: Token);

        Assert.Equal(2, _balanceReads);
    }

    [Fact]
    public async Task A_failed_read_is_not_cached_so_the_next_call_tries_again()
    {
        await using var app = await StartHost();
        await using var client = await Connect(app, "ana");

        var missing = await client.CallToolAsync("get_statement", Account("acc-9"), cancellationToken: Token);
        var found = await client.CallToolAsync("get_statement", Account("acc-9"), cancellationToken: Token);

        Assert.True(missing.IsError);
        Assert.NotEqual(true, found.IsError);
        Assert.Equal(2, _statementReads);
    }

    [Fact]
    public async Task A_successful_write_drops_the_cached_reads_tagged_with_its_account_only()
    {
        await using var app = await StartHost();
        await using var client = await Connect(app, "ana");
        await client.CallToolAsync("get_balance", Account("acc-1"), cancellationToken: Token);
        await client.CallToolAsync("get_balance", Account("acc-2"), cancellationToken: Token);

        var deposit = await client.CallToolAsync("deposit", new Dictionary<string, object?> { ["id"] = "acc-1", ["amount"] = 10m }, cancellationToken: Token);
        Assert.NotEqual(true, deposit.IsError);
        var changed = await client.CallToolAsync("get_balance", Account("acc-1"), cancellationToken: Token);
        await client.CallToolAsync("get_balance", Account("acc-2"), cancellationToken: Token);

        Assert.Equal(35m, Body(changed).GetProperty("balance").GetDecimal());
        Assert.Equal(3, _balanceReads);
    }

    private static JsonElement Body(CallToolResult result) =>
        JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text).RootElement;

    private async Task<WebApplication> StartHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(UserHeader.Name).AddScheme<AuthenticationSchemeOptions, UserHeader>(UserHeader.Name, null);
        builder.Services.AddMcpKit(options => options.AllowWriteTools = true);

        var app = builder.Build();
        app.UseAuthentication();
        app.MapGet("/accounts/{id}/balance", (string id) =>
            {
                Interlocked.Increment(ref _balanceReads);
                return Results.Ok(new { id, balance = id == "acc-1" ? _balance : 0m });
            })
            .WithName("GetBalance")
            .AsMcpTool()
            .WithMcpCache(TimeSpan.FromMinutes(5), "account:{id}");
        app.MapGet("/accounts/{id}/statement", (string id) =>
                Interlocked.Increment(ref _statementReads) == 1 ? Results.NotFound() : Results.Ok(new { id, lines = Array.Empty<string>() }))
            .WithName("GetStatement")
            .AsMcpTool()
            .WithMcpCache(TimeSpan.FromMinutes(5));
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

    private static async Task<McpClient> Connect(WebApplication app, string user)
    {
        var http = app.GetTestClient();
        http.DefaultRequestHeaders.Add(UserHeader.Header, user);
        return await McpTestClient.ConnectAsync(http, cancellationToken: Token);
    }

    // stands in for a bearer token: the caller's id comes straight from a header
    private sealed class UserHeader(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "User";
        public const string Header = "X-Test-User";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers[Header].ToString() is not { Length: > 0 } user)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user)], Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Name)));
        }
    }

    private sealed record DepositRequest(decimal Amount);
}

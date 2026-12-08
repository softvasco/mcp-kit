using System.Collections.Concurrent;
using System.Text.Json;
using McpKit.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace McpKit.Tests;

public class ToolTimeoutOverMcpTests
{
    private static readonly Dictionary<string, object?> Account = new() { ["id"] = "acc-4471" };

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 8, 20, 0, 0, TimeSpan.Zero));
    private readonly ListAudit _audit = new();
    private readonly TaskCompletionSource _statementStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _reportStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _reportReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _statementCancelled;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_read_over_its_budget_is_cancelled_and_the_model_is_told_how_long_it_had()
    {
        await using var app = await StartHost(hostTimeout: null, statementTimeout: TimeSpan.FromSeconds(2));
        await using var client = await Connect(app);

        var call = client.CallToolAsync("get_statement", Account, cancellationToken: Token).AsTask();
        await _statementStarted.Task.WaitAsync(Token);
        _clock.Advance(TimeSpan.FromSeconds(2));
        var result = await call;

        Assert.True(result.IsError);
        var body = Body(result);
        Assert.Equal("tool.timed_out", body.GetProperty("code").GetString());
        Assert.Equal(2000, body.GetProperty("budget_ms").GetInt32());
        Assert.True(_statementCancelled);
    }

    [Fact]
    public async Task An_endpoint_that_ignores_cancellation_still_gets_an_answer_back_on_time()
    {
        await using var app = await StartHost(new ToolTimeout(TimeSpan.FromSeconds(1)));
        await using var client = await Connect(app);

        var call = client.CallToolAsync("get_report", Account, cancellationToken: Token).AsTask();
        await _reportStarted.Task.WaitAsync(Token);
        _clock.Advance(TimeSpan.FromSeconds(1));
        var result = await call;
        _reportReleased.SetResult();

        Assert.Equal("tool.timed_out", Body(result).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_read_inside_its_budget_answers_as_usual()
    {
        await using var app = await StartHost(new ToolTimeout(TimeSpan.FromSeconds(1)));
        await using var client = await Connect(app);

        var result = await client.CallToolAsync("get_balance", Account, cancellationToken: Token);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal(25m, Body(result).GetProperty("balance").GetDecimal());
    }

    [Fact]
    public async Task An_endpoint_budget_replaces_the_hosts()
    {
        await using var app = await StartHost(new ToolTimeout(TimeSpan.FromMinutes(1)), statementTimeout: TimeSpan.FromSeconds(2));
        await using var client = await Connect(app);

        var call = client.CallToolAsync("get_statement", Account, cancellationToken: Token).AsTask();
        await _statementStarted.Task.WaitAsync(Token);
        _clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal("tool.timed_out", Body(await call).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_timed_out_call_is_audited_as_timed_out_with_no_status()
    {
        await using var app = await StartHost(new ToolTimeout(TimeSpan.FromSeconds(1)));
        await using var client = await Connect(app);

        var call = client.CallToolAsync("get_statement", Account, cancellationToken: Token).AsTask();
        await _statementStarted.Task.WaitAsync(Token);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await call;

        var record = Assert.Single(_audit.Calls);
        Assert.Equal(ToolCallOutcome.TimedOut, record.Outcome);
        Assert.Null(record.StatusCode);
    }

    private static JsonElement Body(CallToolResult result) =>
        JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text).RootElement;

    private async Task<WebApplication> StartHost(ToolTimeout? hostTimeout, TimeSpan? statementTimeout = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddSingleton<IToolCallAudit>(_audit);
        builder.Services.AddMcpKit(options => options.ToolTimeout = hostTimeout);

        var app = builder.Build();
        app.MapGet("/accounts/{id}/balance", (string id) => Results.Ok(new { id, balance = 25m }))
            .WithName("GetBalance")
            .AsMcpTool();
        var statement = app.MapGet("/accounts/{id}/statement", async (string id, CancellationToken cancellationToken) =>
            {
                _statementStarted.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    _statementCancelled = true;
                    throw;
                }

                return Results.Ok(new { id });
            })
            .WithName("GetStatement")
            .AsMcpTool();
        if (statementTimeout is { } budget)
        {
            statement.WithMcpTimeout(budget);
        }

        app.MapGet("/accounts/{id}/report", async (string id) =>
            {
                _reportStarted.SetResult();
                await _reportReleased.Task;
                return Results.Ok(new { id });
            })
            .WithName("GetReport")
            .AsMcpTool();

        app.MapMcpKit();

        await app.StartAsync(Token);
        return app;
    }

    private static async Task<McpClient> Connect(WebApplication app) =>
        await McpTestClient.ConnectAsync(app.GetTestClient(), cancellationToken: Token);

    private sealed class ListAudit : IToolCallAudit
    {
        public ConcurrentQueue<ToolCallRecord> Calls { get; } = new();

        public ValueTask RecordAsync(ToolCallRecord toolCall, CancellationToken cancellationToken)
        {
            Calls.Enqueue(toolCall);
            return ValueTask.CompletedTask;
        }
    }
}

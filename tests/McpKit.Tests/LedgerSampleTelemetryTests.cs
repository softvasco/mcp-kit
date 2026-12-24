using System.Collections.Concurrent;
using System.Diagnostics;
using McpKit.LedgerSample;
using McpKit.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace McpKit.Tests;

public sealed class LedgerSampleTelemetryTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    // every test in the process shares the SDK's source, so the spans of this one are found by their trace
    private readonly Activity _trace = new Activity("test") { ActivityTraceFlags = ActivityTraceFlags.Recorded };
    private readonly ConcurrentQueue<Activity> _spans = new();
    private readonly List<MetricSnapshot> _metrics = [];
    private readonly WebApplicationFactory<AccountReadModel> _root = new();
    private readonly WebApplicationFactory<AccountReadModel> _host;

    public LedgerSampleTelemetryTests() =>
        _host = _root.WithWebHostBuilder(web => web.ConfigureServices(services =>
        {
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(new Recorder(_spans)));
            services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddInMemoryExporter(_metrics));
        }));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_refused_call_is_one_span_with_the_tool_its_outcome_and_the_endpoint_status()
    {
        await CallWithAnUnknownAccount();

        var span = await ToolSpan();

        Assert.NotNull(span);
        Assert.Equal("tools/call get_account", span.DisplayName);
        Assert.Equal("failed", span.GetTagItem("mcpkit.tool.outcome"));
        Assert.Equal(404, span.GetTagItem("http.response.status_code"));
    }

    [Fact]
    public async Task The_endpoint_response_stays_out_of_the_failed_span()
    {
        await CallWithAnUnknownAccount();

        var span = await ToolSpan();

        Assert.NotNull(span);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Null(span.StatusDescription);
    }

    [Fact]
    public async Task The_call_count_is_exported_next_to_the_sdk_timings()
    {
        await CallWithAnUnknownAccount();
        await ToolSpan();

        _host.Services.GetRequiredService<MeterProvider>().ForceFlush();

        var names = _metrics.Select(metric => metric.Name).ToHashSet();
        Assert.Contains("mcpkit.tool.calls", names);
        Assert.Contains("mcp.server.operation.duration", names);
    }

    public ValueTask DisposeAsync()
    {
        _trace.Dispose();
        return _root.DisposeAsync();
    }

    private async Task CallWithAnUnknownAccount()
    {
        _trace.Start();
        await using var client = await McpTestClient.ConnectAsync(_host.CreateClient(), cancellationToken: Token);
        var arguments = new Dictionary<string, object?> { ["id"] = Guid.CreateVersion7().ToString() };
        await client.CallToolAsync("get_account", arguments, cancellationToken: Token);
    }

    // the server ends its span after writing the response, so the client can get there first
    private async Task<Activity?> ToolSpan()
    {
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < Patience)
        {
            // the client's side of the call has the same name, but not the server kind
            if (_spans.FirstOrDefault(s => s.TraceId == _trace.TraceId
                    && s.Kind == ActivityKind.Server
                    && Equals(s.GetTagItem("mcp.method.name"), "tools/call")) is { } span)
            {
                return span;
            }

            await Task.Delay(50, Token);
        }

        return null;
    }

    private sealed class Recorder(ConcurrentQueue<Activity> spans) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data) => spans.Enqueue(data);
    }
}

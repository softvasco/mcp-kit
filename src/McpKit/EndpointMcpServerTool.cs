using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpKit;

/// <summary>An MCP tool backed by an endpoint; a call runs the endpoint.</summary>
internal sealed class EndpointMcpServerTool(EndpointTool tool) : McpServerTool
{
    public override Tool ProtocolTool { get; } = new()
    {
        Name = tool.Name,
        Description = tool.Description,
        InputSchema = ToolInputSchema.For(tool.Endpoint),
        Annotations = ToolResults.Annotate(tool.ChangesState, tool.HttpMethod),
    };

    public override IReadOnlyList<object> Metadata => [.. tool.Endpoint.Metadata];

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var services = request.Services ?? throw new InvalidOperationException("The MCP request has no service provider.");
        var arguments = request.Params?.Arguments ?? new Dictionary<string, JsonElement>();
        var user = request.User ?? new ClaimsPrincipal(new ClaimsIdentity());
        var call = arguments.Where(a => a.Key != McpToolConfirmationMetadata.Argument).ToDictionary();

        return await AuditedToolCall.RunAsync(
            tool.Name, services, user, call, () => RunAsync(arguments, call, services, user, cancellationToken), cancellationToken);
    }

    private async Task<(CallToolResult Result, ToolCallOutcome Outcome, int? Status)> RunAsync(
        IDictionary<string, JsonElement> arguments,
        Dictionary<string, JsonElement> call,
        IServiceProvider services,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var limit = tool.Endpoint.Metadata.GetMetadata<ToolRateLimit>() ?? services.GetRequiredService<McpKitOptions>().RateLimit;
        if (limit is not null
            && services.GetRequiredService<ToolRateLimiter>().Acquire(CallFingerprint.Caller(user), tool.Name, limit) is { } retryAfter)
        {
            return (ToolResults.RateLimited(retryAfter), ToolCallOutcome.RateLimited, null);
        }

        // checked before a confirmation token is issued, so nobody is asked to approve a call that can't run
        if (ToolArguments.Problems(ProtocolTool.InputSchema, call) is { Count: > 0 } problems)
        {
            return (ToolResults.InvalidArguments(problems), ToolCallOutcome.Failed, null);
        }

        if (tool.Endpoint.Metadata.GetMetadata<McpToolConfirmationMetadata>() is { } confirmation)
        {
            var confirmations = services.GetRequiredService<ToolConfirmations>();
            if (!arguments.TryGetValue(McpToolConfirmationMetadata.Argument, out var token)
                || token.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(token.GetString()))
            {
                var pending = Pending(confirmations.Issue(tool.Name, user, call, confirmation.Lifetime), call);
                return (pending, ToolCallOutcome.ConfirmationRequested, null);
            }

            switch (confirmations.Check(token.GetString()!, tool.Name, user, call))
            {
                case ConfirmationCheck.Expired:
                    return (ToolResults.Refused("tool.confirmation_expired", "The confirmation token has expired. Call again without it for a new one."),
                        ToolCallOutcome.ConfirmationRefused, null);
                case ConfirmationCheck.Invalid:
                    return (ToolResults.Refused("tool.confirmation_invalid", "The confirmation token is not for this call. Call again without it for a new one."),
                        ToolCallOutcome.ConfirmationRefused, null);
            }

            arguments = call;
        }

        var callArguments = arguments.AsReadOnly();
        if (tool.Endpoint.Metadata.GetMetadata<ToolCache>() is { } cache)
        {
            return await CachedAsync(cache, callArguments, services, user, cancellationToken);
        }

        var executed = await ExecuteAsync(callArguments, services, user, cancellationToken);
        if (executed.Outcome == ToolCallOutcome.Succeeded
            && tool.Endpoint.Metadata.GetMetadata<ToolCacheInvalidation>() is { } invalidation)
        {
            await services.GetRequiredService<ToolCacheTags>()
                .InvalidateAsync(ToolCache.Render(invalidation.Tags, callArguments), cancellationToken);
        }

        return (executed.Result, executed.Outcome, executed.Status);
    }

    private async Task<Executed> ExecuteAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        IServiceProvider services,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var budget = Budget(services);
        if (await InvokeWithinAsync(budget, arguments, services, user, cancellationToken) is not { } response)
        {
            return new(ToolResults.TimedOut(budget!.Value), ToolCallOutcome.TimedOut, null, null);
        }

        var redaction = services.GetRequiredService<McpKitOptions>().Redaction
            .CombinedWith(tool.Endpoint.Metadata.GetMetadata<ToolRedaction>());
        var output = ToolOutput.Format(response, redaction);

        return new(
            ToolResults.Output(output, isError: !response.IsSuccess),
            response.IsSuccess ? ToolCallOutcome.Succeeded : ToolCallOutcome.Failed,
            response.StatusCode,
            output);
    }

    // only successes are stored; anything else goes back to the model and the next call tries again
    private async Task<(CallToolResult Result, ToolCallOutcome Outcome, int? Status)> CachedAsync(
        ToolCache cache,
        IReadOnlyDictionary<string, JsonElement> arguments,
        IServiceProvider services,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var tags = ToolCache.Render(cache.Tags, arguments);
        var generation = await services.GetRequiredService<ToolCacheTags>().GenerationAsync(tags, cancellationToken);
        var key = $"mcpkit:{tool.Name}:{CallFingerprint.Caller(user)}:{CallFingerprint.Arguments(arguments)}{generation}";
        var ran = false;
        try
        {
            var cached = await services.GetRequiredService<HybridCache>().GetOrCreateAsync(
                key,
                async token =>
                {
                    ran = true;
                    var executed = await ExecuteAsync(arguments, services, user, token);
                    return executed.Outcome == ToolCallOutcome.Succeeded
                        ? new CachedToolOutput(executed.Output!, executed.Status)
                        : throw new NotCached(executed);
                },
                new HybridCacheEntryOptions { Expiration = cache.Expiry, LocalCacheExpiration = cache.Expiry },
                tags,
                cancellationToken);

            Activity.Current?.SetTag(CacheTag, ran ? "miss" : "hit");
            return (ToolResults.Output(cached.Text, isError: false), ToolCallOutcome.Succeeded, cached.StatusCode);
        }
        catch (NotCached notCached)
        {
            Activity.Current?.SetTag(CacheTag, "miss");
            return (notCached.Executed.Result, notCached.Executed.Outcome, notCached.Executed.Status);
        }
    }

    private const string CacheTag = "mcpkit.tool.cache";

    private sealed record Executed(CallToolResult Result, ToolCallOutcome Outcome, int? Status, string? Output);

    private sealed class NotCached(Executed executed) : Exception
    {
        public Executed Executed { get; } = executed;
    }

    private TimeSpan? Budget(IServiceProvider services) => tool.ChangesState
        ? null
        : (tool.Endpoint.Metadata.GetMetadata<ToolTimeout>() ?? services.GetRequiredService<McpKitOptions>().ToolTimeout)?.Budget;

    // null when the budget ran out; WaitAsync gives the answer back even if the endpoint ignores its token
    private async Task<EndpointToolResponse?> InvokeWithinAsync(
        TimeSpan? budget,
        IReadOnlyDictionary<string, JsonElement> arguments,
        IServiceProvider services,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        if (budget is not { } limit)
        {
            return await EndpointToolInvoker.InvokeAsync(tool, arguments, services, user, cancellationToken);
        }

        using var timeout = new CancellationTokenSource(limit, services.GetRequiredService<TimeProvider>());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await EndpointToolInvoker.InvokeAsync(tool, arguments, services, user, linked.Token).WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    // not an error: the call did what it should, which is nothing until someone says yes
    private CallToolResult Pending((string Token, DateTimeOffset ExpiresAt) issued, Dictionary<string, JsonElement> call) =>
        ToolResults.Text(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["status"] = "confirmation_required",
            ["message"] = "Nothing has run. Show the user this call and, if they agree, call again with the same arguments and confirmation_token.",
            ["tool"] = tool.Name,
            ["arguments"] = call,
            [McpToolConfirmationMetadata.Argument] = issued.Token,
            ["expires_at"] = issued.ExpiresAt,
        }), isError: false);
}

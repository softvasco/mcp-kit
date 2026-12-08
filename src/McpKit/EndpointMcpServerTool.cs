using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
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

        var budget = Budget(services);
        if (await InvokeWithinAsync(budget, arguments.AsReadOnly(), services, user, cancellationToken) is not { } response)
        {
            return (ToolResults.TimedOut(budget!.Value), ToolCallOutcome.TimedOut, null);
        }

        var redaction = services.GetRequiredService<McpKitOptions>().Redaction
            .CombinedWith(tool.Endpoint.Metadata.GetMetadata<ToolRedaction>());

        return (
            ToolResults.Output(ToolOutput.Format(response, redaction), isError: !response.IsSuccess),
            response.IsSuccess ? ToolCallOutcome.Succeeded : ToolCallOutcome.Failed,
            response.StatusCode);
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

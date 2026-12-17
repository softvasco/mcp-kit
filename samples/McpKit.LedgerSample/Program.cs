namespace McpKit.LedgerSample;

// a named entry point, so tests can reference this sample next to the other one
public static class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddProblemDetails();
        builder.Services.AddHealthChecks();
        builder.Services.AddSingleton<AccountReadModel>();
        // subscriptions need stateful sessions, so the load test can measure what they cost
        builder.Services.AddMcpKit(options => options.Stateless = builder.Configuration.GetValue("Mcp:Stateless", true));

        // off unless asked for, so the load test can compare the same tool with and without a cache
        var cacheSeconds = builder.Configuration.GetValue("Cache:Seconds", 0);
        if (builder.Configuration.GetConnectionString("Redis") is { Length: > 0 } redis)
        {
            builder.Services.AddStackExchangeRedisCache(options => options.Configuration = redis);
        }

        var app = builder.Build();

        app.MapHealthChecks("/health");

        var accounts = app.MapGroup("/accounts");

        var getAccount = accounts.MapGet("/{id:guid}", (Guid id, AccountReadModel model) =>
                model.Find(id) is { } account ? Results.Ok(account) : AccountNotFound(id))
            .WithName("GetAccount")
            .WithSummary("Balance, currency and status of one account")
            .AsMcpTool();
        if (cacheSeconds > 0)
        {
            getAccount.WithMcpCache(TimeSpan.FromSeconds(cacheSeconds), "account:{id}");
        }

        accounts.MapGet("/{id:guid}/statement", (Guid id, AccountReadModel model, int take = 20) =>
            {
                if (take is < 1 or > 100)
                {
                    return Results.Problem(
                        statusCode: StatusCodes.Status400BadRequest,
                        title: "take must be between 1 and 100",
                        extensions: new Dictionary<string, object?> { ["code"] = "statement.take_out_of_range" });
                }

                return model.Statement(id, take) is { } lines ? Results.Ok(lines) : AccountNotFound(id);
            })
            .WithName("GetStatement")
            .WithSummary("The latest statement lines of one account, newest first")
            .AsMcpTool();

        app.MapMcpKit();
        app.Run();
    }

    private static IResult AccountNotFound(Guid id) => Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: $"No account {id}",
        extensions: new Dictionary<string, object?> { ["code"] = "account.not_found" });
}

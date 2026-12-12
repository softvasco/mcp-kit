namespace McpKit.SupportDeskSample;

public static class Program
{
    private const int MaxTake = 50;

    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddProblemDetails();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<SupportDesk>();

        // the model needs to know who wrote in, not how to reach them
        builder.Services.AddMcpKit(options => options.Redaction.Mask("email"));

        var app = builder.Build();
        var tickets = app.MapGroup("/tickets");

        tickets.MapGet("/", async (SupportDesk desk, CancellationToken ct, string? status = null, int take = 20) =>
            {
                if (take is < 1 or > MaxTake)
                {
                    return Problem(StatusCodes.Status400BadRequest, $"take must be between 1 and {MaxTake}", "tickets.take_out_of_range");
                }

                if (status is not (null or "open" or "waiting" or "closed"))
                {
                    return Problem(StatusCodes.Status400BadRequest, "status must be open, waiting or closed", "tickets.unknown_status");
                }

                return Results.Ok(await desk.SearchAsync(status, take, ct));
            })
            .WithName("SearchTickets")
            .WithSummary("Tickets newest first, optionally only those with one status (open, waiting or closed)")
            .AsMcpTool();

        tickets.MapGet("/{id}", async (int id, SupportDesk desk, CancellationToken ct) =>
                await desk.FindAsync(id, ct) is { } ticket ? Results.Ok(ticket) : TicketNotFound(id))
            .WithName("GetTicket")
            .WithSummary("One ticket with the customer's message and every reply so far")
            .AsMcpTool()
            .AsMcpResource();

        app.MapMcpKit();
        app.Run();
    }

    private static IResult TicketNotFound(int id) =>
        Problem(StatusCodes.Status404NotFound, $"No ticket {id}", "ticket.not_found");

    private static IResult Problem(int status, string title, string code) => Results.Problem(
        statusCode: status,
        title: title,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}

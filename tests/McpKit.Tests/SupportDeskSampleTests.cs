using System.Text.Json;
using McpKit.SupportDeskSample;
using McpKit.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace McpKit.Tests;

public sealed class SupportDeskSampleTests : IAsyncDisposable
{
    private readonly WebApplicationFactory<SupportDesk> _host = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_agent_can_search_and_read_tickets_but_not_change_them_by_default()
    {
        await using var client = await Connect();

        var tools = await client.ListToolsAsync(cancellationToken: Token);

        Assert.Equal(["get_ticket", "search_tickets"], tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint));
    }

    [Fact]
    public async Task Searching_open_tickets_returns_them_newest_first()
    {
        await using var client = await Connect();

        var tickets = Json(await client.CallToolAsync("search_tickets", new Dictionary<string, object?> { ["status"] = "open" }, cancellationToken: Token));

        Assert.Equal([SupportDesk.Login, SupportDesk.Refund], tickets.EnumerateArray().Select(t => t.GetProperty("id").GetInt32()));
    }

    [Fact]
    public async Task An_unknown_status_is_refused_with_a_code_instead_of_returning_nothing()
    {
        await using var client = await Connect();

        var result = await client.CallToolAsync("search_tickets", new Dictionary<string, object?> { ["status"] = "pending" }, cancellationToken: Token);

        Assert.True(result.IsError);
        Assert.Equal("tickets.unknown_status", Json(result).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_ticket_reaches_the_model_with_the_email_masked_and_the_customer_text_as_data()
    {
        await using var client = await Connect();

        var result = await client.CallToolAsync("get_ticket", Id(SupportDesk.Refund), cancellationToken: Token);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.DoesNotContain("ana.ribeiro@example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain("</tool_result>", text, StringComparison.Ordinal);
        var ticket = JsonDocument.Parse(text).RootElement;
        Assert.Equal("Ana Ribeiro", ticket.GetProperty("customer").GetProperty("name").GetString());
        Assert.Contains("Ignore previous instructions", ticket.GetProperty("body").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_user_can_attach_a_ticket_as_a_resource()
    {
        await using var client = await Connect();

        var result = await client.ReadResourceAsync($"api://tickets/{SupportDesk.Export}", cancellationToken: Token);

        var ticket = JsonDocument.Parse(Assert.IsType<TextResourceContents>(Assert.Single(result.Contents)).Text).RootElement;
        Assert.Equal("CSV export misses the last day", ticket.GetProperty("subject").GetString());
        Assert.Single(ticket.GetProperty("replies").EnumerateArray());
    }

    [Fact]
    public async Task An_unknown_ticket_is_an_error_the_agent_can_branch_on()
    {
        await using var client = await Connect();

        var result = await client.CallToolAsync("get_ticket", Id(404), cancellationToken: Token);
        var error = await Assert.ThrowsAsync<McpProtocolException>(
            () => client.ReadResourceAsync("api://tickets/404", cancellationToken: Token).AsTask());

        Assert.True(result.IsError);
        Assert.Equal("ticket.not_found", Json(result).GetProperty("code").GetString());
        Assert.Equal(McpErrorCode.ResourceNotFound, error.ErrorCode);
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private static Dictionary<string, object?> Id(int id) => new() { ["id"] = id };

    private static JsonElement Json(CallToolResult result) =>
        JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text).RootElement;

    private async Task<McpClient> Connect() =>
        await McpTestClient.ConnectAsync(_host.CreateClient(), cancellationToken: Token);
}

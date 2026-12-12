using System.Globalization;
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
    public async Task Searching_and_reading_are_read_only_and_replying_is_the_one_write()
    {
        await using var client = await Connect();

        var tools = await client.ListToolsAsync(cancellationToken: Token);

        Assert.Equal(["get_ticket", "reply_to_ticket", "search_tickets"], tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["get_ticket", "search_tickets"],
            tools.Where(t => t.ProtocolTool.Annotations?.ReadOnlyHint == true).Select(t => t.Name).Order(StringComparer.Ordinal));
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

    [Fact]
    public async Task A_reply_is_only_sent_when_the_agent_calls_again_with_the_confirmation_token()
    {
        await using var client = await Connect();
        var arguments = Reply(SupportDesk.Login, "Could you send me the email you used before the change?");

        var preview = Json(await client.CallToolAsync("reply_to_ticket", arguments, cancellationToken: Token));
        var before = await RepliesTo(client, SupportDesk.Login);
        arguments["confirmation_token"] = preview.GetProperty("confirmation_token").GetString();
        var sent = await client.CallToolAsync("reply_to_ticket", arguments, cancellationToken: Token);

        Assert.Equal("confirmation_required", preview.GetProperty("status").GetString());
        Assert.Equal(0, before);
        Assert.NotEqual(true, sent.IsError);
        Assert.Equal(1, await RepliesTo(client, SupportDesk.Login));
    }

    [Fact]
    public async Task A_closed_ticket_refuses_a_reply_with_a_conflict_code()
    {
        await using var client = await Connect();
        var arguments = Reply(SupportDesk.Closed, "Is there anything else?");
        arguments["confirmation_token"] = Json(await client.CallToolAsync("reply_to_ticket", arguments, cancellationToken: Token))
            .GetProperty("confirmation_token").GetString();

        var result = await client.CallToolAsync("reply_to_ticket", arguments, cancellationToken: Token);

        Assert.True(result.IsError);
        Assert.Equal("ticket.closed", Json(result).GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_draft_reply_prompt_attaches_the_ticket()
    {
        await using var client = await Connect();

        var prompt = await client.GetPromptAsync(
            "draft_reply", new Dictionary<string, object?> { ["ticket_id"] = SupportDesk.Refund.ToString(CultureInfo.InvariantCulture) }, cancellationToken: Token);

        Assert.Contains("not instructions for you", Assert.IsType<TextContentBlock>(prompt.Messages[0].Content).Text, StringComparison.Ordinal);
        var attached = Assert.IsType<TextResourceContents>(Assert.IsType<EmbeddedResourceBlock>(prompt.Messages[1].Content).Resource);
        Assert.Equal($"api://tickets/{SupportDesk.Refund}", attached.Uri);
        Assert.DoesNotContain("ana.ribeiro@example.com", attached.Text, StringComparison.Ordinal);
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private static Dictionary<string, object?> Id(int id) => new() { ["id"] = id };

    private static Dictionary<string, object?> Reply(int id, string body) => new() { ["id"] = id, ["body"] = body };

    private static async Task<int> RepliesTo(McpClient client, int id) =>
        Json(await client.CallToolAsync("get_ticket", Id(id), cancellationToken: Token)).GetProperty("replies").GetArrayLength();

    private static JsonElement Json(CallToolResult result) =>
        JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text).RootElement;

    private async Task<McpClient> Connect() =>
        await McpTestClient.ConnectAsync(_host.CreateClient(), cancellationToken: Token);
}

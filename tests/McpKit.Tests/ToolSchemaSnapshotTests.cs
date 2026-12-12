using McpKit.LedgerSample;
using McpKit.OpenApiGateway;
using McpKit.SupportDeskSample;
using McpKit.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace McpKit.Tests;

// a change to any schema below is a change for every agent already calling these tools, so it has to be seen in review
public class ToolSchemaSnapshotTests
{
    private static readonly string Petstore = Path.Join(AppContext.BaseDirectory, "OpenApi", "petstore.openapi.json");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Ledger_sample_tools()
    {
        await using var host = new WebApplicationFactory<AccountReadModel>();
        await using var client = await McpTestClient.ConnectAsync(host.CreateClient(), cancellationToken: Token);

        await McpToolSnapshot.MatchAsync(client, "ledger-sample", Token);
    }

    [Fact]
    public async Task Support_desk_sample_tools()
    {
        await using var host = new WebApplicationFactory<SupportDesk>();
        await using var client = await McpTestClient.ConnectAsync(host.CreateClient(), cancellationToken: Token);

        await McpToolSnapshot.MatchAsync(client, "support-desk-sample", Token);
    }

    [Fact]
    public async Task Petstore_tools_generated_from_openapi()
    {
        // disposing the base factory also disposes the one WithWebHostBuilder made from it
        await using var factory = new WebApplicationFactory<UpstreamOptions>();
        var host = factory.WithWebHostBuilder(web =>
        {
            web.UseSetting("Upstream:Document", Petstore);
            web.UseSetting("Upstream:BaseAddress", "https://petstore.example/api/v3");
            web.UseSetting("Upstream:AllowWriteTools", "true");
        });
        await using var client = await McpTestClient.ConnectAsync(host.CreateClient(), cancellationToken: Token);

        await McpToolSnapshot.MatchAsync(client, "petstore", Token);
    }
}

var builder = DistributedApplication.CreateBuilder(args);

var ledger = builder.AddDotnetProject("ledger", "../McpKit.LedgerSample/McpKit.LedgerSample.csproj")
    .WithHttpHealthCheck("/health");

// the inspector lists the ledger's tools and calls them, so a change shows up without writing a client
builder.AddMcpInspector("inspector")
    .WithMcpServer(ledger)
    .WaitFor(ledger);

builder.Build().Run();

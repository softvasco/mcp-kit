# Connecting from MCP clients

McpKit serves MCP over streamable HTTP at `/mcp`, stateless by default. Any client that speaks that transport can connect with just the URL. The examples use the account sample on a fixed port:

```bash
dotnet run --project samples/McpKit.LedgerSample --urls http://localhost:5080
```

## VS Code

Add the server to `.vscode/mcp.json` in the workspace (or to the user-level MCP config to have it everywhere):

```json
{
  "servers": {
    "ledger": {
      "type": "http",
      "url": "http://localhost:5080/mcp"
    }
  }
}
```

VS Code shows a Start action above the entry. Once it's running, `get_account` and `get_statement` show up in the tool picker of agent mode, with the endpoint summaries as their descriptions.

If `/mcp` needs a token, pass it as a header and let VS Code ask for it, so it doesn't end up in the repo:

```json
{
  "inputs": [
    { "type": "promptString", "id": "ledger-token", "description": "Ledger API token", "password": true }
  ],
  "servers": {
    "ledger": {
      "type": "http",
      "url": "https://ledger.example.com/mcp",
      "headers": { "Authorization": "Bearer ${input:ledger-token}" }
    }
  }
}
```

The tool list depends on who is asking: a token without the scope an endpoint's policy requires won't see that tool at all ([ADR 0005](adr/0005-authorization-per-tool.md)). If a tool you expect is missing, check the token's scopes before the endpoint.

## MCP Inspector

The Inspector is the quickest way to see the schemas the model gets and to call a tool by hand:

```bash
npx @modelcontextprotocol/inspector
```

Pick Streamable HTTP as the transport, enter `http://localhost:5080/mcp` and connect. List Tools shows each input schema as McpKit built it from the route, query and body.

## From C#

The official SDK's client works against it directly. This is what the tests do, over `WebApplicationFactory` instead of a real port:

```csharp
var options = new HttpClientTransportOptions { Endpoint = new Uri("http://localhost:5080/mcp") };
await using var client = await McpClient.CreateAsync(new HttpClientTransport(options));

foreach (var tool in await client.ListToolsAsync())
{
    Console.WriteLine($"{tool.Name}: {tool.Description}");
}

var result = await client.CallToolAsync(
    "get_account",
    new Dictionary<string, object?> { ["id"] = "0199f1a2-5c3e-7b10-9a4e-2f6d8c1b0e01" });
```

## With curl

Useful to see the raw messages. The server is stateless, so there is no session id to carry between calls, but the `Accept` header has to allow both JSON and an event stream:

```bash
curl -s http://localhost:5080/mcp \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_account","arguments":{"id":"0199f1a2-5c3e-7b10-9a4e-2f6d8c1b0e01"}}}'
```

The reply is one `message` event. The text content is the endpoint's JSON body, and the same object comes back in `structuredContent`:

```json
{"id":"0199f1a2-5c3e-7b10-9a4e-2f6d8c1b0e01","iban":"PT50000201231234567890154","currency":"EUR","status":"Open","balance":59.50}
```

## Resources and prompts

The support desk sample has both, so it's the one to try them with:

```bash
dotnet run --project samples/McpKit.SupportDeskSample --urls http://localhost:5081
```

A GET endpoint marked `.AsMcpResource()` is listed as a URI template, not as a fixed resource, because it has route values. In the Inspector it shows under Resources, List Templates; in C# it's `ListResourceTemplatesAsync`. Fill in the template and read it:

```csharp
var ticket = await client.ReadResourceAsync("api://tickets/1");

var prompt = await client.GetPromptAsync(
    "draft_reply",
    new Dictionary<string, object?> { ["ticket_id"] = "1" });
```

`draft_reply` comes back as two messages: the prompt text, then the ticket as an embedded resource. The ticket is read as the user who asked for the prompt, so a caller who can't read the ticket gets an error instead of a prompt without it. Redaction applies here too: the customer's email reads `***` in both.

Over curl it's the same envelope as a tool call, with `resources/read` or `prompts/get` as the method:

```bash
curl -s http://localhost:5081/mcp \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -d '{"jsonrpc":"2.0","id":1,"method":"prompts/get","params":{"name":"draft_reply","arguments":{"ticket_id":"1"}}}'
```

## Subscriptions need a session

A client can only subscribe to a resource on a stateful server (`options.Stateless = false`). There the first request has to be `initialize`, and every request after it carries the `Mcp-Session-Id` header from that response. Anything else gets a 400 telling you so. The SDK client does this for you; with curl you do it by hand. The ledger sample takes `--Mcp:Stateless=false`:

```bash
dotnet run --project samples/McpKit.LedgerSample --urls http://localhost:5080 -- --Mcp:Stateless=false

curl -si http://localhost:5080/mcp \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"curl","version":"1"}}}'
# Mcp-Session-Id: F0BMqtAzTEAc5xPeG_cNTw
```

Send `notifications/initialized` with that header next (the server answers 202), then the calls you want. `DELETE /mcp` with the header ends the session; otherwise it lives until it goes idle.

In C#, pass a handler when subscribing and it runs for every `notifications/resources/updated` on that URI:

```csharp
await client.SubscribeToResourceAsync(
    "api://accounts/acc-4471",
    (notification, cancellationToken) =>
    {
        Console.WriteLine($"changed: {notification.Uri}");
        return ValueTask.CompletedTask;
    });
```

## Things that trip people up

- The path is `/mcp`, not the root. Change it with `options.Path` in `AddMcpKit`, and update the clients with it.
- Write tools are only listed when the host sets `AllowWriteTools`. A client that sees only reads is usually talking to a host without it ([ADR 0004](adr/0004-read-only-by-default.md)).
- A tool behind `RequireMcpConfirmation()` returns a `confirmation_token` on the first call instead of running, and asks the agent to show the user the call. A script has to send the same call again with the token ([ADR 0006](adr/0006-confirmation-before-a-write.md)).
- Behind a load balancer, stateless mode needs nothing special. Confirmation tokens do: share the data protection key ring between instances.

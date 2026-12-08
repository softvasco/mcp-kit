# 17. A time budget for read tools, enforced inside the tool call

Date: 2026-12-08

## Status

Accepted

## Context

A model waits for a tool result before it does anything else. If a read hangs (a slow query, a lock, a downstream call with no timeout of its own) the agent sits there until the client gives up, and then it usually doesn't know why. Most MCP clients have a request timeout, but what the model sees when it fires is a transport error, not something it can act on.

The ASP.NET Core request timeout middleware doesn't help for the same reason the rate limiting middleware didn't (ADR 0009): every call arrives on `/mcp`, and the tool runs the endpoint's request delegate in-process, so a `WithRequestTimeout` on the endpoint never runs.

## Decision

- A read tool can have a time budget. The host sets one for every read tool with `options.ToolTimeout`, and an endpoint can set its own with `.WithMcpTimeout(budget)`, which replaces the host's. There is no default, same reasoning as the rate limit: the right number depends on the API.
- When the budget runs out, the token the endpoint got as `RequestAborted` is cancelled, and the call returns an error result with code `tool.timed_out` and `budget_ms`. The audit records it as `TimedOut` with no status code, and telemetry tags it `timed_out`.
- The tool stops waiting on time even if the endpoint ignores its token (`WaitAsync` on the same token). The model gets its answer; the endpoint finishes in the background and its result is dropped.
- Write tools can't have one. A write that is cancelled half way may still have committed, and "timed out" would tell the agent it didn't. Retrying is what the idempotency key is for, not a timeout. Putting `WithMcpTimeout` on a write tool fails at startup, and the host-wide setting skips write tools.
- The budget is measured with the host's `TimeProvider`, so tests move a fake clock instead of waiting.

## Consequences

- An endpoint that ignores cancellation keeps using a thread and a connection after the model has moved on. The budget protects the agent, not the server. Pass the `CancellationToken` through to the database to get both.
- The budget covers the endpoint only. Argument checks, rate limiting and redaction run outside it, and they don't do I/O.
- OpenAPI tools (McpKit.OpenApi) don't use it yet. They call over HTTP, so the `HttpClient` timeout already bounds them, but with a less useful error.

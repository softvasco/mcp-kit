# Performance

How much a tool call costs on top of calling the endpoint directly. McpKit runs the endpoint's own `RequestDelegate` on a `DefaultHttpContext` it builds in memory (no second HTTP request), so the extra work is the MCP side: a JSON-RPC POST, the response written as an SSE event, binding the tool arguments and wrapping the endpoint's body as tool output.

## Load test

[benchmarks/McpKit.LoadTest](../benchmarks/McpKit.LoadTest) points N clients at a running host. Each client makes the same number of calls one after another, first as a plain `GET /accounts/{id}`, then as the `get_account` tool over its own MCP session (the way separate agents would connect). Both paths reach the same endpoint and the same in-memory read model.

```bash
dotnet run -c Release --project samples/McpKit.LedgerSample --urls http://localhost:5199
dotnet run -c Release --project benchmarks/McpKit.LoadTest -- --clients 1,8,32,64 --calls 2000 --warmup 200
```

Results from 2026-11-22: .NET 10.0, Release, stateless server (the default), AMD Ryzen 7 7840HS with 16 logical cores, client and server on the same machine over loopback. 2000 calls per client after 200 warm-up calls each.

| Clients | Path | Calls/s | p50 ms | p95 ms | p99 ms |
|---:|---|---:|---:|---:|---:|
| 1 | HTTP GET | 7233 | 0.13 | 0.18 | 0.21 |
| 1 | MCP get_account | 2025 | 0.48 | 0.57 | 0.64 |
| 8 | HTTP GET | 16985 | 0.43 | 0.94 | 1.23 |
| 8 | MCP get_account | 13669 | 0.57 | 0.72 | 1.61 |
| 32 | HTTP GET | 16232 | 1.82 | 3.54 | 4.62 |
| 32 | MCP get_account | 10452 | 2.86 | 4.84 | 6.40 |
| 64 | HTTP GET | 14666 | 4.11 | 6.77 | 8.69 |
| 64 | MCP get_account | 11024 | 5.73 | 8.27 | 9.74 |

![Median latency and calls per second for both paths](images/tool-latency.svg)

The chart is drawn from this table by `python benchmarks/McpKit.LoadTest/chart.py`, so update both together.

## Reading the numbers

- With one client a tool call takes about 0.35 ms more than the plain GET at the median. A model takes hundreds of milliseconds to decide on the next call, so for an agent this is noise.
- From 8 clients on, the MCP path does 64 to 80% of the plain calls per second. Past 8 clients neither path goes faster: the load generator runs on the same 16 cores as the server, so these rows show where this one machine runs out, not a limit of the host.
- The runs move by 10 to 20% from one to the next. A shorter warm-up (50 calls) put the single-client MCP median at 1 ms, because the tool path was still being JIT compiled, so use at least a few hundred warm-up calls.

## Read cache

The same load test against the ledger sample, run three times in one sitting: without a cache, with `WithMcpCache` in memory, and with Redis behind it (`--Cache:Seconds=60`, plus `--ConnectionStrings:Redis=localhost:6390` for the last one, Redis 7.4 in Docker on the same machine). 2026-12-09, .NET 10.0.15, Release, 2000 calls per client after 200 warm-up calls. Only the MCP rows are shown. The machine was busier than on 2026-11-22, so compare these rows with each other, not with the table above. Two runs gave the same picture; this is the second.

| Clients | Cache | Calls/s | p50 ms | p95 ms | p99 ms |
|---:|---|---:|---:|---:|---:|
| 1 | none | 804 | 1.15 | 1.65 | 3.63 |
| 1 | memory | 882 | 1.10 | 1.45 | 2.01 |
| 1 | Redis | 596 | 1.61 | 2.16 | 3.05 |
| 8 | none | 7691 | 0.96 | 1.61 | 3.07 |
| 8 | memory | 7856 | 0.96 | 1.59 | 2.26 |
| 8 | Redis | 5794 | 1.28 | 2.06 | 2.79 |

- The sample's read model is in memory, so the endpoint costs almost nothing, and a memory cache has nothing to save: within the noise of no cache.
- With Redis a call is about 0.4 to 0.5 ms slower at the median. That is the tag generation read on every call (ADR 0018), plus the entry itself when the memory copy is cold. It is the price of a write on one instance reaching every other instance.
- So the cache pays off only for reads that cost more than that: a real database query, a downstream API. For an in-memory read, leave it off.

## Stateful sessions

Resource subscriptions need `Stateless = false`: the server hands out an `Mcp-Session-Id` on initialize and keeps the session in memory until it is closed or goes idle. The ledger sample takes `--Mcp:Stateless=false`, so the same load test runs against both modes. 2026-12-13, .NET 10.0.15, Release, same machine as above, 2000 calls per client after 200 warm-up calls. Two runs of each, MCP rows only:

| Clients | Mode | Calls/s run 1 | Calls/s run 2 | p50 ms run 1 | p50 ms run 2 |
|---:|---|---:|---:|---:|---:|
| 1 | stateless | 896 | 855 | 1.07 | 1.12 |
| 1 | stateful | 1140 | 1093 | 0.85 | 0.84 |
| 8 | stateless | 7887 | 7909 | 0.95 | 0.96 |
| 8 | stateful | 9999 | 10219 | 0.73 | 0.72 |
| 32 | stateless | 13127 | 15754 | 2.25 | 1.85 |
| 32 | stateful | 11760 | 21215 | 2.63 | 1.36 |

- I expected the session to cost something. It saves about 0.2 ms a call at 1 and 8 clients, the same in both runs. My reading is that a stateless request builds a fresh server for every call, while a stateful one reuses the session's server; I haven't profiled it to be sure.
- At 32 clients the two runs disagree with each other by more than the modes differ, so that row says nothing either way. The machine is the limit there, as in the first table.
- What a session does cost is memory and stickiness: each idle client holds a session until the idle timeout, and with more than one instance a client has to keep reaching the instance that issued its id. Stay stateless unless you need subscriptions.

## Not measured yet

- The read cache in front of a real database, where it saves the query.
- A real database behind the endpoint. With the read model in memory the endpoint costs almost nothing, so the tables show McpKit's overhead at its largest share of a call.
- Memory per idle stateful session.
- Client and server on separate machines.

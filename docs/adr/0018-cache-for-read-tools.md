# 18. An opt-in cache for read tools, on HybridCache

Date: 2026-12-09

## Status

Accepted

## Context

Agents repeat reads. A model that checks a balance, then a statement, then the balance again before it answers costs the API the same query twice in a few seconds. The time budget in ADR 0017 limits how long a slow read blocks the agent. It does nothing about the reads that didn't need to run at all.

The HTTP output caching middleware can't help, for the same reason as rate limiting and request timeouts (ADR 0009, ADR 0017): a tool call runs the endpoint's request delegate in-process, so endpoint middleware never sees it.

## Decision

- A read tool opts in with `.WithMcpCache(expiry, tags)`. There is no host-wide default. A cached read is stale for up to `expiry`, and only the API author knows which reads can live with that.
- The cache is `HybridCache` from Microsoft.Extensions.Caching.Hybrid. It keeps entries in memory, and also in whatever `IDistributedCache` the host registers (Redis with `AddStackExchangeRedisCache`, for example), so several API instances share entries. It also runs the endpoint once when several identical calls arrive together, instead of once per call.
- The key is the tool name, the caller and a hash of the arguments, the same fingerprint the confirmation tokens use. Two users never share an entry, because the endpoint may answer differently per caller.
- Only successful results are cached. A 404, a 5xx, a timeout or a rate-limit refusal goes back to the model and is not stored, so the next call tries again.
- What gets stored is the output after redaction. Masked fields never reach Redis.
- Tags can name arguments, as in `account:{id}`. A write tool declares what it changes with `.InvalidatesMcpCache("account:{id}")`, and after a successful write every entry with that tag is removed, for every caller.
- Tag removal can't be relied on across instances. HybridCache does record it in Redis, but with two API instances on one Redis a test showed the second instance still serving the old balance right after a deposit on the first, even with its memory copy switched off. The reason is in the HybridCache source (10.11): each instance reads a tag's removal time from Redis the first time it meets that tag and never again, so an instance that already knew the tag keeps accepting the removed Redis entry after its memory copy expires, while a newly started instance gets the new value. The Microsoft docs only say the memory cache on other servers isn't affected. `HybridCacheAcrossInstancesTests` pins both behaviours, and dotnet/extensions#7411 tracks a fix. So when a distributed cache is registered, each tag also has a generation stored in it (`mcpkit:tag:<tag>`). The generation is part of the cache key, and a write replaces it. Every instance reads the generation on each call, so a write on one instance makes every instance read again. The memory copy can stay on, because nothing asks for the old key again.
- Putting `WithMcpCache` on a write tool, or `InvalidatesMcpCache` on a read tool, fails at startup.
- Rate limiting and argument checks run before the cache. A loop that hammers a cached tool still hits its limit.

## Consequences

- Invalidation only covers writes that go through MCP tools. A change made by another path (the HTTP API, a batch job) is visible only when the entry expires. Keep expiries short for data that changes outside the agent.
- With Redis, a cached call costs one small GET per tag for the generation, on top of the entry itself (which usually comes from memory). Old entries are not deleted; they expire on their own. The generation keys have no expiry and are a few bytes each.
- A cache hit is audited and counted like any successful call, with a `mcpkit.tool.cache` tag of `hit` or `miss` on the span, so the hit rate shows up in traces.

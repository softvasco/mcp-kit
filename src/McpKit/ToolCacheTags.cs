using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace McpKit;

// HybridCache drops a tag only where it was removed, so a shared cache also keeps a tag generation
internal sealed class ToolCacheTags(HybridCache hybrid, IServiceProvider services)
{
    private const string Prefix = "mcpkit:tag:";

    private readonly IDistributedCache? _shared =
        services.GetService<IDistributedCache>() is { } distributed and not MemoryDistributedCache ? distributed : null;

    /// <summary>A key suffix that changes when any of these tags is invalidated anywhere.</summary>
    public async ValueTask<string> GenerationAsync(IReadOnlyList<string> tags, CancellationToken cancellationToken)
    {
        if (_shared is null || tags.Count == 0)
        {
            return string.Empty;
        }

        var generations = new string[tags.Count];
        for (var i = 0; i < tags.Count; i++)
        {
            generations[i] = await _shared.GetStringAsync(Prefix + tags[i], cancellationToken) ?? "0";
        }

        return ":" + string.Join(',', generations);
    }

    public async ValueTask InvalidateAsync(IEnumerable<string> tags, CancellationToken cancellationToken)
    {
        foreach (var tag in tags)
        {
            await hybrid.RemoveByTagAsync(tag, cancellationToken);
            if (_shared is not null)
            {
                await _shared.SetStringAsync(Prefix + tag, Guid.NewGuid().ToString("N"), cancellationToken);
            }
        }
    }
}

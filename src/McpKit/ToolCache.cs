using System.Text.Json;
using System.Text.RegularExpressions;

namespace McpKit;

/// <summary>How long a read tool's result is reused, and tags that drop it early.</summary>
public sealed partial class ToolCache
{
    public ToolCache(TimeSpan expiry, IEnumerable<string> tags)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(expiry, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(tags);
        Expiry = expiry;
        Tags = [.. tags];
    }

    public TimeSpan Expiry { get; }

    /// <summary>Tags such as "accounts" or "account:{id}", where {id} is an argument.</summary>
    public IReadOnlyList<string> Tags { get; }

    internal static IEnumerable<string> Placeholders(IEnumerable<string> tags) =>
        tags.SelectMany(tag => Placeholder().Matches(tag)).Select(match => match.Groups[1].Value);

    internal static string[] Render(IEnumerable<string> tags, IReadOnlyDictionary<string, JsonElement> arguments) =>
        [.. tags.Select(tag => Placeholder().Replace(tag, match =>
            arguments.TryGetValue(match.Groups[1].Value, out var value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()
                : string.Empty))];

    [GeneratedRegex(@"\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex Placeholder();
}

/// <summary>Tags of cached reads that a successful call to this write tool makes stale.</summary>
public sealed class ToolCacheInvalidation
{
    public ToolCacheInvalidation(IEnumerable<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        Tags = [.. tags];
        if (Tags.Count == 0)
        {
            throw new ArgumentException("Name at least one tag to invalidate.", nameof(tags));
        }
    }

    public IReadOnlyList<string> Tags { get; }
}

internal sealed record CachedToolOutput(string Text, int? StatusCode);

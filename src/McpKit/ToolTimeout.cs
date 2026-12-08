namespace McpKit;

/// <summary>How long a read tool may run before the call is stopped and the model is told so.</summary>
public sealed class ToolTimeout
{
    public ToolTimeout(TimeSpan budget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(budget, TimeSpan.Zero);
        Budget = budget;
    }

    public TimeSpan Budget { get; }
}

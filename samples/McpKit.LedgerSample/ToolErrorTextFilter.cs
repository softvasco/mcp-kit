using System.Diagnostics;
using OpenTelemetry;

namespace McpKit.LedgerSample;

// the SDK puts a failed tool's whole response in the span's status, and account data has no place in a trace backend
internal sealed class ToolErrorTextFilter(string sdkSource) : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data)
    {
        if (data.Source.Name == sdkSource && data.Status == ActivityStatusCode.Error)
        {
            data.SetStatus(ActivityStatusCode.Error);
        }
    }
}

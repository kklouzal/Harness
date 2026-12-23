using System.Text;

// Harness-authored text beside the conversation: procedures and runtime notices.
// It is never a user request, a tool result or evidence.
internal static class GuidanceMessages
{
    // Native occupancy reports are not exact local admission. Reserve all
    // retained guidance as bytes as well as the proposed body so a stale report
    // cannot forget already accepted additions. This intentionally may defer
    // sooner than the native tokenizer would; it is not a token measurement.
    internal static bool FitsNativeInput(ContextRequestMeasurement? measurement,
        int retainedBytes, string proposed, int reserve)
    {
        if (measurement is null || !measurement.IsProviderReported || measurement.UsageUnit != "tokens"
            || measurement.PromptUsage < 0 || measurement.MaximumUsage <= measurement.PromptUsage
            || retainedBytes < 0 || reserve < 0) return false;
        var additional = (long)retainedBytes + Encoding.UTF8.GetByteCount(proposed) + 2 + reserve;
        return additional < measurement.MaximumUsage - measurement.PromptUsage;
    }

    // The wire role is chosen only after Core's typed filtering and validation.
    // A notice beside a newly assembled user message is merged into that copy,
    // never into the durable row. Mid-tool-boundary advice remains new input.
    internal static IReadOnlyList<HarnessMessage> ForProvider(IReadOnlyList<HarnessMessage> messages)
    {
        var output = new List<HarnessMessage>();
        var pending = new List<string>();
        void Flush()
        {
            if (pending.Count == 0) return;
            var text = string.Join("\n\n", pending);
            if (output.Count > 0 && output[^1].Kind == HarnessMessageKind.User)
                output[^1] = output[^1].WithContent(output[^1].Content + "\n\n" + text);
            else output.Add(HarnessMessage.User(text));
            pending.Clear();
        }
        foreach (var message in messages)
        {
            if (message.Kind == HarnessMessageKind.Guidance && !message.SystemRole)
            { pending.Add(message.Content!); continue; }
            if (message.Kind == HarnessMessageKind.User && pending.Count > 0)
            {
                output.Add(message.WithContent(string.Join("\n\n", pending) + "\n\n" + message.Content));
                pending.Clear();
            }
            else
            {
                Flush();
                if (message.Kind == HarnessMessageKind.Guidance && message.SystemRole
                    && output.Count > 0 && output[^1].Kind == HarnessMessageKind.Instruction)
                    output[^1] = output[^1].WithContent(output[^1].Content + "\n\n" + message.Content);
                else output.Add(message);
            }
        }
        Flush();
        return output;
    }
}

// Optional adapter integration, entirely separate from user-steering and its
// restart/authorization semantics. The adapter calls it only at valid boundaries.
internal sealed record GuidanceOffer(string Content, Func<CancellationToken, Task<bool>> BeforeSend,
    Func<bool, CancellationToken, Task> Settled);
internal sealed record GuidanceTransport(
    Func<string, CancellationToken, Task> Started,
    Func<CancellationToken, Task<GuidanceOffer?>> Prepare,
    Func<CancellationToken, Task> Compacted);

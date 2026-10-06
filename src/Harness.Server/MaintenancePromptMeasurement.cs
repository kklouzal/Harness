// Relative maintenance weights are measured in native-template-valid windows,
// not presented as independently exact token costs of arbitrary fragments.
// A fixed real user anchor keeps instruction/assistant/tool-only fragments valid.
// Generation admission and finalized context projections never use this anchor.
internal sealed class MaintenancePromptMeasurement
{
    internal const string MissingUserDiagnostic =
        "Maintenance measurement requires a retained user message; no synthetic query was substituted.";
    internal const string MissingQueryDiagnostic =
        "TensorFold maintenance requires a retained ordinary user query, not only tool-response wrappers; no synthetic query was substituted.";
    private readonly HarnessMessage anchor;
    private readonly Func<IReadOnlyList<HarnessMessage>, Task<int>> count;
    private readonly int baseline;
    private readonly CancellationToken cancellationToken;

    internal int BaseWindowTokens => baseline;

    private MaintenancePromptMeasurement(HarnessMessage anchor,
        Func<IReadOnlyList<HarnessMessage>, Task<int>> count, int baseline, CancellationToken cancellationToken)
    {
        this.anchor = anchor;
        this.count = count;
        this.baseline = baseline;
        this.cancellationToken = cancellationToken;
    }

    internal static async Task<MaintenancePromptMeasurement> CreateAsync(
        IReadOnlyList<HarnessMessage> retained,
        Func<IReadOnlyList<HarnessMessage>, Task<int>> count, string? providerType = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Select the smallest retained real user message to bound extra bytes.
        // Stable input order breaks equal-size ties; never invent a user query.
        var users = retained.Where(message => message.Kind == HarnessMessageKind.User).ToArray();
        if (users.Length == 0) throw new ProviderContextDiagnosticException(MissingUserDiagnostic);
        // The served TensorFold Qwen template excludes exact tool-response
        // wrapper users from its reverse user-query scan. Do not select such a
        // protocol message as the query anchor or retry arbitrary rejections.
        var source = users.Where(message => providerType != ProviderTypes.TensorFold
                || !message.Content!.StartsWith("<tool_response>", StringComparison.Ordinal)
                || !message.Content.EndsWith("</tool_response>", StringComparison.Ordinal))
            .MinBy(message => System.Text.Encoding.UTF8.GetByteCount(message.Content!))
            ?? throw new ProviderContextDiagnosticException(MissingQueryDiagnostic);
        var anchor = HarnessMessage.User(source.Content!);
        var baseline = ProviderResultContract.ValidatePromptTokenCount(
            await count(CreateWindow(anchor, [])));
        cancellationToken.ThrowIfCancellationRequested();
        return new(anchor, count, baseline, cancellationToken);
    }

    internal async Task<int> WeightAsync(IReadOnlyList<HarnessMessage> fragment)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var measured = ProviderResultContract.ValidatePromptTokenCount(
            await count(CreateWindow(anchor, fragment)));
        cancellationToken.ThrowIfCancellationRequested();
        // A native template may remove overhead when more history is present.
        // Such a signed marginal change gives zero planning weight, not a
        // fabricated native count. Full request counts remain authoritative.
        return Math.Max(0, measured - baseline);
    }

    private static IReadOnlyList<HarnessMessage> CreateWindow(
        HarnessMessage anchor, IReadOnlyList<HarnessMessage> fragment)
    {
        var result = new List<HarnessMessage>(fragment.Count + 2);
        var first = fragment.Count > 0 && fragment[0].Kind == HarnessMessageKind.Instruction;
        result.Add(first ? fragment[0] : HarnessMessage.Instruction(""));
        result.Add(anchor);
        result.AddRange(fragment.Skip(first ? 1 : 0));
        return result;
    }
}

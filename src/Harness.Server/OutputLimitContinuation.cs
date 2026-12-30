// Recovery from an OpenAI-compatible response that stopped at its output limit
// (finish_reason length) in the deferred-tool loop. A cut inside reasoning only,
// or in the run's final step-limit call, fails the run, keeping the partial output.
//
// - Cut in plain assistant text: the partial text is kept as a nonterminal
//   assistant message and a Harness notice (input append, origin internal_wake)
//   asks the model to continue from where it stopped. At most two per run.
// - Cut while writing tool calls: none of them runs. Each is answered with the
//   central cut-off receipt (ToolCallNormalizer.OutputLimitCutError) and the run
//   continues as after any tool group, so the model can resend a smaller call.
//   These count as tool calls that cannot run (BadToolCalls).
internal static class OutputLimitContinuation
{
    internal const int MaxRecoveriesPerRun = 2;

    internal static string NoticeReceipt(Guid assistantMessageId) => $"output_limit_continuation:{assistantMessageId:D}";

    internal const string Notice =
        "[Harness output limit]\n" +
        "Your previous reply reached the output token limit and was cut off. Continue it from exactly where it " +
        "stopped, without repeating what you already wrote. If the remaining answer is long, finish it concisely.";

    internal static bool CanRecover(IHarnessCompletionLimitFailure limit, int textRecoveries) =>
        limit.CutToolCalls.Count > 0
        || textRecoveries < MaxRecoveriesPerRun && !string.IsNullOrWhiteSpace(limit.PartialTurn.Content);
}

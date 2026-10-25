// Video preparation preserves a cleanup failure on the original exception so
// cancellation identity and the primary cause survive. Both media_view and
// Cloak preparation must expose that fact without copying foreign diagnostics.
internal static class MediaPreparationFailure
{
    internal const string SnapshotCleanupDataKey = "VideoSnapshotCleanupFailure";

    internal readonly record struct CleanupDiagnostic(string ErrorType, string Error);

    internal static CleanupDiagnostic? ReadCleanup(Exception exception)
    {
        if (exception.Data[SnapshotCleanupDataKey] is not Exception cleanup) return null;
        return new(TextBounds.BoundDiagnostic(cleanup.GetType().Name, 100), cleanup switch
        {
            UnauthorizedAccessException => "Temporary media snapshot cleanup was denied by filesystem permissions.",
            IOException => "Temporary media snapshot cleanup failed during file removal.",
            _ => "Temporary media snapshot cleanup failed."
        });
    }

    internal static string WithCleanup(Exception exception, string primaryMessage) =>
        ReadCleanup(exception) is { } cleanup
            ? TextBounds.BoundDiagnostic(primaryMessage, 500)
                + $" Snapshot cleanup also failed ({cleanup.ErrorType}): {cleanup.Error}"
            : primaryMessage;
}

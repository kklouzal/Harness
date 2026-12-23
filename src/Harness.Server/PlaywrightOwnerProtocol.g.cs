// Generated from Harness.ExecLauncher/playwright-owner-protocol.h; do not edit.
internal static class PlaywrightOwnerProtocol
{
    internal const int Exec = 1;
    internal const int Close = 2;
    internal const int Inspect = 3;
    internal const int Pause = 4;
    internal const int Resume = 5;
    internal const int Completed = 128;
    internal const int Authority = 129;
    internal const int Paused = 130;
    internal const int Owned = 1;
    internal const int Foreign = 2;
    internal const int Gone = 0;
    internal const int Unknown = 3;
    internal const int Magic = 1213219378;
    internal const int CompletionSuccess = 200;
    internal const int CompletionError = 201;
    internal const int ReplyFixedBytes = 28;
    internal const string ManagedMode = "--playwright-owner";
    internal const string MaintenanceMode = "--playwright-maintenance";
    internal const int MaxArgs = 128;
    internal const int MaxInput = 262144;
    internal const int MaxStdout = 32768;
    internal const int MaxStderr = 4096;
}

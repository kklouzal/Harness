/// <summary>
/// The [Harness SSH hosts] runtime frame (docs/design/ssh-implementation.md section 5): the account's SSH hosts at
/// run admission, so a model with no memory of them knows they exist. Recorded like the node frame, only when its
/// content changed in the context window, in its own table (frame kind 5).
/// </summary>
internal static class SshFrames
{
    internal const string BlockOpen = "[Harness SSH hosts]";
    internal const string BlockClose = "[/Harness SSH hosts]";

    internal static Task<bool> RecordAsync(string connectionString, RunWorker.RunClaim claim, Guid scopeId, string windowKey,
        Guid anchorMessageId, string stateKey, string content, CancellationToken cancellationToken) =>
        NodeFrames.RecordFrameAsync("ssh_frames", connectionString, claim, scopeId, windowKey, anchorMessageId, stateKey, content, cancellationToken);
}

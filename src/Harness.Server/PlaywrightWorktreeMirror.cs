using System.Buffers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

/// <summary>
/// Browser files of a worktree-rooted conversation (docs/browser.md). The browser stays rooted at the agent workspace,
/// while that conversation's file tools, media_view and exec resolve against its worktree, so the server copies each
/// file a succeeded action saved into the worktree under <see cref="DirectoryName"/>, keeping its relative path. The
/// worktree's info/exclude lists <c>/.playwright*/</c> (<see cref="GitEngine.ExcludedRuntimePatterns"/>), so a copy is
/// never project content, in Build or Plan mode. A copy that fails is reported in the result and logged; the browser
/// action itself still succeeded.
/// </summary>
internal static partial class PlaywrightWorktreeMirror
{
    internal const string DirectoryName = ".playwright-cli";

    // The largest file Harness keeps as model media (AttachmentLimits.MediaCeilingBytes): media_view, the reason for
    // the copy, refuses or compresses from there. Browser files are screenshots, videos, PDFs and snapshots, so a
    // larger one is not a file a model could use; it is reported instead of copied.
    internal const long MaximumBytes = AttachmentLimits.MediaCeilingBytes;

    internal sealed record Outcome(IReadOnlyList<string> Paths, IReadOnlyList<string> Failures, string? Note = null);

    // Files that carry the session's credentials stay in the agent workspace: saved state (cookies, local storage),
    // traces (their network log records request headers) and one request's details. A worktree may be project storage
    // on a remote share, and state_load, the only consumer of saved state, reads the agent workspace anyway.
    internal static bool KeepsSessionCredentials(string action) => action is "state_save" or "trace_stop" or "request";

    internal const string CredentialsNote =
        "Not copied into the worktree: this file can hold the session's cookies or tokens, so it stays in the browser's " +
        "agent workspace (state_load reads it there).";

    /// <summary>
    /// The agent-workspace files a succeeded action saved: its own output <c>path</c>, and the files the CLI's result
    /// links to (default names such as <c>.playwright-cli/page-….png</c>, videos). Only results the CLI writes
    /// itself are read for links; evaluate and run_code results carry page-controlled text and are never parsed.
    /// </summary>
    internal static IReadOnlyList<string> OutputFiles(PlaywrightPageTool.Arguments arguments, PlaywrightPageResult result)
    {
        if (result.Status != "succeeded" || KeepsSessionCredentials(arguments.Action)) return [];
        var files = new List<string>();
        // video_start's path is where video_stop saves later, and that stop's result links to it.
        if (arguments.Path is { } path && PlaywrightPageTool.IsOutputPathAction(arguments.Action) && arguments.Action != "video_start")
            files.Add(path);
        if (arguments.Action is "screenshot" or "pdf" or "snapshot" or "video_stop"
            && result.Result is { ValueKind: JsonValueKind.String } text)
            files.AddRange(ArtifactLink().Matches(text.GetString()!).Select(link => link.Groups[1].Value));
        return files.DistinctBy(file => Normalize(file) ?? file, StringComparer.Ordinal).ToArray();
    }

    /// <summary>The worktree path of an agent-workspace file: unchanged under <see cref="DirectoryName"/>, else beneath it.</summary>
    internal static string MirrorPath(string normalized) =>
        normalized.StartsWith(DirectoryName + "/", StringComparison.Ordinal) ? normalized : $"{DirectoryName}/{normalized}";

    /// <summary>Copies every output file of a succeeded action into the worktree; null when the action saved none.</summary>
    internal static async Task<Outcome?> MirrorAsync(string agentWorkspace, string worktree,
        PlaywrightPageTool.Arguments arguments, PlaywrightPageResult result, ILogger? logger, CancellationToken cancellationToken)
    {
        if (result.Status == "succeeded" && KeepsSessionCredentials(arguments.Action)) return new([], [], CredentialsNote);
        var files = OutputFiles(arguments, result);
        if (files.Count == 0) return null;
        var paths = new List<string>();
        var failures = new List<string>();
        foreach (var file in files)
        {
            try
            {
                var normalized = Normalize(file)
                                 ?? throw new IOException("not a path inside the agent workspace");
                var mirror = MirrorPath(normalized);
                await CopyAsync(agentWorkspace, normalized, worktree, mirror, cancellationToken);
                paths.Add(mirror);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                  or PlatformNotSupportedException)
            {
                var reason = TextBounds.BoundDiagnostic(exception.Message, 200);
                failures.Add($"{file}: {reason}");
                logger?.LogWarning(exception,
                    "Browser file {File} of action {Action} was not copied into the coding worktree: {Reason}",
                    TextBounds.BoundDiagnostic(file, 200), arguments.Action, reason);
            }
        }
        return new(paths, failures);
    }

    // Both sides through the link-safe API: the source opened with no symlink and no mount crossing as a regular file
    // (a directory is reported, not copied), the copy prepared in the worktree's publication staging,
    // which no sandbox reaches, and published by an atomic replacing rename, so taking the same name again replaces
    // the earlier copy and a reader never sees a partial file. Every destination component is opened without
    // following links, so a link the agent planted at .playwright-cli fails the copy instead of redirecting it.
    private static async Task CopyAsync(string agentWorkspace, string source, string worktree, string mirror,
        CancellationToken cancellationToken)
    {
        await using var input = WorkspaceFileSystem.OpenFileForRead(source, agentWorkspace);
        if (input.Length > MaximumBytes)
            throw new IOException($"larger than the {MaximumBytes / (1024 * 1024)} MiB copy limit");
        using var destination = WorkspaceFileSystem.OpenParent(worktree, mirror, createParents: true);
        using var staging = WorkspaceFileSystem.OpenPublicationStaging(worktree);
        var temporaryName = WorkspaceFileSystem.NewStagingName();
        try
        {
            await using (var output = staging.CreateNewFile(temporaryName))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(81_920);
                try
                {
                    long total = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        // The file can still grow after the length check; the bound holds for what is copied.
                        if ((total += read) > MaximumBytes)
                            throw new IOException($"larger than the {MaximumBytes / (1024 * 1024)} MiB copy limit");
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                    await output.FlushAsync(cancellationToken);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            destination.PublishFrom(staging, temporaryName, overwrite: true);
        }
        catch (Exception operationFailure)
        {
            WorkspaceFileSystem.CleanupTemporaryFile(staging, temporaryName, operationFailure);
            throw;
        }
    }

    // Workspace-relative with dot segments resolved ("./shot.png" is "shot.png"); null for an absolute path or one
    // that leaves the workspace. The opens re-check confinement against the real directories.
    internal static string? Normalize(string path)
    {
        const string root = "/r";
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path)) return null;
        var full = Path.GetFullPath(Path.Combine(root, path));
        return full.StartsWith(root + "/", StringComparison.Ordinal) ? full[(root.Length + 1)..] : null;
    }

    // The pinned CLI reports saved files as markdown links: "- [Screenshot of viewport](./shot.png)".
    [GeneratedRegex(@"\]\(([^()\r\n]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex ArtifactLink();
}

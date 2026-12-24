using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// The file tools on a device (specification 15.4): the same content limits and receipts as Harness.
// Reads and edits work on a private local copy through the Harness implementation, so their results
// cannot drift; an edit is a hash-checked read and write.
internal sealed partial class NodeRunSession
{
    // file.read and file.write carry bounded chunks; a larger file moves as an artifact.
    internal const int DirectReadBytes = (int)CompanionProtocol.FileReadBytesMax;
    internal const int DirectWriteBytes = (int)CompanionProtocol.FileWriteBytesMax;
    internal const long MaxLocalCopyBytes = 64 * 1024 * 1024;

    private async Task<(CompanionStatResult? Stat, NodeReceipt? Failure)> StatAsync(NodeTarget target, string devicePath, NodeBook book, CancellationToken cancellationToken)
    {
        var outcome = await CallAsync(target, CompanionProtocol.Methods.FileStat, new CompanionStatParams(devicePath), Guid.Empty, null, cancellationToken);
        return outcome.IsOk
            ? (outcome.ResultAs<CompanionStatResult>() ?? throw new ProviderProtocolException("The device returned no file state."), null)
            : (null, ToReceipt(target, outcome, book, "file_stat"));
    }

    // Copies a device file to a private local path. The digest is the device's: it is what makes the
    // later write a compare-and-swap against the version that was read.
    private async Task<(string? Sha256, NodeReceipt? Failure)> FetchAsync(NodeTarget target, string devicePath, long size, string localPath, NodeBook book, CancellationToken cancellationToken)
    {
        await using var output = new FileStream(localPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81_920, useAsync: true);
        if (size <= DirectReadBytes)
        {
            var read = await CallAsync(target, CompanionProtocol.Methods.FileRead, new CompanionReadParams(devicePath, 0, DirectReadBytes), Guid.Empty, null, cancellationToken);
            if (!read.IsOk) return (null, ToReceipt(target, read, book, "file_read"));
            var result = read.ResultAs<CompanionReadResult>() ?? throw new ProviderProtocolException("The device returned no file content.");
            var bytes = Convert.FromBase64String(result.DataB64);
            // The file grew past one read after the stat. Its digest covers the whole file, so an edit of
            // this prefix would pass the compare-and-swap and replace the file with a truncated copy.
            if (bytes.Length != result.Size)
                return (null, NodeReceipts.Refusal(target.Label, CompanionProtocol.Errors.FileChanged,
                    $"{devicePath} on {target.Label} changed while it was being read. Nothing changed; try again.", Available(book)));
            await output.WriteAsync(bytes, cancellationToken);
            return (result.Sha256, null);
        }
        var created = await CallAsync(target, CompanionProtocol.Methods.ArtifactFromPath, new CompanionArtifactFromPathParams(devicePath), Guid.Empty,
            TimeSpan.FromMilliseconds(CompanionProtocol.RpcTimeoutMaxMs), cancellationToken);
        if (!created.IsOk) return (null, ToReceipt(target, created, book, "file_read"));
        var artifact = created.ResultAs<CompanionArtifactInfo>() ?? throw new ProviderProtocolException("The device returned no artifact.");
        try
        {
            var download = await Router.DownloadArtifactAsync(target.DeviceId!.Value, artifact.ArtifactId, output, cancellationToken);
            // The digest of the verified read, not what the device first announced.
            return download.Outcome.IsOk ? (download.Range?.Sha256 ?? artifact.Sha256, null) : (null, ToReceipt(target, download.Outcome, book, "file_read"));
        }
        finally
        {
            await DeleteArtifactAsync(target, artifact.ArtifactId);
        }
    }

    private async Task DeleteArtifactAsync(NodeTarget target, string artifactId)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(CompanionProtocol.ShutdownDeadlineSeconds));
        try
        {
            await Router.CallAsync(target.DeviceId!.Value, new CompanionCall(CompanionProtocol.Methods.ArtifactDelete,
                new CompanionArtifactDeleteParams(artifactId), RunId: Claim.Id, Origin: _origin), deadline.Token);
        }
        catch (OperationCanceledException)
        {
            // The device expires its artifacts on its own schedule (16.2).
        }
    }

    private async Task<NodeToolOutcome> FileReadAsync(NodeTarget target, NodeToolRequest request, NodeBook book, CancellationToken cancellationToken)
    {
        var arguments = request.ReadFile!;
        var devicePath = await DevicePathAsync(target, arguments.Path, cancellationToken);
        var (stat, failure) = await StatAsync(target, devicePath, book, cancellationToken);
        if (failure is not null) return NodeToolOutcome.Failed(failure);
        if (stat!.Kind == "directory")
            return NodeToolOutcome.Failed(NodeReceipts.Refusal(target.Label, CompanionProtocol.Errors.PathIsDirectory, $"{devicePath} on {target.Label} is a directory; use file_list.", Available(book)));
        if (stat.Size > MaxLocalCopyBytes)
            return NodeToolOutcome.Failed(NodeReceipts.Refusal(target.Label, CompanionProtocol.Errors.FileTooLarge,
                $"{devicePath} on {target.Label} is {stat.Size} bytes, over the {MaxLocalCopyBytes}-byte limit of file_read on a device. Use exec to read part of it, or node_copy to bring it to Harness.", Available(book)));
        var scratch = Service.NewScratchDirectory(Claim.OwnerUserId);
        try
        {
            var name = DevicePaths.BaseName(devicePath);
            var (_, fetchFailure) = await FetchAsync(target, devicePath, stat.Size, Path.Combine(scratch, name), book, cancellationToken);
            if (fetchFailure is not null) return NodeToolOutcome.Failed(fetchFailure);
            var result = await FileTools.ReadAsync(arguments with { Path = name }, scratch, cancellationToken);
            return Render(FileTools.ProviderContent(result with { Path = devicePath }), target, result.Outcome == "success", result.Error ?? result.Code);
        }
        finally { DeleteScratch(scratch); }
    }

    private async Task<NodeToolOutcome> FileEditAsync(NodeTarget target, NodeToolRequest request, NodeBook book, CancellationToken cancellationToken)
    {
        var arguments = request.EditFile!;
        var devicePath = await DevicePathAsync(target, arguments.Path, cancellationToken);
        var (stat, failure) = await StatAsync(target, devicePath, book, cancellationToken);
        if (failure is not null) return NodeToolOutcome.Failed(failure);
        if (stat!.Size > FileTools.MaxMutationFileBytes)
            return NodeToolOutcome.Failed(NodeReceipts.Refusal(target.Label, CompanionProtocol.Errors.FileTooLarge,
                $"{devicePath} is {stat.Size} bytes, over the {FileTools.MaxMutationFileBytes}-byte file_edit limit. Nothing changed.", Available(book)));
        var scratch = Service.NewScratchDirectory(Claim.OwnerUserId);
        try
        {
            var name = DevicePaths.BaseName(devicePath);
            var local = Path.Combine(scratch, name);
            var (digest, fetchFailure) = await FetchAsync(target, devicePath, stat.Size, local, book, cancellationToken);
            if (fetchFailure is not null) return NodeToolOutcome.Failed(fetchFailure);
            var result = await FileTools.EditAsync(arguments with { Path = name }, scratch, cancellationToken);
            if (result.Outcome != "success" || !result.Changed)
                return Render(FileTools.ProviderContent(result with { Path = devicePath }), target, result.Outcome is "success" or "noop", result.Error ?? result.Code);
            // Hash-checked: another writer since the read makes this a conflict, not a lost update.
            var pushed = await PushAsync(target, devicePath, await File.ReadAllBytesAsync(local, cancellationToken), digest, false, request, book, cancellationToken);
            if (pushed is not null) return NodeToolOutcome.Failed(pushed);
            return Render(FileTools.ProviderContent(result with { Path = devicePath }), target, true, null);
        }
        finally { DeleteScratch(scratch); }
    }

    private async Task<NodeToolOutcome> FileCreateAsync(NodeTarget target, NodeToolRequest request, NodeBook book, CancellationToken cancellationToken)
    {
        var arguments = request.CreateFile!;
        var devicePath = await DevicePathAsync(target, arguments.Path, cancellationToken);
        var bytes = Encoding.UTF8.GetBytes(arguments.Content);
        var pushed = await PushAsync(target, devicePath, bytes, arguments.ExpectedSha256, arguments.ExpectedSha256 is null, request, book, cancellationToken);
        if (pushed is not null) return NodeToolOutcome.Failed(pushed);
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var result = new FileTools.CreateFileResult("success", "ok", devicePath, arguments.ExpectedSha256, null,
            arguments.ExpectedSha256 is null ? "create" : "replace", bytes.Length, digest, null);
        return Render(FileTools.ProviderContent(result), target, true, null);
    }

    /// <summary>
    /// Where a write may create the folders its path misses: <paramref name="Approved"/>, the approved folder the destination
    /// lies in, or null. The companion creates nothing outside it. <paramref name="All"/> is every approved folder.
    /// </summary>
    internal sealed record WriteFolders(string? Approved, IReadOnlyList<string> All);

    private async Task<WriteFolders> WriteFoldersAsync(NodeTarget target, string devicePath, CancellationToken cancellationToken)
    {
        var device = target.DeviceId!.Value;
        var all = await DeviceApprovedFolders.ForCallAsync(Service.ConnectionString, Claim.OwnerUserId, Claim.ConversationId, device, cancellationToken);
        return new(Router.GetPresence(device) is { } presence
            ? all.Where(folder => DeviceActionPolicy.IsWithin(presence.Os, devicePath, folder)).MinBy(folder => folder.Length) : null, all);
    }

    // The device's refusal names the missing folder; this adds what to do about it. With expected_sha256 the file itself is
    // what is missing.
    internal static NodeReceipt MissingFolderRefusal(NodeReceipt receipt, string? expectedSha256, WriteFolders folders)
    {
        if (receipt.Code != CompanionProtocol.Errors.PathNotFound || expectedSha256 is not null) return receipt;
        var hint = folders.Approved is { } approved ? $"The device could not create it in the approved folder {approved}: create it with exec, then retry."
            : folders.All.Count == 0 ? "Create it with exec first."
            : $"Create it with exec first, or write into an approved folder ({string.Join(", ", folders.All.Order(StringComparer.Ordinal).Take(4))}), where missing folders are created.";
        return receipt with { Error = $"{receipt.Error} Nothing was written. {hint}" };
    }

    private async Task<NodeReceipt?> PushAsync(NodeTarget target, string devicePath, byte[] content, string? expectedSha256, bool createOnly, NodeToolRequest request, NodeBook book, CancellationToken cancellationToken)
    {
        var folders = await WriteFoldersAsync(target, devicePath, cancellationToken);
        if (content.Length <= DirectWriteBytes)
        {
            var written = await CallAsync(target, CompanionProtocol.Methods.FileWrite,
                new CompanionWriteParams(devicePath, Convert.ToBase64String(content), expectedSha256, createOnly ? true : null, folders.Approved), request.ExecutionId, null, cancellationToken);
            return written.IsOk ? null : MissingFolderRefusal(ToReceipt(target, written, book, "file_write"), expectedSha256, folders);
        }
        using var stream = new MemoryStream(content, writable: false);
        var digest = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var uploaded = await UploadAsync(target, devicePath, stream, content.Length, digest, expectedSha256, folders.Approved, cancellationToken);
        return uploaded.IsOk ? null : MissingFolderRefusal(ToReceipt(target, uploaded, book, "file_write"), expectedSha256, folders);
    }

    private async Task<NodeToolOutcome> FileListAsync(NodeTarget target, NodeToolRequest request, NodeBook book, CancellationToken cancellationToken)
    {
        var arguments = request.FileList!;
        var devicePath = await DevicePathAsync(target, arguments.Path == "." ? "" : arguments.Path, cancellationToken);
        // Filtered here: asking for more than the limit keeps a filter from hiding later matches.
        var listed = await CallAsync(target, CompanionProtocol.Methods.FileList,
            new CompanionListParams(devicePath, (int)CompanionProtocol.FileListEntriesMax, arguments.Recursive), Guid.Empty, TimeSpan.FromSeconds(30), cancellationToken);
        if (!listed.IsOk) return NodeToolOutcome.Failed(ToReceipt(target, listed, book, "file_list"));
        var result = listed.ResultAs<CompanionListResult>() ?? throw new ProviderProtocolException("The device returned no listing.");
        var separators = new[] { '/', '\\' };
        var prefix = devicePath.TrimEnd(separators).Length + 1;
        var entries = new List<FileTools.ListFileEntry>();
        var repositories = new HashSet<string>(StringComparer.Ordinal);
        var truncated = result.Truncated;
        foreach (var entry in result.Entries)
        {
            var relative = entry.Path.Length > prefix ? entry.Path[prefix..] : entry.Path;
            var segments = relative.Split(separators);
            if (!arguments.IncludeHidden && segments.Any(segment => segment.StartsWith('.'))) continue;
            // As on Harness: a .git directory is listed, and its contents only when it is the path itself.
            var git = Array.IndexOf(segments, ".git");
            if (git >= 0 && git < segments.Length - 1)
            {
                repositories.Add(string.Join('/', segments[..git]));
                continue;
            }
            if (arguments.Glob is { } glob && !FileSystemName.MatchesSimpleExpression(glob, relative.Replace('\\', '/'), ignoreCase: false)) continue;
            if (entries.Count == arguments.Limit) { truncated = true; break; }
            entries.Add(new(entry.Path, entry.Kind, entry.Kind == "file" ? entry.Size : null));
        }
        var receipt = new FileTools.ListFileResult("success", truncated ? "truncated" : "ok", devicePath, entries, truncated, arguments.Limit, result.Entries.Count, 0, null,
            FileTools.RuntimeContentsNote(repositories.Count));
        return Render(FileTools.ProviderContent(receipt), target, true, null);
    }

    private async Task<NodeToolOutcome> FileSearchAsync(NodeTarget target, NodeToolRequest request, NodeBook book, CancellationToken cancellationToken)
    {
        var arguments = request.FileSearch!;
        var devicePath = await DevicePathAsync(target, arguments.Path == "." ? "" : arguments.Path, cancellationToken);
        var pattern = arguments.Regex ? arguments.Query : Regex.Escape(arguments.Query);
        if (!arguments.CaseSensitive) pattern = "(?i)" + pattern;
        var searched = await CallAsync(target, CompanionProtocol.Methods.FileSearch,
            new CompanionSearchParams(devicePath, pattern, true, arguments.Glob, Math.Min(arguments.Limit * 4, (int)CompanionProtocol.FileSearchMatchesMax)), Guid.Empty, TimeSpan.FromSeconds(60), cancellationToken);
        if (!searched.IsOk) return NodeToolOutcome.Failed(ToReceipt(target, searched, book, "file_search"));
        var result = searched.ResultAs<CompanionSearchResult>() ?? throw new ProviderProtocolException("The device returned no search result.");
        var separators = new[] { '/', '\\' };
        var prefix = devicePath.TrimEnd(separators).Length + 1;
        var matches = new List<FileTools.SearchFileMatch>();
        var truncated = result.Truncated;
        foreach (var match in result.Matches)
        {
            // A file searched on its own is explicit, wherever it lies.
            var relative = match.Path.Length > prefix ? match.Path[prefix..] : "";
            if (!arguments.IncludeHidden && relative.Split(separators).Any(segment => segment.StartsWith('.'))) continue;
            if (matches.Count == arguments.Limit) { truncated = true; break; }
            matches.Add(new(match.Path, checked((int)match.Line), match.Text));
        }
        var receipt = new FileTools.SearchFileResult("success", truncated ? "truncated" : "ok", devicePath, arguments.Query, arguments.Glob, arguments.Regex,
            arguments.CaseSensitive, arguments.IncludeHidden, matches, truncated, arguments.Limit, 0, 0, 0,
            arguments.IncludeIgnored ? null : "On a device, .gitignore rules are not applied; a large tree may report truncation early.", null, IncludeIgnored: true);
        return Render(FileTools.ProviderContent(receipt), target, true, null);
    }

    private static NodeToolOutcome Render(string content, NodeTarget target, bool success, string? error) =>
        new(new(NodeReceipts.WithNode(content, target.Label), success), success ? null : error);

    private static void DeleteScratch(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The retention service removes abandoned transfer directories; nothing here is authoritative.
        }
    }
}

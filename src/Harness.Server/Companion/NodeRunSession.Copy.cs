using System.Security.Cryptography;

// node_copy (specification 17.1): one file between two nodes, through artifacts, within device artifact
// and storage limits. Harness-side paths are ordinary workspace paths, confined the same way.
internal sealed partial class NodeRunSession
{
    private async Task<NodeToolOutcome> CopyAsync(NodeCopyPlan plan, NodeBook book, NodeToolRequest request, CancellationToken cancellationToken)
    {
        foreach (var side in new[] { plan.From, plan.To })
            if (side.IsDevice && Preflight(side, book, "artifact") is { } refused) return NodeToolOutcome.Failed(refused);
        var scratch = Service.NewScratchDirectory(Claim.OwnerUserId);
        try
        {
            var local = Path.Combine(scratch, "payload");
            string digest;
            long size;
            if (plan.From.IsDevice)
            {
                var devicePath = await DevicePathAsync(plan.From, plan.FromPath, cancellationToken);
                var created = await CallAsync(plan.From, CompanionProtocol.Methods.ArtifactFromPath, new CompanionArtifactFromPathParams(devicePath),
                    Guid.Empty, TimeSpan.FromMilliseconds(CompanionProtocol.RpcTimeoutMaxMs), cancellationToken);
                if (!created.IsOk) return NodeToolOutcome.Failed(ToReceipt(plan.From, created, book, "node_copy"));
                var artifact = created.ResultAs<CompanionArtifactInfo>() ?? throw new ProviderProtocolException("The device returned no artifact.");
                try
                {
                    await using var output = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81_920, useAsync: true);
                    var download = await Router.DownloadArtifactAsync(plan.From.DeviceId!.Value, artifact.ArtifactId, output, cancellationToken);
                    if (!download.Outcome.IsOk) return NodeToolOutcome.Failed(ToReceipt(plan.From, download.Outcome, book, "node_copy"));
                    // What was read and verified, not what the device first announced.
                    digest = download.Range?.Sha256 ?? artifact.Sha256;
                    size = download.BytesWritten;
                }
                finally { await DeleteArtifactAsync(plan.From, artifact.ArtifactId); }
            }
            else
            {
                await using var input = WorkspaceFileSystem.OpenFileForRead(WorkspacePathNormalization.Normalize(plan.FromPath, request.Workspace, out _), request.Workspace);
                await using var output = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81_920, useAsync: true);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[256 * 1024];
                size = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    size += read;
                    if (size > CompanionProtocol.ArtifactStorageBytes)
                        return NodeToolOutcome.Failed(NodeReceipts.Refusal(plan.To.Label, CompanionProtocol.Errors.StorageLimit,
                            $"{plan.FromPath} is over the {CompanionProtocol.ArtifactStorageBytes}-byte limit of node_copy. Nothing was copied.", Available(book)));
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }

            string destination;
            if (plan.To.IsDevice)
            {
                destination = await DevicePathAsync(plan.To, plan.ToPath, cancellationToken);
                await using var input = File.OpenRead(local);
                var folders = await WriteFoldersAsync(plan.To, destination, cancellationToken);
                var uploaded = await UploadAsync(plan.To, destination, input, size, digest, plan.ExpectedSha256, folders.Approved, cancellationToken);
                if (!uploaded.IsOk)
                    return NodeToolOutcome.Failed(UploadRefusal(plan, uploaded,
                        MissingFolderRefusal(ToReceipt(plan.To, uploaded, book, "node_copy"), plan.ExpectedSha256, folders)));
            }
            else
            {
                destination = WorkspacePathNormalization.Normalize(plan.ToPath, request.Workspace, out _);
                if (await PublishToWorkspaceAsync(local, destination, plan.ExpectedSha256, request.Workspace, cancellationToken) is { } conflict)
                    return NodeToolOutcome.Failed(NodeReceipts.Refusal(NodeTarget.HarnessName, CompanionProtocol.Errors.FileChanged, conflict, Available(book)));
            }
            return NodeToolOutcome.Succeeded(ModelInputJson.SerializeWithoutNulls(new
            {
                status = "copied",
                from_node = plan.From.Label,
                from_path = plan.FromPath,
                to_node = plan.To.Label,
                to_path = destination,
                node = plan.DeviceLabel,
                byte_length = size,
                sha256 = digest
            }));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return NodeToolOutcome.Failed(NodeReceipts.Refusal(NodeTarget.HarnessName, CompanionProtocol.Errors.FileIoError,
                $"node_copy could not read or write on Harness: {TextBounds.BoundDiagnostic(exception.Message, 400)}. Nothing is at the destination unless a later check says so.", Available(book)));
        }
        finally { DeleteScratch(scratch); }
    }

    // A publish whose answer was lost with its connection: the device journals it, so this asks again once it is back
    // (13.3). A transfer is never sent twice: it has one ID, and a new one finds the file and its precondition.
    private async Task<CompanionCallOutcome> UploadAsync(
        NodeTarget target, string devicePath, Stream content, long size, string digest, string? expectedSha256, string? createUnder,
        CancellationToken cancellationToken)
    {
        var device = target.DeviceId!.Value;
        var uploaded = await Router.UploadArtifactAsync(device, devicePath, content, size, digest, expectedSha256, createUnder, cancellationToken);
        return uploaded.Status == "unknown"
            ? await Service.Calls.ReconcileAsync(device, uploaded.CallId, uploaded, Service.Time.GetUtcNow() + Service.Options.ReconnectGrace, cancellationToken)
            : uploaded;
    }

    // A device refuses an existing destination without expected_sha256. Like the Harness-side refusal, this says how to
    // replace it: with the digest a companion reports (ErrorBody.current_sha256), or, from an older companion or for a
    // file too large to hash on refusal, where to read it. The device's digest is only quoted once it is a well-formed one.
    internal static NodeReceipt UploadRefusal(NodeCopyPlan plan, CompanionCallOutcome outcome, NodeReceipt receipt)
    {
        // file_changed without expected_sha256 is also a dangling symbolic link, which no digest replaces; a companion
        // without current_sha256 is told apart by its create-only message (files.rs check_preconditions).
        if (plan.ExpectedSha256 is not null || outcome.Error?.Code != CompanionProtocol.Errors.FileChanged
            || outcome.Error.CurrentSha256 is null && !outcome.Error.Message.EndsWith(" already exists.", StringComparison.Ordinal)) return receipt;
        var digest = outcome.Error.CurrentSha256;
        var hint = digest is { Length: 64 } && digest.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f')
            ? $" Nothing was copied. Pass expected_sha256 {digest} to replace it."
            : $" Nothing was copied. To replace it, pass expected_sha256 with its current SHA-256 (file_read on {plan.To.Label} shows metadata.sha256).";
        return receipt with { Error = receipt.Error + hint };
    }

    // Atomic within the workspace, without following links. An existing file is replaced only against
    // its expected digest, matching file.write on a device, and only while it is still the file that was
    // hashed: its identity (device, inode, size, modification and change times) is read before the hash
    // and again just before the rename, so a command that replaced or wrote it meanwhile gets a conflict
    // instead of losing its write. That re-check costs one statx where a second hash would read up to the
    // whole copy limit again; the window left is the rename's own microseconds, and on a share a write its server does
    // not report yet (docs/execution.md). The bytes are prepared in
    // the workspace's publication staging (WorkspaceFileSystem.OpenPublicationStaging), which no workspace
    // writer can reach, so the published file is exactly the copy the receipt reports. beforePublish is a
    // test seam.
    internal static async Task<string?> PublishToWorkspaceAsync(string local, string relativePath, string? expectedSha256, string workspace,
        CancellationToken cancellationToken, Func<Task>? beforePublish = null)
    {
        if (Path.IsPathFullyQualified(relativePath)) return WorkspacePathNormalization.OutsideWorkspaceMessage(workspace);
        using var parent = WorkspaceFileSystem.OpenParent(workspace, relativePath, createParents: true);
        string? current = null;
        WorkspaceFileSystem.EntryIdentity? hashed = null;
        try
        {
            await using var existing = WorkspaceFileSystem.OpenFileForRead(relativePath, workspace);
            hashed = WorkspaceFileSystem.Identity(existing);
            current = Convert.ToHexString(await SHA256.HashDataAsync(existing, cancellationToken)).ToLowerInvariant();
        }
        catch (IOException exception) when (WorkspaceFileSystem.IsMissingPath(exception)) { }
        if (current is not null && expectedSha256 is null)
            return $"{relativePath} already exists on Harness; nothing was copied. Pass expected_sha256 {current} to replace it.";
        if (expectedSha256 is not null && current != expectedSha256)
            return $"{relativePath} on Harness has digest {current ?? "(absent)"}, not expected_sha256; nothing was copied.";
        using var staging = WorkspaceFileSystem.OpenPublicationStaging(workspace);
        var temporary = WorkspaceFileSystem.NewStagingName();
        Exception? failure = null;
        var published = false;
        try
        {
            await using (var output = staging.CreateNewFile(temporary, bufferSize: 256 * 1024))
            {
                await using (var input = File.OpenRead(local))
                    await input.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
                if (current is not null)
                {
                    await using var replaced = parent.OpenFileForRead();
                    WorkspaceFileSystem.DirectoryHandle.PreserveMode(replaced, output);
                }
            }
            if (beforePublish is not null) await beforePublish();
            if (hashed is not null && parent.Identity() != hashed)
                return $"{relativePath} changed on Harness while it was being copied; its newer content was kept and nothing was copied.";
            // Replaces only what was checked above: a file that appeared since is a conflict, not a casualty.
            try { parent.PublishFrom(staging, temporary, overwrite: current is not null); }
            catch (IOException exception) when (current is null && WorkspaceFileSystem.IsAlreadyExists(exception))
            {
                failure = exception;
                return $"{relativePath} appeared on Harness while it was being copied; nothing was copied.";
            }
            published = true;
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            WorkspaceFileSystem.CleanupTemporaryFile(staging, temporary, failure, published);
        }
        return null;
    }
}

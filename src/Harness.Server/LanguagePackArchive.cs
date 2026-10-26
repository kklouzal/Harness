// Pack trees live on the Linux tools volume; their Unix modes are part of the layout contract.
#pragma warning disable CA1416
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

internal sealed class LanguagePackInstallException(string code, string message, Exception? inner = null)
    : IOException(message, inner)
{
    internal string Code { get; } = code;
}

/// <summary>
/// Bounded HTTPS download of one pinned artifact. The response is streamed to a new file while
/// its byte count and sha256 are checked; more bytes than declared, a different length or a
/// different digest fails without leaving the file behind. Redirects are followed manually (at
/// most five) and every hop must stay on https.
/// </summary>
internal sealed class LanguagePackDownloader(HttpMessageInvoker transport, TimeProvider? timeProvider = null)
{
    internal const int MaximumRedirects = 5;
    internal static readonly TimeSpan ReadInactivityTimeout = TimeSpan.FromSeconds(60);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>Overall deadline: 60 s plus the time at 512 KiB/s, at most 45 minutes.</summary>
    internal static TimeSpan Deadline(long bytes) =>
        TimeSpan.FromSeconds(Math.Min(2_700, 60 + bytes / (512 * 1024)));

    internal static HttpMessageInvoker CreateTransport() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }, disposeHandler: true);

    internal async Task DownloadAsync(LanguagePackArtifact artifact, string destination, Action<long> progress,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline(artifact.Bytes));
        try
        {
            await DownloadCoreAsync(artifact, destination, progress, deadline.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            TryDelete(destination);
            throw new LanguagePackInstallException("download_timeout",
                $"Download of {artifact.Url} did not finish within its {Deadline(artifact.Bytes).TotalMinutes:0} minute deadline or stalled for {ReadInactivityTimeout.TotalSeconds:0} s.", exception);
        }
        catch
        {
            TryDelete(destination);
            throw;
        }
    }

    private async Task DownloadCoreAsync(LanguagePackArtifact artifact, string destination, Action<long> progress,
        CancellationToken token)
    {
        var uri = new Uri(artifact.Url);
        HttpResponseMessage? response = null;
        try
        {
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.UserAgent.ParseAdd("Harness-language-packs/1");
                response = await transport.SendAsync(request, token);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    if (hop >= MaximumRedirects)
                        throw new LanguagePackInstallException("download_failed", $"Download of {artifact.Url} exceeded {MaximumRedirects} redirects.");
                    var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    if (next.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(next.UserInfo))
                        throw new LanguagePackInstallException("download_failed", $"Download of {artifact.Url} redirected to a non-https location; nothing was installed.");
                    response.Dispose();
                    response = null;
                    uri = next;
                    continue;
                }
                break;
            }
            if (response.StatusCode != HttpStatusCode.OK)
                throw new LanguagePackInstallException("download_failed", $"Download of {artifact.Url} returned HTTP {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength is { } length && length != artifact.Bytes)
                throw new LanguagePackInstallException("size_mismatch",
                    $"Download of {artifact.Url} announced {length} bytes; the pinned artifact has {artifact.Bytes}.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var file = new FileStream(destination, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 0,
                Options = FileOptions.Asynchronous
            }))
            {
                var buffer = new byte[81_920];
                while (true)
                {
                    using var inactivity = CancellationTokenSource.CreateLinkedTokenSource(token);
                    inactivity.CancelAfter(ReadInactivityTimeout);
                    var read = await source.ReadAsync(buffer, inactivity.Token);
                    if (read == 0) break;
                    total += read;
                    if (total > artifact.Bytes)
                        throw new LanguagePackInstallException("size_mismatch",
                            $"Download of {artifact.Url} exceeded the pinned {artifact.Bytes} bytes; nothing was installed.");
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                    progress(read);
                }
                await file.FlushAsync(token);
                file.Flush(flushToDisk: true);
            }
            if (total != artifact.Bytes)
                throw new LanguagePackInstallException("size_mismatch",
                    $"Download of {artifact.Url} ended after {total} bytes; the pinned artifact has {artifact.Bytes}.");
            var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(digest, artifact.Sha256, StringComparison.Ordinal))
                throw new LanguagePackInstallException("sha256_mismatch",
                    $"Download of {artifact.Url} has sha256 {digest}; the pinned digest is {artifact.Sha256}. Nothing was installed.");
        }
        finally
        {
            response?.Dispose();
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* The staging directory removal reports a persistent failure. */ }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Safe extraction of a verified zip or tar.gz artifact into a new directory. Every entry name is
/// normalized and must be a safe relative path below <c>strip_prefix</c>; absolute paths, <c>..</c>
/// segments, backslashes, duplicates, symbolic and hard links, device files and FIFOs are refused,
/// and the entry count and the bytes actually written are bounded by the manifest. Files get mode
/// 0644, or 0755 when the archive marks them executable or the manifest lists them; directories
/// get 0755. Archive ownership, setuid/setgid/sticky bits and timestamps are not applied. No link is
/// ever created, so no write can pass through one.
/// </summary>
internal static class LanguagePackArchive
{
    private const int MaximumEntryPathBytes = 1024;
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
    private const UnixFileMode FileMode644 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode ExecutableMode = DirectoryMode;

    internal static void Extract(string archivePath, LanguagePackComponent component, string destination,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination, DirectoryMode);
        var state = new ExtractionState(component, destination);
        using (var archive = File.OpenRead(archivePath))
        {
            if (component.Artifact.Archive == LanguagePackArchiveKind.Zip) ExtractZip(archive, state, cancellationToken);
            else ExtractTar(archive, state, cancellationToken);
        }
        foreach (var executable in component.Executables)
        {
            var path = Path.Combine(destination, executable);
            var info = new FileInfo(path);
            if (!state.Files.Contains(executable) || !info.Exists || info.LinkTarget is not null)
                throw new LanguagePackInstallException("invalid_archive",
                    $"Component {component.Id} does not contain its declared executable {executable}.");
            File.SetUnixFileMode(path, ExecutableMode);
        }
    }

    private static void ExtractZip(Stream archive, ExtractionState state, CancellationToken cancellationToken)
    {
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
            var type = unixMode & 0xF000;
            var directory = entry.FullName.EndsWith('/');
            if (type is not (0 or 0x8000 or 0x4000) || type == 0x4000 && !directory)
                throw Refused(state, entry.FullName, "is a link, device or other non-regular entry");
            var relative = state.Admit(entry.FullName, directory);
            if (relative is null) continue;
            if (directory) state.CreateDirectory(relative);
            else
            {
                using var data = entry.Open();
                state.WriteFile(relative, data, (unixMode & 0x49) != 0, cancellationToken);
            }
        }
    }

    private static void ExtractTar(Stream archive, ExtractionState state, CancellationToken cancellationToken)
    {
        using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        using var tar = new TarReader(gzip, leaveOpen: true);
        while (tar.GetNextEntry(copyData: false) is { } entry)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (entry.EntryType)
            {
                case TarEntryType.GlobalExtendedAttributes:
                    continue;
                case TarEntryType.Directory:
                    if (state.Admit(entry.Name, directory: true) is { } directoryPath) state.CreateDirectory(directoryPath);
                    continue;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    if (state.Admit(entry.Name, directory: false) is not { } filePath) continue;
                    using (var data = entry.DataStream ?? Stream.Null)
                        state.WriteFile(filePath, data,
                            (entry.Mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0,
                            cancellationToken);
                    continue;
                default:
                    throw Refused(state, entry.Name, $"has unsupported type {entry.EntryType} (links, devices and FIFOs are refused)");
            }
        }
    }

    private static LanguagePackInstallException Refused(ExtractionState state, string name, string problem) =>
        new("invalid_archive", $"Component {state.Component.Id} archive entry '{Bounded(name)}' {problem}; nothing was installed.");

    private static string Bounded(string value) => TextBounds.BoundDiagnostic(value, 200);

    private sealed class ExtractionState(LanguagePackComponent component, string destination)
    {
        private readonly HashSet<string> _directories = new(StringComparer.Ordinal);
        private int _entries;
        private long _bytes;

        internal LanguagePackComponent Component { get; } = component;
        internal HashSet<string> Files { get; } = new(StringComparer.Ordinal);

        /// <summary>Validates one entry name; returns its destination-relative path, or null for the prefix itself.</summary>
        internal string? Admit(string name, bool directory)
        {
            if (++_entries > Component.Artifact.MaximumEntries)
                throw new LanguagePackInstallException("invalid_archive",
                    $"Component {Component.Id} archive has more than {Component.Artifact.MaximumEntries} entries; nothing was installed.");
            if (System.Text.Encoding.UTF8.GetByteCount(name) > MaximumEntryPathBytes || name.Contains('\\') || name.Contains('\0'))
                throw Refused(this, name, "has an unsupported name");
            var normalized = name;
            while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
            if (normalized is "" or "." || directory && normalized == "./") return null;
            if (directory) normalized = normalized.TrimEnd('/');
            if (normalized.StartsWith('/'))
                throw Refused(this, name, "is an absolute path");
            var prefix = Component.Artifact.StripPrefix;
            if (prefix.Length > 0)
            {
                if (directory && (normalized + "/") == prefix) return null;
                if (directory && prefix.StartsWith(normalized + "/", StringComparison.Ordinal)) return null;
                if (!normalized.StartsWith(prefix, StringComparison.Ordinal))
                    throw Refused(this, name, $"is outside the declared prefix '{prefix}'");
                normalized = normalized[prefix.Length..];
            }
            if (!IsSafeEntryPath(normalized))
                throw Refused(this, name, "is not a safe relative path");
            return normalized;
        }

        internal void CreateDirectory(string relative)
        {
            if (Files.Contains(relative))
                throw Refused(this, relative, "is both a file and a directory");
            EnsureParents(relative);
            if (_directories.Add(relative)) Directory.CreateDirectory(Path.Combine(destination, relative), DirectoryMode);
        }

        internal void WriteFile(string relative, Stream data, bool executable, CancellationToken cancellationToken)
        {
            if (!Files.Add(relative) || _directories.Contains(relative))
                throw Refused(this, relative, "is duplicated");
            EnsureParents(relative);
            var path = Path.Combine(destination, relative);
            using (var output = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = executable ? ExecutableMode : FileMode644
            }))
            {
                var buffer = new byte[81_920];
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = data.Read(buffer);
                    if (read == 0) break;
                    _bytes += read;
                    if (_bytes > Component.Artifact.MaximumUnpackedBytes)
                        throw new LanguagePackInstallException("invalid_archive",
                            $"Component {Component.Id} unpacks to more than {Component.Artifact.MaximumUnpackedBytes} bytes; nothing was installed.");
                    output.Write(buffer, 0, read);
                }
            }
            // The create mode is filtered by the process umask; apply the exact mode.
            File.SetUnixFileMode(path, executable ? ExecutableMode : FileMode644);
        }

        private void EnsureParents(string relative)
        {
            var slash = relative.LastIndexOf('/');
            if (slash < 0) return;
            var parent = relative[..slash];
            if (_directories.Contains(parent)) return;
            if (Files.Contains(parent)) throw Refused(this, relative, "is beneath a file");
            EnsureParents(parent);
            _directories.Add(parent);
            Directory.CreateDirectory(Path.Combine(destination, parent), DirectoryMode);
        }
    }

    internal static bool IsSafeEntryPath(string value) =>
        value.Length > 0 && value[0] != '/' && !value.EndsWith('/') && TextBounds.IsPersistable(value)
        && !value.Any(char.IsControl)
        && value.Split('/').All(segment => segment.Length is > 0 and <= 255 && segment is not ("." or ".."));
}

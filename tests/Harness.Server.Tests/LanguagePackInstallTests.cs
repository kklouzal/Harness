// Pack trees and their Unix modes are a Linux tools-volume contract.
#pragma warning disable CA1416
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class LanguagePackInstallTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("harness-pack-install-");

    public void Dispose()
    {
        try { _directory.Delete(recursive: true); }
        catch (IOException) { }
    }

    private static LanguagePackComponent Component(LanguagePackArchiveKind kind, byte[] archive, string prefix = "",
        long maximumBytes = 1_000_000, int maximumEntries = 100, params string[] executables) =>
        new("server", "Server", "1", "MIT", "https://example.invalid/l",
            new LanguagePackArtifact("https://example.invalid/server", archive.Length, Sha(archive), kind, prefix, maximumBytes, maximumEntries),
            executables);

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static byte[] Tar(Action<TarWriter> write)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
            write(tar);
        return output.ToArray();
    }

    internal static void File(TarWriter tar, string name, string content, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)), Mode = mode };
        tar.WriteEntry(entry);
    }

    private static byte[] Zip(Action<ZipArchive> write)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true)) write(zip);
        return output.ToArray();
    }

    private string Extract(LanguagePackComponent component, byte[] archive)
    {
        var source = Path.Combine(_directory.FullName, Guid.NewGuid().ToString("N"));
        System.IO.File.WriteAllBytes(source, archive);
        var destination = Path.Combine(_directory.FullName, "out-" + Guid.NewGuid().ToString("N"));
        LanguagePackArchive.Extract(source, component, destination, CancellationToken.None);
        return destination;
    }

    [Fact]
    public void TarExtractionStripsThePrefixAndAppliesOnlyExecutableBits()
    {
        var archive = Tar(tar =>
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "package/"));
            File(tar, "package/bin/tool", "#!/bin/sh\n", UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.SetUser);
            File(tar, "./package/lib/data.txt", "data", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite);
        });
        var output = Extract(Component(LanguagePackArchiveKind.TarGzip, archive, "package/", executables: "bin/tool"), archive);
        Assert.Equal("data", System.IO.File.ReadAllText(Path.Combine(output, "lib/data.txt")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
            | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
            System.IO.File.GetUnixFileMode(Path.Combine(output, "bin/tool")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            System.IO.File.GetUnixFileMode(Path.Combine(output, "lib/data.txt")));
    }

    [Fact]
    public void ZipExtractionWorksAndRequiresDeclaredExecutables()
    {
        var archive = Zip(zip =>
        {
            var entry = zip.CreateEntry("clangd_1/bin/clangd");
            entry.ExternalAttributes = unchecked((int)(0x81EDu << 16));
            using var stream = entry.Open();
            stream.Write("ELF"u8);
        });
        var output = Extract(Component(LanguagePackArchiveKind.Zip, archive, "clangd_1/", executables: "bin/clangd"), archive);
        Assert.True(System.IO.File.Exists(Path.Combine(output, "bin/clangd")));
        var failure = Assert.Throws<LanguagePackInstallException>(() =>
            Extract(Component(LanguagePackArchiveKind.Zip, archive, "clangd_1/", executables: "bin/missing"), archive));
        Assert.Contains("declared executable bin/missing", failure.Message);
    }

    public static IEnumerable<object[]> HostileTars()
    {
        (string Name, Action<TarWriter> Write, string Problem)[] cases =
        [
            ("traversal", tar => File(tar, "../escape", "x"), "not a safe relative path"),
            ("nested traversal", tar => File(tar, "a/../../escape", "x"), "not a safe relative path"),
            ("absolute", tar => File(tar, "/etc/escape", "x"), "absolute path"),
            ("backslash", tar => File(tar, "a\\b", "x"), "unsupported name"),
            ("symlink", tar => tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "/etc/passwd" }), "SymbolicLink"),
            ("relative symlink", tar => tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "x" }), "SymbolicLink"),
            ("hard link", tar => tar.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "link") { LinkName = "x" }), "HardLink"),
            ("character device", tar => tar.WriteEntry(new PaxTarEntry(TarEntryType.CharacterDevice, "null") { DeviceMajor = 1, DeviceMinor = 3 }), "CharacterDevice"),
            ("fifo", tar => tar.WriteEntry(new PaxTarEntry(TarEntryType.Fifo, "pipe")), "Fifo"),
            ("duplicate", tar => { File(tar, "a", "1"); File(tar, "a", "2"); }, "duplicated"),
            ("file then directory", tar => { File(tar, "a", "1"); File(tar, "a/b", "2"); }, "beneath a file"),
            ("oversize", tar => File(tar, "big", new string('x', 2_000)), "unpacks to more than 1000 bytes"),
            ("too many entries", tar => { for (var index = 0; index < 6; index++) File(tar, $"f{index}", "x"); }, "more than 5 entries"),
            ("outside prefix", tar => File(tar, "other/file", "x"), "outside the declared prefix")
        ];
        return cases.Select(item => new object[] { item.Name, item.Write, item.Problem });
    }

    [Theory]
    [MemberData(nameof(HostileTars))]
    public void HostileTarEntriesAreRefusedBeforeAnythingEscapes(string name, Action<TarWriter> write, string problem)
    {
        var archive = Tar(write);
        var component = Component(LanguagePackArchiveKind.TarGzip, archive, name == "outside prefix" ? "package/" : "",
            maximumBytes: 1_000, maximumEntries: 5);
        var failure = Assert.Throws<LanguagePackInstallException>(() => Extract(component, archive));
        Assert.Equal("invalid_archive", failure.Code);
        Assert.Contains(problem, failure.Message);
        Assert.False(System.IO.File.Exists(Path.Combine(_directory.FullName, "escape")));
    }

    [Theory]
    [InlineData(0xA1FFu, "link")]
    [InlineData(0x21B6u, "device")]
    public void ZipLinksAndDevicesAreRefused(uint type, string name)
    {
        var archive = Zip(zip =>
        {
            var entry = zip.CreateEntry(name);
            entry.ExternalAttributes = unchecked((int)(type << 16));
            using var stream = entry.Open();
            stream.Write("/etc/passwd"u8);
        });
        var failure = Assert.Throws<LanguagePackInstallException>(() => Extract(Component(LanguagePackArchiveKind.Zip, archive), archive));
        Assert.Contains("link, device or other non-regular entry", failure.Message);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Bytes(byte[] bytes, bool announceLength = true)
    {
        var content = new StreamContent(new MemoryStream(bytes));
        if (announceLength) content.Headers.ContentLength = bytes.Length;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private async Task<LanguagePackInstallException?> DownloadAsync(LanguagePackArtifact artifact, FakeHandler handler)
    {
        var destination = Path.Combine(_directory.FullName, "download-" + Guid.NewGuid().ToString("N"));
        try
        {
            await new LanguagePackDownloader(new HttpMessageInvoker(handler)).DownloadAsync(artifact, destination, _ => { },
                TestContext.Current.CancellationToken);
            Assert.True(System.IO.File.Exists(destination));
            return null;
        }
        catch (LanguagePackInstallException exception)
        {
            Assert.False(System.IO.File.Exists(destination));
            return exception;
        }
    }

    [Fact]
    public async Task DownloadsVerifyExactSizeAndDigestAndFollowOnlyHttpsRedirects()
    {
        var payload = "pinned artifact"u8.ToArray();
        var artifact = new LanguagePackArtifact("https://example.invalid/a", payload.Length, Sha(payload), LanguagePackArchiveKind.TarGzip, "", 10, 1);
        var redirected = new FakeHandler(request => request.RequestUri!.Host == "example.invalid"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://objects.example.invalid/a") } }
            : Bytes(payload));
        Assert.Null(await DownloadAsync(artifact, redirected));
        Assert.Equal(2, redirected.Requests.Count);

        Assert.Equal("sha256_mismatch", (await DownloadAsync(artifact with { Sha256 = LanguagePackTestKit.ZeroSha },
            new FakeHandler(_ => Bytes(payload))))?.Code);
        Assert.Equal("size_mismatch", (await DownloadAsync(artifact with { Bytes = payload.Length - 1 },
            new FakeHandler(_ => Bytes(payload))))?.Code);
        Assert.Equal("size_mismatch", (await DownloadAsync(artifact with { Bytes = payload.Length - 1 },
            new FakeHandler(_ => Bytes(payload, announceLength: false))))?.Code);
        Assert.Equal("size_mismatch", (await DownloadAsync(artifact with { Bytes = payload.Length + 1 },
            new FakeHandler(_ => Bytes(payload, announceLength: false))))?.Code);
        Assert.Contains("non-https", (await DownloadAsync(artifact, new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.MovedPermanently)
        { Headers = { Location = new Uri("http://example.invalid/a") } })))!.Message);
        Assert.Contains("HTTP 404", (await DownloadAsync(artifact, new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))))!.Message);
        Assert.Contains("redirects", (await DownloadAsync(artifact, new FakeHandler(request => new HttpResponseMessage(HttpStatusCode.Found)
        { Headers = { Location = new Uri(request.RequestUri + "x") } })))!.Message);
    }

    // A two-component pack served from memory; failing selects a component whose bytes are wrong.
    private (LanguagePackManifest Manifest, byte[] Bytes, FakeHandler Handler) Pack(string version, string? corrupt = null)
    {
        var first = Tar(tar => File(tar, "package/server.mjs", $"// server {version}\n"));
        var second = Tar(tar => File(tar, "tool/run", "#!/bin/sh\n", UnixFileMode.UserRead | UnixFileMode.UserExecute));
        var manifest = LanguagePackTestKit.Manifest(version: version);
        JsonObject Artifact(string url, byte[] bytes, string prefix) => new()
        {
            ["url"] = url,
            ["bytes"] = bytes.Length,
            ["sha256"] = Sha(bytes),
            ["archive"] = "tar.gz",
            ["strip_prefix"] = prefix,
            ["max_unpacked_bytes"] = 10_000,
            ["max_entries"] = 10
        };
        manifest["components"] = new JsonArray(
            new JsonObject
            {
                ["id"] = "server",
                ["name"] = "Server",
                ["version"] = version,
                ["licence"] = "MIT",
                ["licence_url"] = "https://example.invalid/l",
                ["artifact"] = Artifact("https://example.invalid/server", first, "package/")
            },
            new JsonObject
            {
                ["id"] = "tool",
                ["name"] = "Tool",
                ["version"] = version,
                ["licence"] = "Apache-2.0 WITH LLVM-exception",
                ["licence_url"] = "https://example.invalid/l",
                ["artifact"] = Artifact("https://example.invalid/tool", second, "tool/"),
                ["executables"] = new JsonArray("run")
            });
        manifest.Remove("formatter");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var handler = new FakeHandler(request =>
        {
            var name = request.RequestUri!.AbsolutePath.Trim('/');
            var payload = name == "server" ? first : second;
            return Bytes(name == corrupt ? payload.Select(value => (byte)(value ^ 1)).ToArray() : payload);
        });
        return (LanguagePackManifest.Parse(bytes), bytes, handler);
    }

    private LanguagePackInstaller Installer(FakeHandler handler) =>
        new(new LanguagePackFiles(Path.Combine(_directory.FullName, "tools")), new LanguagePackDownloader(new HttpMessageInvoker(handler)));

    private static LanguagePackProgress Progress(LanguagePackManifest manifest) => new("install", manifest.Version, manifest.DownloadBytes, DateTimeOffset.UtcNow);

    [Fact]
    public async Task InstallPublishesAtomicallyAndAFailedUpgradeKeepsThePublishedVersion()
    {
        var token = TestContext.Current.CancellationToken;
        var (v1, v1Bytes, v1Handler) = Pack("1");
        var installer = Installer(v1Handler);
        var progress = Progress(v1);
        await installer.InstallAsync(v1, v1Bytes, progress, token);
        Assert.Equal(v1.DownloadBytes, progress.BytesDone);
        var files = installer.Files;
        var installed = Assert.Single(files.ReadInstalled().Packs);
        Assert.Equal("1", installed.Version);
        Assert.True(System.IO.File.Exists(Path.Combine(installed.Directory, "components/server/server.mjs")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
            | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
            System.IO.File.GetUnixFileMode(Path.Combine(installed.Directory, "components/tool/run")));

        // The second component fails verification: nothing of version 2 remains, version 1 stays published.
        var (v2, v2Bytes, corrupted) = Pack("2", corrupt: "tool");
        var failure = await Assert.ThrowsAsync<LanguagePackInstallException>(() => Installer(corrupted).InstallAsync(v2, v2Bytes, Progress(v2), token));
        Assert.Equal("sha256_mismatch", failure.Code);
        var first = Assert.Single(files.ReadIndex());
        Assert.Equal("1", first.Version);
        Assert.Equal([first.Directory], Directory.EnumerateDirectories(Path.Combine(files.PacksDirectory, "fake")).Select(Path.GetFileName));
        Assert.Empty(Directory.EnumerateFileSystemEntries(files.StagingDirectory));

        // An upgrade publishes a new directory; the old tree is retired, not deleted, while users may hold it.
        var (good, goodBytes, goodHandler) = Pack("2");
        await Installer(goodHandler).InstallAsync(good, goodBytes, Progress(good), token);
        var upgraded = Assert.Single(files.ReadInstalled().Packs);
        Assert.Equal("2", upgraded.Version);
        Assert.False(Directory.Exists(files.PackDirectory(first)));
        Assert.Single(Directory.EnumerateDirectories(files.TrashDirectory));
        files.DeleteExpiredRetirements();
        Assert.Single(Directory.EnumerateDirectories(files.TrashDirectory));

        files.Remove("fake");
        Assert.Empty(files.ReadIndex());
        Assert.False(Directory.Exists(Path.Combine(files.PacksDirectory, "fake")));
        Assert.Equal(2, Directory.EnumerateDirectories(files.TrashDirectory).Count());
        new LanguagePackFiles(files.Root, new ManualLanguageClock(DateTimeOffset.UtcNow + LanguagePackFiles.RetirementGrace + TimeSpan.FromMinutes(1)))
            .DeleteExpiredRetirements();
        Assert.Empty(Directory.EnumerateFileSystemEntries(files.TrashDirectory));
    }

    [Fact]
    public async Task CancelledInstallsLeaveNoStageAndRecoveryRemovesAbandonedTrees()
    {
        var (manifest, bytes, handler) = Pack("1");
        var installer = Installer(handler);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => installer.InstallAsync(manifest, bytes, Progress(manifest), cancelled.Token));
        Assert.Empty(installer.Files.ReadIndex());
        Assert.Empty(Directory.EnumerateFileSystemEntries(installer.Files.StagingDirectory));

        // A crash after a stage, a retired tree or an unpublished version were left behind.
        Directory.CreateDirectory(Path.Combine(installer.Files.StagingDirectory, "abandoned", "pack"));
        Directory.CreateDirectory(Path.Combine(installer.Files.TrashDirectory, "retired"));
        Directory.CreateDirectory(Path.Combine(installer.Files.PacksDirectory, "fake", "9-unpublished"));
        installer.Files.RemoveAbandoned();
        Assert.Empty(Directory.EnumerateFileSystemEntries(installer.Files.StagingDirectory));
        Assert.Empty(Directory.EnumerateFileSystemEntries(installer.Files.TrashDirectory));
        Assert.False(Directory.Exists(Path.Combine(installer.Files.PacksDirectory, "fake")));
    }

    [Fact]
    public void ConflictingPacksAndDamagedPublicationsAreRefused()
    {
        var python = LanguagePackManifest.Parse(JsonSerializer.SerializeToUtf8Bytes(LanguagePackTestKit.Manifest(id: "one", patterns: ["*.py"])));
        var other = LanguagePackManifest.Parse(JsonSerializer.SerializeToUtf8Bytes(LanguagePackTestKit.Manifest(id: "two", patterns: ["*.pyi", "*.py"])));
        Assert.Equal("conflict", Assert.Throws<LanguagePackInstallException>(() => LanguagePackInstaller.RejectConflicts(other, [python])).Code);

        var root = Path.Combine(_directory.FullName, "damaged");
        var pack = LanguagePackTestKit.Publish(root, LanguagePackTestKit.Manifest());
        System.IO.File.AppendAllText(Path.Combine(pack.Directory, "manifest.json"), " ");
        var (packs, problems) = new LanguagePackFiles(root).ReadInstalled();
        Assert.Empty(packs);
        Assert.Contains("does not match the index", Assert.Single(problems));
    }

    [Fact]
    public void ToolchainEnvironmentComesFromPublishedPacksOnly()
    {
        var root = Path.Combine(_directory.FullName, "toolchain");
        Assert.Empty(LanguagePackToolchainEnvironment.ForExecution(root).Variables);
        var manifest = LanguagePackTestKit.Manifest();
        manifest["toolchain"] = new JsonObject
        {
            ["path"] = new JsonArray("${component:server}/bin"),
            ["environment"] = new JsonObject { ["FAKE_ROOT"] = "${component:server}", ["FAKE_TELEMETRY_OPTOUT"] = "1" }
        };
        var pack = LanguagePackTestKit.Publish(root, manifest);
        var (path, variables) = LanguagePackToolchainEnvironment.ForExecution(root);
        Assert.Equal(Path.Combine(pack.Directory, "components/server/bin"), Assert.Single(path));
        Assert.Contains(KeyValuePair.Create("FAKE_ROOT", Path.Combine(pack.Directory, "components/server")), variables);
        Assert.Equal("/w/.tools/bin:/a:/b:/usr/bin", LanguagePackToolchainEnvironment.WithToolchainPath("/w/.tools/bin", "/usr/bin", ["/a", "/b"]));
    }
}

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakVoiceQueueLifetimeTests
{
    [Fact]
    public void ShutdownDrainsAllAcceptedSpoolsAndQueueOverflowDeletesOnlyItsOwnedItem()
    {
        var root = Directory.CreateTempSubdirectory("harness-voice-queue-").FullName;
        var account = new ChannelAccountContext(Guid.NewGuid(), Guid.NewGuid(), "cloak", JsonSerializer.SerializeToElement(new { }));
        var directory = Path.Combine(root, account.Id.ToString("N"));
        Directory.CreateDirectory(directory);
        var queue = Queue(root);
        try
        {
            for (var index = 0; index < 32; index++)
                Assert.True(queue.TryEnqueue(account, Utterance(Spool(directory))));
            var rejected = Spool(directory);
            Assert.False(queue.TryEnqueue(account, Utterance(rejected)));
            Assert.False(File.Exists(rejected));
            Assert.Equal(32, Directory.EnumerateFiles(directory).Count());
            queue.CloseAndDiscardPending();
            Assert.Empty(Directory.EnumerateFiles(directory));
            var closed = Spool(directory);
            Assert.False(queue.TryEnqueue(account, Utterance(closed)));
            Assert.False(File.Exists(closed));
            queue.CloseAndDiscardPending();
        }
        finally { Directory.Delete(directory); Directory.Delete(root); }
    }

    // Stopping an account cancels its queued utterances just before it takes them out of the queue. The worker can reach
    // one in between: it is given up, and the worker (whose failure would stop the server) goes on with the other accounts.
    [Fact]
    public async Task AnUtteranceTakenWhileItsAccountStopsIsGivenUpWithoutEndingTheWorker()
    {
        var root = Directory.CreateTempSubdirectory("harness-voice-stop-").FullName;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Channels:Cloak:MediaRootPath"] = root }).Build();
        var settings = new CloakAdapterSettings(configuration);
        var spools = new CloakSpoolOwnership(settings);
        var queue = new ChannelVoiceIngressQueue(settings, spools);
        using var contexts = new ChannelVoiceContextStore(configuration);
        var readiness = new DatabaseInitializationReadiness();
        readiness.MarkReady();
        using var worker = new ChannelVoiceIngressWorker(queue, null!, null!, null!, contexts, null!, readiness,
            NullLogger<ChannelVoiceIngressWorker>.Instance);
        string Enqueue(out Guid id)
        {
            var account = new ChannelAccountContext(Guid.NewGuid(), Guid.NewGuid(), "cloak", JsonSerializer.SerializeToElement(new { }));
            var path = Spool(Directory.CreateDirectory(Path.Combine(root, account.Id.ToString("N"))).FullName);
            Assert.True(queue.TryEnqueue(account, Utterance(path)));
            id = account.Id;
            return path;
        }
        async Task ConsumedAsync(string path)
        {
            for (var attempt = 0; attempt < 200 && File.Exists(path) && !worker.ExecuteTask!.IsCompleted; attempt++) await Task.Delay(25);
            Assert.False(File.Exists(path));
        }
        try
        {
            var stopped = Enqueue(out var stopping);
            spools.CloseAccount(stopping);
            await worker.StartAsync(default);
            await ConsumedAsync(stopped);
            await ConsumedAsync(Enqueue(out _));
            Assert.False(worker.ExecuteTask!.IsCompleted);
        }
        finally
        {
            await worker.StopAsync(default);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FailedUnlinkRetainsOwnershipClosesAdmissionAndCanBeRetriedAfterExactFaultResolution()
    {
        var root = Directory.CreateTempSubdirectory("harness-voice-cleanup-").FullName;
        var account = new ChannelAccountContext(Guid.NewGuid(), Guid.NewGuid(), "cloak", JsonSerializer.SerializeToElement(new { }));
        var directory = Path.Combine(root, account.Id.ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():D}.wav");
        Directory.CreateDirectory(path); // Owned directory is not a valid WAV; File.Delete must fail.
        var valid = Spool(directory);
        var queue = Queue(root);
        try
        {
            Assert.True(queue.TryEnqueue(account, Utterance(path)));
            Assert.True(queue.TryEnqueue(account, Utterance(valid)));
            Assert.Throws<AggregateException>(queue.CloseAndDiscardPending);
            Assert.True(Directory.Exists(path));
            Assert.False(File.Exists(valid), "One unlink failure cannot skip other owned queue cleanup.");
            Assert.Throws<AggregateException>(queue.CloseAndDiscardPending);
            Directory.Delete(path); // Deliberately resolve only the fixture-owned fault.
            queue.CloseAndDiscardPending();
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path);
            if (File.Exists(valid)) File.Delete(valid);
            Directory.Delete(directory); Directory.Delete(root);
        }
    }

    [Fact]
    public void ForeignOrMalformedPathsNeverDeleteOtherAccountsOrFiles()
    {
        var root = Directory.CreateTempSubdirectory("harness-voice-authority-").FullName;
        var account = Guid.NewGuid();
        var directory = Path.Combine(root, account.ToString("N"));
        Directory.CreateDirectory(directory);
        var foreign = Path.Combine(root, $"{Guid.NewGuid():D}.wav");
        File.WriteAllText(foreign, "foreign");
        var queue = Queue(root);
        try
        {
            foreach (var path in new[] { foreign, Path.Combine(directory, "unowned.wav"), "\0", new string('a', 4097) })
                Assert.Throws<ChannelProtocolException>(() => queue.DeleteIfOwned(account, path));
            Assert.Equal("foreign", File.ReadAllText(foreign));
        }
        finally { File.Delete(foreign); Directory.Delete(directory); Directory.Delete(root); }
    }

    private static ChannelVoiceIngressQueue Queue(string root)
    {
        var settings = new CloakAdapterSettings(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Channels:Cloak:MediaRootPath"] = root }).Build());
        return new(settings, new CloakSpoolOwnership(settings));
    }
    private static string Spool(string directory)
    {
        var path = Path.Combine(directory, $"{Guid.NewGuid():D}.wav");
        File.WriteAllBytes(path, [1]);
        return path;
    }
    private static CloakVoiceUtterance Utterance(string path) =>
        new(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "server", "voice", "user", null, path, "audio/wav", DateTime.UtcNow);
}

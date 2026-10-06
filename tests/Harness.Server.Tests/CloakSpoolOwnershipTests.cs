using Microsoft.Extensions.Configuration;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakSpoolOwnershipTests
{
    [Fact]
    public async Task AccountCutoverPreservesHeldTranscriptionAndOtherAccountsFifoUntilActualJoin()
    {
        using var fixture = new Fixture();
        var first = fixture.Account();
        var other = fixture.Account();
        var active = fixture.Wav(first);
        var queued = fixture.Wav(first);
        var otherOne = fixture.Wav(other);
        var otherTwo = fixture.Wav(other);
        Assert.True(fixture.Queue.TryEnqueue(first, Utterance(active)));
        Assert.True(fixture.Queue.TryEnqueue(other, Utterance(otherOne)));
        Assert.True(fixture.Queue.TryEnqueue(first, Utterance(queued)));
        Assert.True(fixture.Queue.TryEnqueue(other, Utterance(otherTwo)));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var item = await fixture.Queue.ReadAsync(deadline.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken consumerToken = default;
        var transcription = fixture.Queue.ConsumeAsync(item, async token =>
        {
            consumerToken = token;
            await using var stream = File.OpenRead(fixture.Queue.ValidateOwnedPath(first.Id, active));
            entered.SetResult();
            await release.Task.WaitAsync(deadline.Token); // Controlled foreign consumer ignores cancellation until joined.
            Assert.Equal(1, stream.ReadByte());
        }, deadline.Token);
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            fixture.Spools.SweepOrphans(first.Id);
            Assert.True(File.Exists(active)); Assert.True(File.Exists(queued));
            fixture.Spools.CloseAccount(first.Id);
            fixture.Queue.CancelAccount(first.Id);
            Assert.True(consumerToken.IsCancellationRequested);
            Assert.False(File.Exists(queued));
            Assert.True(File.Exists(active));
            Assert.Throws<ChannelAuthenticationUnavailableException>(() => fixture.Spools.Reserve(first.Id, fixture.Path(first.Id, ".audio", "N"), ".audio", "N"));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Spools.JoinAccountAsync(first.Id, cancelled.Token));
            Assert.Throws<ChannelAuthenticationUnavailableException>(() => fixture.Spools.ReopenAccount(first.Id));
            Assert.True(File.Exists(active), "A cancelled join is not permission to clear a live transcription's spool.");
        }
        finally { release.TrySetResult(); await transcription; }
        await fixture.Spools.JoinAccountAsync(first.Id, deadline.Token);
        fixture.Spools.ReopenAccount(first.Id);
        Assert.False(File.Exists(active));
        foreach (var expected in new[] { otherOne, otherTwo })
        {
            var retained = await fixture.Queue.ReadAsync(deadline.Token);
            Assert.Equal(expected, retained.Utterance.AudioPath);
            fixture.Queue.Finish(retained.Spool);
        }
        Assert.Equal(0, fixture.Spools.OwnerCount);
    }

    [Fact]
    public async Task SelectiveDrainNeverExpandsTheCombinedQueueBudgetOrEvictsForeignFifo()
    {
        using var fixture = new Fixture();
        var account = fixture.Account();
        var other = fixture.Account();
        var expected = Enumerable.Range(0, 32).Select(_ => fixture.Wav(other)).ToArray();
        foreach (var path in expected) Assert.True(fixture.Queue.TryEnqueue(other, Utterance(path)));
        fixture.Spools.CloseAccount(account.Id);
        fixture.Queue.CancelAccount(account.Id);
        var rejected = fixture.Wav(other);
        Assert.False(fixture.Queue.TryEnqueue(other, Utterance(rejected)));
        Assert.False(File.Exists(rejected));
        var first = await fixture.Queue.ReadAsync(CancellationToken.None);
        Assert.Equal(expected[0], first.Utterance.AudioPath);
        var admitted = fixture.Wav(other);
        Assert.True(fixture.Queue.TryEnqueue(other, Utterance(admitted)));
        fixture.Queue.Finish(first.Spool);
        foreach (var path in expected.Skip(1).Append(admitted))
        {
            var item = await fixture.Queue.ReadAsync(CancellationToken.None);
            Assert.Equal(path, item.Utterance.AudioPath);
            fixture.Queue.Finish(item.Spool);
        }
        Assert.Equal(0, fixture.Spools.OwnerCount);
    }

    [Fact]
    public async Task ReservedBeforeCutoverButQueuedAfterDrainIsRejectedWithoutStrandingItsLease()
    {
        using var fixture = new Fixture();
        var account = fixture.Account();
        var path = fixture.Wav(account);
        var lease = fixture.Spools.Reserve(account.Id, path, ".wav", "D");
        fixture.Spools.CloseAccount(account.Id);
        fixture.Queue.CancelAccount(account.Id);
        Assert.False(fixture.Queue.TryEnqueueOwned(new(account, Utterance(path), lease)));
        await fixture.Spools.JoinAccountAsync(account.Id, CancellationToken.None);
        Assert.False(File.Exists(path));
        Assert.Equal(0, fixture.Spools.OwnerCount);
        fixture.Spools.ReopenAccount(account.Id);
    }

    [Fact]
    public async Task SynthesisReservationSurvivesSweepAndCancelledJoinUntilTheActualWriterCloses()
    {
        using var fixture = new Fixture();
        var account = fixture.Account();
        var path = fixture.Path(account.Id, ".audio", "N");
        var lease = fixture.Spools.Reserve(account.Id, path, ".audio", "N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, lease.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synthesis = ChannelVoiceOutboxWorker.WriteOwnedAudioAsync(lease, async (stream, token) =>
        {
            await stream.WriteAsync(new byte[] { 1 }, token);
            entered.SetResult();
            await release.Task.WaitAsync(deadline.Token);
            Assert.True(token.IsCancellationRequested);
        }, lifetime.Token);
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            fixture.Spools.SweepOrphans(account.Id);
            Assert.True(File.Exists(path));
            fixture.Spools.CloseAccount(account.Id);
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Spools.JoinAccountAsync(account.Id, cancelled.Token));
            Assert.True(File.Exists(path));
            Assert.Throws<ChannelProtocolException>(() => fixture.Spools.DeleteUnowned(account.Id, path, ".audio", "N"));
        }
        finally { release.TrySetResult(); await synthesis; lease.Finish(); }
        await fixture.Spools.JoinAccountAsync(account.Id, deadline.Token);
        fixture.Spools.ReopenAccount(account.Id);
        Assert.False(File.Exists(path)); Assert.Equal(0, fixture.Spools.OwnerCount);
    }

    [Fact]
    public async Task CleanupFaultRetainsCompletedConsumerAndExactPathUntilDeliberateRetry()
    {
        using var fixture = new Fixture();
        var account = fixture.Account();
        var path = fixture.Path(account.Id, ".audio", "N");
        Directory.CreateDirectory(path);
        var lease = fixture.Spools.Reserve(account.Id, path, ".audio", "N");
        Assert.Throws<ChannelProtocolException>(lease.Finish);
        Assert.True(lease.ConsumerCompletion.Task.IsCompletedSuccessfully);
        Assert.Equal(1, fixture.Spools.OwnerCount);
        await Assert.ThrowsAsync<AggregateException>(() => fixture.Spools.JoinAccountAsync(account.Id, CancellationToken.None));
        Assert.Throws<ChannelAuthenticationUnavailableException>(() => fixture.Spools.ReopenAccount(account.Id));
        fixture.Spools.SweepOrphans(account.Id);
        Assert.True(Directory.Exists(path));
        Directory.Delete(path); // Resolve only the fixture-owned fault; no consumer replay.
        await fixture.Spools.JoinAccountAsync(account.Id, CancellationToken.None);
        fixture.Spools.ReopenAccount(account.Id);
        Assert.Equal(0, fixture.Spools.OwnerCount);
    }

    [Fact]
    public void ExhaustionAndDuplicateAdmissionDoNotCreateFilesOrEvictAcceptedOwners()
    {
        using var fixture = new Fixture();
        var account = fixture.Account();
        var owners = Enumerable.Range(0, CloakSpoolOwnership.MaximumOwners)
            .Select(_ => fixture.Spools.Reserve(account.Id, fixture.Path(account.Id, ".audio", "N"), ".audio", "N")).ToArray();
        try
        {
            var rejected = fixture.Path(account.Id, ".audio", "N");
            Assert.Throws<ChannelAuthenticationUnavailableException>(() => fixture.Spools.Reserve(account.Id, rejected, ".audio", "N"));
            Assert.False(File.Exists(rejected));
            Assert.Equal(CloakSpoolOwnership.MaximumOwners, fixture.Spools.OwnerCount);
        }
        finally { foreach (var owner in owners) owner.Finish(); }
        var path = fixture.Path(account.Id, ".audio", "N");
        var held = fixture.Spools.Reserve(account.Id, path, ".audio", "N");
        Assert.Throws<ChannelProtocolException>(() => fixture.Spools.Reserve(account.Id, path, ".audio", "N"));
        held.Finish();
        Assert.Equal(0, fixture.Spools.OwnerCount);
    }

    [Fact]
    public async Task RejectedWavCleanupHasItsOwnBoundedHeldOwnerEvenWhenEveryServerSlotIsFull()
    {
        using var fixture = new Fixture();
        var full = fixture.Account();
        var native = fixture.Account();
        var owners = Enumerable.Range(0, CloakSpoolOwnership.MaximumOwners)
            .Select(_ => fixture.Spools.Reserve(full.Id, fixture.Path(full.Id, ".audio", "N"), ".audio", "N")).ToArray();
        try
        {
            var healthy = fixture.Wav(native);
            Assert.False(fixture.Queue.TryEnqueue(native, Utterance(healthy)));
            Assert.False(File.Exists(healthy));
            Assert.False(fixture.Spools.IsAccountClosed(native.Id));
            var fault = fixture.Path(native.Id, ".wav", "D");
            Directory.CreateDirectory(fault);
            Assert.Throws<CloakSpoolCleanupException>(() => fixture.Queue.TryEnqueue(native, Utterance(fault)));
            Assert.True(fixture.Spools.IsAccountClosed(native.Id));
            Assert.Equal(64, fixture.Spools.OwnerCount);
            Assert.Equal(1, fixture.Spools.RejectedCleanupCount);
            fixture.Spools.SweepOrphans(native.Id);
            Assert.True(Directory.Exists(fault), "Orphan sweep cannot discard a retained uncertain cleanup target.");
            await Assert.ThrowsAsync<CloakSpoolCleanupException>(() => fixture.Spools.JoinAccountAsync(native.Id, CancellationToken.None));
            Assert.Throws<ChannelAuthenticationUnavailableException>(() => fixture.Spools.ReopenAccount(native.Id));
            Directory.Delete(fault);
            await fixture.Spools.JoinAccountAsync(native.Id, CancellationToken.None);
            fixture.Spools.ReopenAccount(native.Id);
            Assert.Equal(0, fixture.Spools.RejectedCleanupCount);
        }
        finally { foreach (var owner in owners) owner.Finish(); }
    }

    [Fact]
    public void DuplicateRejectedWavNeverUnlinksTheAlreadyAdmittedConsumerAtCapacity()
    {
        using var fixture = new Fixture();
        var account = fixture.Account();
        var wav = fixture.Wav(account);
        var first = fixture.Spools.Reserve(account.Id, wav, ".wav", "D");
        var others = Enumerable.Range(1, CloakSpoolOwnership.MaximumOwners - 1)
            .Select(_ => fixture.Spools.Reserve(account.Id, fixture.Path(account.Id, ".audio", "N"), ".audio", "N")).ToArray();
        try
        {
            Assert.Throws<ChannelProtocolException>(() => fixture.Queue.TryEnqueue(account, Utterance(wav)));
            Assert.True(File.Exists(wav));
            Assert.False(first.ConsumerCompletion.Task.IsCompleted);
            Assert.Equal(64, fixture.Spools.OwnerCount);
        }
        finally { first.Finish(); foreach (var other in others) other.Finish(); }
    }

    [Fact]
    public async Task UnregisteredGuidDirectoryFaultCannotBeSilentlySkippedBeforeAccountClear()
    {
        using var fixture = new Fixture();
        var account = fixture.Account();
        var fault = fixture.Path(account.Id, ".wav", "D");
        Directory.CreateDirectory(fault);
        fixture.Spools.CloseAccount(account.Id);
        await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => fixture.Spools.JoinAccountAsync(account.Id, CancellationToken.None));
        Assert.True(Directory.Exists(fault));
        Assert.True(fixture.Spools.IsAccountClosed(account.Id));
        Directory.Delete(fault);
        await fixture.Spools.JoinAccountAsync(account.Id, CancellationToken.None);
        fixture.Spools.ReopenAccount(account.Id);
    }

    [Fact]
    public async Task EveryCancellationCallbackIsAttemptedAndPrimaryConsumerFailureSurvivesUnlinkFailure()
    {
        using var fixture = new Fixture();
        var account = fixture.Account();
        var one = fixture.Spools.Reserve(account.Id, fixture.Path(account.Id, ".audio", "N"), ".audio", "N");
        var two = fixture.Spools.Reserve(account.Id, fixture.Path(account.Id, ".audio", "N"), ".audio", "N");
        var calls = 0;
        using var first = one.Token.Register(() => { calls++; throw new InvalidOperationException("controlled first callback failure"); });
        using var second = two.Token.Register(() => { calls++; throw new InvalidOperationException("controlled second callback failure"); });
        Assert.Throws<AggregateException>(() => fixture.Spools.CloseAccount(account.Id));
        Assert.Equal(2, calls);
        one.Finish(); two.Finish();
        await fixture.Spools.JoinAccountAsync(account.Id, CancellationToken.None);
        fixture.Spools.ReopenAccount(account.Id);
        var path = fixture.Path(account.Id, ".wav", "D");
        Directory.CreateDirectory(path);
        var lease = fixture.Spools.Reserve(account.Id, path, ".wav", "D");
        var primary = new InvalidOperationException("controlled consumer failure");
        var failure = await Assert.ThrowsAsync<AggregateException>(() => fixture.Queue.ConsumeAsync(
            new(account, Utterance(path), lease), _ => Task.FromException(primary), CancellationToken.None));
        Assert.Contains(primary, failure.InnerExceptions);
        Directory.Delete(path);
        await fixture.Spools.JoinAccountAsync(account.Id, CancellationToken.None);
        Assert.Equal(0, fixture.Spools.OwnerCount);
    }

    private static CloakVoiceUtterance Utterance(string path) =>
        new(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "server", "voice", "user", null, path, "audio/wav", DateTime.UtcNow);

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("harness-spool-ownership-").FullName;
        internal CloakSpoolOwnership Spools { get; }
        internal ChannelVoiceIngressQueue Queue { get; }
        internal Fixture()
        {
            var settings = new CloakAdapterSettings(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Channels:Cloak:MediaRootPath"] = Root }).Build());
            Spools = new(settings); Queue = new(settings, Spools);
        }
        internal ChannelAccountContext Account()
        {
            var account = new ChannelAccountContext(Guid.NewGuid(), Guid.NewGuid(), "cloak", JsonSerializer.SerializeToElement(new { }));
            Directory.CreateDirectory(System.IO.Path.Combine(Root, account.Id.ToString("N")));
            return account;
        }
        internal string Path(Guid account, string extension, string format) =>
            System.IO.Path.Combine(Root, account.ToString("N"), Guid.NewGuid().ToString(format) + extension);
        internal string Wav(ChannelAccountContext account)
        {
            var path = Path(account.Id, ".wav", "D"); File.WriteAllBytes(path, [1]); return path;
        }
        public void Dispose() { Queue.CloseAndDiscardPending(); Directory.Delete(Root, recursive: true); }
    }
}

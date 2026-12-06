using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class EsphomeVoiceRuntimeTests
{
    [Fact]
    public void VoicePcmIsBoundedAndEncodedInLibreEchoCompatibleWave()
    {
        byte[] pcm = [0x01, 0x02, 0x03, 0x04];
        var wav = EsphomeVoiceTurns.ToWave(pcm);
        Assert.Equal(pcm, wav[44..]);
        Assert.Equal(16_000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(pcm.Length, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
        EsphomeVoiceTurns.ValidatePlaybackWave(wav);
        Assert.Throws<InvalidDataException>(() => EsphomeVoiceTurns.ToWave([0]));
        Assert.Throws<InvalidDataException>(() => EsphomeVoiceTurns.ToWave(new byte[EsphomeVoiceTurns.MaximumPcmBytes + 2]));
    }

    [Theory]
    [InlineData("https://harness.example/", true)]
    [InlineData("http://harness.example/", false)]
    [InlineData("https://private@harness.example/", false)]
    [InlineData("https://harness.example/subpath", false)]
    [InlineData("https://harness.example/?secret=abc", false)]
    [InlineData("https://[fd00::1]/", false)]
    public void PlaybackRequiresAnHttpsOrigin(string address, bool accepted) =>
        Assert.Equal(accepted, EsphomeReplyAudio.ReadBaseUri(address) is not null);

    [Fact]
    public async Task LineReaderCannotAccumulateAnOversizeOrTruncatedChildFrame()
    {
        using var partial = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes("partial")));
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            new EsphomeVoiceRuntime.BridgeLines(partial).NextAsync(CancellationToken.None));
        using var large = new StreamReader(new MemoryStream(new byte[2_561_025]));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new EsphomeVoiceRuntime.BridgeLines(large).NextAsync(CancellationToken.None));
    }

    [Fact]
    public void ReplyTicketAllowsFirmwareRetriesAndIsScopedToTheDeviceRevision()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["VoiceDevices:PlaybackBaseUrl"] = "https://harness.example/" }).Build();
        var replies = new EsphomeReplyAudio(config);
        var device = new EsphomeVoiceRegistration(Guid.NewGuid(), Guid.NewGuid(), "Echo", "192.168.1.4", 6053,
            Guid.NewGuid(), Guid.NewGuid(), true, [], false, "agent", ["stop"], [], Guid.NewGuid());
        var turn = Guid.NewGuid();
        var run = Guid.NewGuid();
        var url = replies.Publish(device, turn, run, [42]);
        Assert.NotNull(url);
        var token = new Uri(url).Segments[^1];
        replies.Revoke(device.Id, Guid.NewGuid(), turn);
        for (var attempt = 0; attempt < 7; attempt++)
        {
            var reply = Assert.IsType<EsphomeReplyAudio.Reply>(replies.TryFetch(token));
            Assert.Equal(device.OwnerUserId, reply.Owner);
            Assert.Equal(run, reply.Run);
        }
        Assert.Null(replies.TryFetch(token));
        var next = new Uri(replies.Publish(device, turn, run, [43])!).Segments[^1];
        Assert.NotNull(replies.TryFetch(next));
        replies.Revoke(device.Id, device.Revision, turn);
        Assert.Null(replies.TryFetch(next));
    }
}

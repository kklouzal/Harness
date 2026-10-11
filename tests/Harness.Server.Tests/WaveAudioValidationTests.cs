using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class WaveAudioValidationTests
{
    [Theory]
    [InlineData(1, 8, 1)]
    [InlineData(1, 16, 1)]
    [InlineData(1, 24, 2)]
    [InlineData(1, 32, 1)]
    [InlineData(3, 32, 2)]
    [InlineData(3, 64, 1)]
    [InlineData(6, 8, 1)]
    [InlineData(0x1234, 0, 1)]
    public void ContainerValidationPreservesUncompressedAndOpaqueCodecFormats(
        ushort format, ushort bits, ushort channels)
    {
        var bytes = Wave(format, bits, channels);
        Validate(bytes, 1);
        Validate(bytes, 16 * 1024);
    }

    [Fact]
    public void ExtensiblePcmAndVendorSubtypeDescriptorsRemainSupported()
    {
        var pcm = Format(0xfffe, 24, 2);
        Array.Resize(ref pcm, 40);
        BinaryPrimitives.WriteUInt16LittleEndian(pcm.AsSpan(16), 22);
        BinaryPrimitives.WriteUInt16LittleEndian(pcm.AsSpan(18), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(pcm.AsSpan(20), 3);
        new Guid("00000001-0000-0010-8000-00aa00389b71").TryWriteBytes(pcm.AsSpan(24));
        Validate(Container(Chunk("fmt ", pcm), Chunk("data", new byte[12])), 1);

        var vendor = pcm.ToArray();
        new Guid("47162412-b548-46db-b89b-8d057a8222de").TryWriteBytes(vendor.AsSpan(24));
        BinaryPrimitives.WriteUInt16LittleEndian(vendor.AsSpan(14), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(vendor.AsSpan(18), 0);
        Validate(Container(Chunk("fmt ", vendor), Chunk("data", [1, 2, 3])), 3);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(24)]
    public void RecognizedFloatFormatsRequireAValidFloatSampleWidth(ushort bits)
    {
        Assert.Throws<ProviderProtocolException>(() => Validate(Wave(3, bits), 1));
        var extensible = Format(0xfffe, bits, 1);
        Array.Resize(ref extensible, 40);
        BinaryPrimitives.WriteUInt16LittleEndian(extensible.AsSpan(16), 22);
        BinaryPrimitives.WriteUInt16LittleEndian(extensible.AsSpan(18), bits);
        new Guid("00000003-0000-0010-8000-00aa00389b71").TryWriteBytes(extensible.AsSpan(24));
        Assert.Throws<ProviderProtocolException>(() => Validate(
            Container(Chunk("fmt ", extensible), Chunk("data", new byte[bits / 8])), 1));
    }

    [Fact]
    public void ExtensiblePcmRequiresByteSizedContainersAndRetainsValidBitPrecision()
    {
        var extensible = Format(0xfffe, 20, 1);
        Array.Resize(ref extensible, 40);
        BinaryPrimitives.WriteUInt16LittleEndian(extensible.AsSpan(16), 22);
        BinaryPrimitives.WriteUInt16LittleEndian(extensible.AsSpan(18), 20);
        new Guid("00000001-0000-0010-8000-00aa00389b71").TryWriteBytes(extensible.AsSpan(24));
        Assert.Throws<ProviderProtocolException>(() => Validate(
            Container(Chunk("fmt ", extensible), Chunk("data", new byte[6])), 1));
        BinaryPrimitives.WriteUInt16LittleEndian(extensible.AsSpan(14), 24);
        Validate(Container(Chunk("fmt ", extensible), Chunk("data", new byte[6])), 1);
    }

    [Theory]
    [InlineData(32, 20)]
    [InlineData(64, 32)]
    public void ExtensibleFloatPrecisionMustMatchItsDefinedSampleLayout(ushort containerBits, ushort validBits)
    {
        var extensible = Format(0xfffe, containerBits, 1);
        Array.Resize(ref extensible, 40);
        BinaryPrimitives.WriteUInt16LittleEndian(extensible.AsSpan(16), 22);
        BinaryPrimitives.WriteUInt16LittleEndian(extensible.AsSpan(18), validBits);
        new Guid("00000003-0000-0010-8000-00aa00389b71").TryWriteBytes(extensible.AsSpan(24));
        var bytes = Container(Chunk("fmt ", extensible), Chunk("data", new byte[containerBits / 8]));
        Assert.Throws<ProviderProtocolException>(() => Validate(bytes, 1));
        BinaryPrimitives.WriteUInt16LittleEndian(extensible.AsSpan(18), containerBits);
        Validate(Container(Chunk("fmt ", extensible), Chunk("data", new byte[containerBits / 8])), 1);
    }

    [Fact]
    public void MetadataChunkPaddingAndShortReadBoundariesDoNotChangeValidation()
    {
        var bytes = Container(
            Chunk("JUNK", [1, 2, 3]),
            Chunk("fmt ", Format(1, 8, 1)),
            Chunk("data", [12, 24, 36]),
            Chunk("LIST", "INFO"u8.ToArray()),
            Chunk("bext", [1]));
        for (var segment = 1; segment <= bytes.Length; segment++) Validate(bytes, segment);
    }

    [Fact]
    public void FormatSpecificExtensionIsNotRequiredForOpaqueLegacyCodecTags()
    {
        var format = Format(0x1234, 0, 1)[..14];
        Validate(Container(Chunk("fmt ", format), Chunk("data", [1, 2, 3])), 1);
    }

    [Fact]
    public void EveryTruncatedPrefixOfAKnownLengthWaveIsRejected()
    {
        var bytes = Wave();
        for (var length = 0; length < bytes.Length; length++)
            Assert.Throws<ProviderProtocolException>(() => Validate(bytes[..length], 1));
    }

    [Fact]
    public void InvalidChunkAndUncompressedFrameContractsAreRejected()
    {
        var badFormat = Format(1, 16, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(badFormat.AsSpan(12), 1);
        var zeroRate = Format(1, 16, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(zeroRate.AsSpan(4), 0);
        var badByteRate = Format(1, 16, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(badByteRate.AsSpan(8), 1);
        var invalid = new[]
        {
            "{\"error\":\"not audio\"}"u8.ToArray(),
            "RIFF1234"u8.ToArray(),
            Container(Chunk("data", [1, 2]), Chunk("fmt ", Format(1, 16, 1))),
            Container(Chunk("fmt ", Format(1, 16, 1)), Chunk("fmt ", Format(1, 16, 1)), Chunk("data", [1, 2])),
            Container(Chunk("fmt ", Format(1, 16, 1)), Chunk("data", [])),
            Container(Chunk("fmt ", Format(1, 16, 1)), Chunk("data", [1, 2, 3])),
            Container(Chunk("fmt ", badFormat), Chunk("data", [1, 2])),
            Container(Chunk("fmt ", zeroRate), Chunk("data", [1, 2])),
            Container(Chunk("fmt ", badByteRate), Chunk("data", [1, 2])),
            Container(Chunk("fmt ", Format(1, 16, 1)[..14]), Chunk("data", [1, 2])),
            Container(Chunk("fmt ", Format(0xfffe, 16, 1)), Chunk("data", [1, 2]))
        };
        foreach (var bytes in invalid)
            Assert.Throws<ProviderProtocolException>(() => Validate(bytes, 1));

        var trailing = Wave().Concat(new byte[] { 0 }).ToArray();
        Assert.Throws<ProviderProtocolException>(() => Validate(trailing, 16 * 1024));
        var wrongLength = Wave();
        BinaryPrimitives.WriteUInt32LittleEndian(wrongLength.AsSpan(4), (uint)wrongLength.Length - 7);
        Assert.Throws<ProviderProtocolException>(() => Validate(wrongLength, 1));
    }

    [Fact]
    public void UnseekableWaveLengthsUseBoundedEofInsteadOfAnAllocation()
    {
        var bytes = Wave();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), uint.MaxValue);
        Validate(bytes, 1);
        Assert.Throws<ProviderProtocolException>(() => Validate(bytes[..^1], 1));
        Assert.Throws<ProviderProtocolException>(() => Validate(bytes[..44], 1));

        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)bytes.Length - 8);
        Assert.Throws<ProviderProtocolException>(() => Validate(bytes, 1));
        var nonData = Container(Chunk("fmt ", Format(1, 16, 1)), Chunk("JUNK", [1, 2]));
        BinaryPrimitives.WriteUInt32LittleEndian(nonData.AsSpan(4), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(nonData.AsSpan(40), uint.MaxValue);
        Assert.Throws<ProviderProtocolException>(() => Validate(nonData, 1));
    }

    [Fact]
    public void ExactResponseByteLimitIsAcceptedAndTheNextByteIsRejected()
    {
        var header = Wave()[..44];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), uint.MaxValue);
        var validation = new WaveAudioValidation();
        validation.Consume(header);
        var remaining = ProviderSpeechContract.MaxAudioBytes - header.Length;
        var buffer = new byte[16 * 1024];
        while (remaining > 0)
        {
            var take = Math.Min(remaining, buffer.Length);
            validation.Consume(buffer.AsSpan(0, take));
            remaining -= take;
        }
        validation.Complete();
        Assert.Throws<ProviderProtocolException>(() => validation.Consume(new byte[1]));
    }

    internal static byte[] Wave(ushort format = 1, ushort bits = 16, ushort channels = 1)
    {
        var frameSize = channels * Math.Max(1, (bits + 7) / 8);
        return Container(Chunk("fmt ", Format(format, bits, channels)), Chunk("data", new byte[frameSize * 2]));
    }

    private static byte[] Format(ushort tag, ushort bits, ushort channels)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        var alignment = (ushort)(channels * Math.Max(1, (bits + 7) / 8));
        writer.Write(tag);
        writer.Write(channels);
        writer.Write(24_000u);
        writer.Write(24_000u * alignment);
        writer.Write(alignment);
        writer.Write(bits);
        return bytes.ToArray();
    }

    private static byte[] Chunk(string name, byte[] payload)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes(name));
        writer.Write((uint)payload.Length);
        writer.Write(payload);
        if ((payload.Length & 1) != 0) writer.Write((byte)0);
        return bytes.ToArray();
    }

    private static byte[] Container(params byte[][] chunks)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write((uint)(4 + chunks.Sum(chunk => chunk.Length)));
        writer.Write("WAVE"u8);
        foreach (var chunk in chunks) writer.Write(chunk);
        return bytes.ToArray();
    }

    private static void Validate(byte[] bytes, int segmentLength)
    {
        var validation = new WaveAudioValidation();
        for (var offset = 0; offset < bytes.Length; offset += segmentLength)
            validation.Consume(bytes.AsSpan(offset, Math.Min(segmentLength, bytes.Length - offset)));
        validation.Complete();
    }
}

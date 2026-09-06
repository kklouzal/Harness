using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class FileReadDecoderBoundaryTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ReadValidatesUtf8AcrossFullBufferBoundaries(int leadingBytesInFirstChunk)
    {
        var workspace = Directory.CreateTempSubdirectory("harness-decoder-boundary-");
        try
        {
            const int chunkBytes = 81_920;
            var text = new string('a', chunkBytes - leadingBytesInFirstChunk)
                + "\U0001f642" + new string('b', chunkBytes);
            var bytes = Encoding.UTF8.GetBytes(text);
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "unicode.txt"), bytes);

            var first = await FileTools.ReadAsync(new("unicode.txt", 1, null), workspace.FullName);
            Assert.Equal("success", first.Outcome);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), first.Metadata!.Sha256);
            Assert.NotNull(first.NextByte);
            var rest = await FileTools.ReadAsync(new("unicode.txt", 1, null, first.NextByte), workspace.FullName);
            Assert.Equal("success", rest.Outcome);
            Assert.Equal(text, first.Content + rest.Content);
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }
}

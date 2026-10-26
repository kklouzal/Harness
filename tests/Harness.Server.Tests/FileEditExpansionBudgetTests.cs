using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class FileEditExpansionBudgetTests
{
    [Theory]
    [InlineData("aa", false)]
    [InlineData("🚀", false)]
    [InlineData("b", true)]
    [InlineData("", true)]
    public async Task ReplacementCannotExpandBeyondTheMutationByteCeiling(string replacement, bool accepted)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "harness-file-edit-budget", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        var target = Path.Combine(workspace, "boundary.txt");
        var original = Enumerable.Repeat((byte)'a', FileTools.MaxMutationFileBytes).ToArray();
        original[^1] = (byte)'@';
        var hash = Convert.ToHexString(SHA256.HashData(original)).ToLowerInvariant();
        var reachedPublication = false;
        try
        {
            await File.WriteAllBytesAsync(target, original);
            var result = await FileTools.EditAsync(new("boundary.txt", [new("@", replacement)], hash, true), workspace,
                beforeRevalidation: () => { reachedPublication = true; return Task.CompletedTask; });
            if (accepted)
            {
                Assert.Equal(("success", "edited"), (result.Outcome, result.Code));
                Assert.True(reachedPublication);
                Assert.Equal(FileTools.MaxMutationFileBytes - 1L + Encoding.UTF8.GetByteCount(replacement), result.NewBytes);
                Assert.True(new FileInfo(target).Length <= FileTools.MaxMutationFileBytes);
            }
            else
            {
                Assert.Equal(("error", "file_too_large"), (result.Outcome, result.Code));
                Assert.False(reachedPublication);
                Assert.Equal(original, await File.ReadAllBytesAsync(target));
            }
            Assert.Single(Directory.EnumerateFiles(workspace));
        }
        finally { Directory.Delete(workspace, recursive: true); }
    }
}

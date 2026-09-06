using Xunit;

namespace Harness.Server.Tests;

public sealed class FileSearchBudgetTests
{
    [Fact]
    public async Task InvalidUtf8ConsumesTheSearchByteBudget()
    {
        var workspace = Directory.CreateTempSubdirectory("harness-search-budget-");
        try
        {
            var fileCount = FileTools.MaxSearchAggregateBytes / FileTools.MaxSearchFileBytes;
            for (var index = 0; index < fileCount; index++)
            {
                await using var file = File.Create(Path.Combine(workspace.FullName, $"{index:D2}.bin"));
                file.WriteByte(0xff);
                file.SetLength(FileTools.MaxSearchFileBytes);
            }
            await File.WriteAllTextAsync(Path.Combine(workspace.FullName, "last.txt"), "needle");

            var result = await FileTools.SearchAsync(
                new("needle", ".", null, false, true, false, 10), workspace.FullName);

            Assert.Equal("truncated", result.Code);
            Assert.Empty(result.Matches);
            Assert.Equal(fileCount, result.ScannedFiles);
            Assert.Equal(FileTools.MaxSearchAggregateBytes, result.ScannedBytes);
            Assert.Equal(fileCount, result.SkippedFiles);
            Assert.NotNull(result.Warning);
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }
}

using Xunit;

namespace Harness.Server.Tests;

public sealed class WorkspaceDiscoveryBudgetTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryMaterializationIsBoundedBeforeYielding(bool breadthFirst)
    {
        WithWorkspace(workspace =>
        {
            for (var index = 0; index < 20; index++)
                File.WriteAllText(Path.Combine(workspace, $"{index:D2}.txt"), "x");
            var state = new FileTools.WorkspaceScanState(3);
            using var enumerator = FileTools.EnumerateWorkspaceEntries(
                workspace, workspace, true, true, state, default, breadthFirst: breadthFirst)
                .GetEnumerator();

            Assert.True(enumerator.MoveNext());
            Assert.Equal(3, state.EnumeratedEntries);
            Assert.Equal(1, state.VisitedEntries);
            Assert.True(state.LimitReached);
            var entries = new List<string> { enumerator.Current.Name };
            while (enumerator.MoveNext()) entries.Add(enumerator.Current.Name);
            Assert.Equal(3, entries.Count);
            Assert.Equal(entries.Order(StringComparer.Ordinal), entries);
        });
    }

    [Fact]
    public void ExactlyFullFlatDirectoryIsComplete()
    {
        WithWorkspace(workspace =>
        {
            foreach (var name in new[] { "c", "a", "b" })
                File.WriteAllText(Path.Combine(workspace, name), "x");
            var state = new FileTools.WorkspaceScanState(3);
            var entries = FileTools.EnumerateWorkspaceEntries(
                workspace, workspace, false, true, state, default).ToArray();
            Assert.Equal(new[] { "a", "b", "c" }, entries.Select(entry => entry.Name));
            Assert.Equal(3, state.EnumeratedEntries);
            Assert.False(state.LimitReached);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DescendantDiscoverySharesOneBudget(bool breadthFirst)
    {
        WithWorkspace(workspace =>
        {
            var directory = Directory.CreateDirectory(Path.Combine(workspace, "a"));
            File.WriteAllText(Path.Combine(workspace, "z.txt"), "x");
            for (var index = 0; index < 10; index++)
                File.WriteAllText(Path.Combine(directory.FullName, $"{index}.txt"), "x");
            var state = new FileTools.WorkspaceScanState(4);
            var entries = FileTools.EnumerateWorkspaceEntries(
                workspace, workspace, true, true, state, default, breadthFirst: breadthFirst)
                .ToArray();
            Assert.Equal(4, state.EnumeratedEntries);
            Assert.Equal(4, entries.Length);
            Assert.Contains(entries, entry => entry.WorkspaceRelativePath == "z.txt");
            Assert.True(state.LimitReached);
        });
    }

    [Fact]
    public void CancellationAppliesBeforeInitialDirectoryMaterialization()
    {
        WithWorkspace(workspace =>
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            var state = new FileTools.WorkspaceScanState(3);
            Assert.Throws<OperationCanceledException>(() => FileTools.EnumerateWorkspaceEntries(
                workspace, workspace, false, true, state, cancellation.Token).ToArray());
            Assert.Equal(0, state.EnumeratedEntries);
        });
    }

    [Fact]
    public void HiddenAndUnreadableEntriesCannotProvideAnUnboundedBudget()
    {
        var state = new FileTools.WorkspaceScanState(2);
        Assert.True(state.TryReserveEntry());
        state.SkippedEntries++;
        Assert.True(state.TryReserveEntry());
        Assert.False(state.TryReserveEntry());
        Assert.Equal(2, state.EnumeratedEntries);
        Assert.True(state.LimitReached);
    }

    private static void WithWorkspace(Action<string> action)
    {
        var directory = Directory.CreateTempSubdirectory("harness-discovery-budget-");
        try { action(directory.FullName); }
        finally { directory.Delete(recursive: true); }
    }
}

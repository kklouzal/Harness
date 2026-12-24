using Xunit;
using static ProjectFromConversation;
using Kind = WorkspaceFileSystem.EntryKind;

namespace Harness.Server.Tests;

/// <summary>Which files of a shared agent workspace are proposed for the project of one conversation.</summary>
public sealed class ProjectFromConversationTests
{
    private const string Root = "/workspaces/7b0f0c0e-0000-4000-8000-000000000001";

    [Theory]
    [InlineData("python3 deploy.py --check", "deploy.py")]
    [InlineData("cd site && npm test", "site")]
    [InlineData("cd 'site/css'; ls deploy.py", "site")]
    [InlineData($"cd {Root}/site && cp a {Root}/notes/b", "site notes")]
    [InlineData($"cd {Root} && cat ./notes/a.md | tee deploy.py", "deploy.py notes")]
    [InlineData("FILE=\"notes/a\" ./deploy.py", "deploy.py notes")]
    [InlineData("echo mydeploy.py deploy.pyc sites", "")]
    [InlineData("cd /tmp && cat deploy.py", "")]
    [InlineData("cat /etc/site ../notes", "")]
    public void ACommandNamesRootEntriesAsWholeWordsRelativeToItsDirectory(string command, string expected) =>
        Assert.Equal(expected.Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(),
            CommandEntries(command, Root, new HashSet<string> { "deploy.py", "site", "notes" }).Order());

    [Fact]
    public void ASubfolderIsProposedAloneOnlyWhereOthersWorkBesideIt()
    {
        Guid second = Guid.NewGuid(), third = Guid.NewGuid();
        var names = new Dictionary<string, Kind>
        {
            ["projects"] = Kind.Directory, ["app"] = Kind.Directory, ["mixed"] = Kind.Directory, ["read.md"] = Kind.RegularFile,
            ["theirs.md"] = Kind.RegularFile, ["pipe"] = Kind.Other
        };
        var evidence = new Evidence(
            new HashSet<string> { "projects/web/site/a.html", "projects/web/site/css/b.css", "app/src/main.c", "mixed/a/x", "mixed/b/y", "deleted/z" },
            new HashSet<string> { "read.md", "theirs.md" },
            [(second, "projects/web/api/c.py"), (third, "projects/old/d.py"), (second, "mixed/c/w"), (third, "theirs.md")]);

        string[] Entries(Func<string, bool> isDirectory) => Propose(names, evidence, isDirectory)
            .Select(entry => $"{entry.Path} {entry.Kind} {entry.ChangedFiles} {entry.OtherConversations} {entry.Suggested}").ToArray();

        Assert.Equal(["app directory 1 0 True", "mixed directory 2 1 True", "projects/web/site directory 2 0 True", "read.md file 0 0 True",
            "projects directory 0 2 False", "theirs.md file 0 1 False"], Entries(_ => true));
        // A folder that is gone since is not proposed; the one above it is.
        Assert.Contains("projects/web directory 2 1 True", Entries(path => path != "projects/web/site"));
    }

    [Fact]
    public void ChosenPathsAreNormalizedWithoutRepeatsOrWhatAChosenFolderHolds()
    {
        Assert.Equal(["a/b", "c", "c-d"], ProjectImport.NormalizeSourcePaths(["c/", "a/b", "c", "c/x/y", "c-d", " a\\b "])!);
        Assert.Empty(ProjectImport.NormalizeSourcePaths([])!);
        foreach (var refused in new string?[] { null, "", ".", "/", "../x", "a/../b" })
            Assert.Null(ProjectImport.NormalizeSourcePaths(["ok", refused]));
        Assert.Null(ProjectImport.NormalizeSourcePaths(Enumerable.Range(0, ProjectImport.MaximumPaths + 1).Select(item => $"f{item}").ToArray()));
    }
}

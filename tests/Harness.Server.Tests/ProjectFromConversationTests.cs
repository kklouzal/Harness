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
            ["projects"] = Kind.Directory,
            ["app"] = Kind.Directory,
            ["mixed"] = Kind.Directory,
            ["read.md"] = Kind.RegularFile,
            ["theirs.md"] = Kind.RegularFile,
            ["pipe"] = Kind.Other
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

    // Harness writes it into every agent workspace, so only a change makes it this conversation's.
    [Fact]
    public void TheRootGitignoreIsProposedOnlyWhenTheConversationChangedIt()
    {
        var names = new Dictionary<string, Kind> { [".gitignore"] = Kind.RegularFile };
        bool Suggested(params string[] changed) =>
            Assert.Single(Propose(names, new Evidence(changed.ToHashSet(), new HashSet<string> { ".gitignore" }, []), _ => false)).Suggested;
        Assert.False(Suggested());
        Assert.True(Suggested(".gitignore"));
    }

    [Fact]
    public void AChosenPathInsideWhatACopySkipsIsSkippedToo()
    {
        var root = Directory.CreateTempSubdirectory("harness-copy-paths-").FullName;
        try
        {
            var agent = Guid.NewGuid();
            var (workspace, project) = (Path.Combine(root, agent.ToString("D")), Path.Combine(root, "project"));
            string[] kept = ["app/main.c", "vendor/node_modules/dep/index.js"];
            string[] skipped = [".git/config", "app/.git/config", ".tools/bin/x", "inbox/a/b.txt", ".harness/exec-output/a/stdout.log",
                ".harness/mcp-output/a/result.json", ".harness/device-output/a/screen.png", "node_modules/dep/index.js"];
            foreach (var path in kept.Concat(skipped).Append("vendor/.gitignore"))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(workspace, path))!);
                File.WriteAllText(Path.Combine(workspace, path), path == "vendor/.gitignore" ? "!node_modules/\n" : path);
            }
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, ".git"), "gitdir: elsewhere\n"); // As in a worktree.

            var result = ProjectImport.CopyPaths(root, agent, ProjectImport.NormalizeSourcePaths([.. kept, .. skipped])!, project,
                TestContext.Current.CancellationToken);

            Assert.Equal((2, 6, 2), (result.Files, result.SkippedRuntime, result.SkippedRepositories));
            Assert.Equal(kept.Append(".git").Order(), Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(project, file)).Order());
            Assert.Equal("gitdir: elsewhere\n", File.ReadAllText(Path.Combine(project, ".git")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ACopyThatCannotReadAnEntryNamesIt()
    {
        if (!OperatingSystem.IsLinux() || Environment.IsPrivilegedProcess) return; // Root reads everything.
        var root = Directory.CreateTempSubdirectory("harness-copy-unreadable-").FullName;
        var agent = Guid.NewGuid();
        var (file, folder) = (Path.Combine(root, agent.ToString("D"), "app/data/key.pem"), Path.Combine(root, agent.ToString("D"), "app/locked"));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            Directory.CreateDirectory(folder);
            File.WriteAllText(file, "x");
            File.SetUnixFileMode(file, UnixFileMode.None);
            string Refusal(Action<string> copy) => Assert.Throws<ProjectImport.ImportException>(() =>
                copy(Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName)).Message;

            foreach (var chosen in new[] { "app", "app/data", "app/data/key.pem" })
            {
                Assert.StartsWith("'app/data/key.pem' could not be copied: permission denied.",
                    Refusal(target => ProjectImport.CopyPaths(root, agent, [chosen], target, TestContext.Current.CancellationToken)));
                if (chosen != "app/data/key.pem")
                    Assert.StartsWith("'app/data/key.pem' could not be copied: permission denied.",
                        Refusal(target => ProjectImport.Copy(root, agent, chosen, target, TestContext.Current.CancellationToken)));
            }
            File.SetUnixFileMode(file, UnixFileMode.UserRead);
            File.SetUnixFileMode(folder, UnixFileMode.None);
            Assert.StartsWith("'app/locked' could not be copied: permission denied.",
                Refusal(target => ProjectImport.Copy(root, agent, ".", target, TestContext.Current.CancellationToken)));
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(root, recursive: true);
        }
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

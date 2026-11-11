using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// GET /api/agents/{agentId}/instruction-files: the agent editor's view agrees with what a run is given
/// (<see cref="ProjectInstructions.ReadAsync"/>), is bounded, creates nothing and is owner-scoped.
/// </summary>
public sealed class AgentInstructionFilesPostgreSqlTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-agent-instruction-files", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static Task<CurrentUser> UserAsync(string name) => TestDatabase.InitializeAsync(
        PostgresTestSupport.Configuration(PostgreSqlFactAttribute.ConnectionString!, $"{name}-{Guid.NewGuid():N}", name));

    private static async Task<JsonElement> ViewAsync(HttpClient client, Guid agent)
    {
        using var response = await client.GetAsync($"/api/agents/{agent}/instruction-files");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<Guid> CreateAgentAsync(HttpClient client)
    {
        using var created = await client.PostAsJsonAsync("/api/agents", new { name = "Instructions", systemPrompt = "Prompt" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    [PostgreSqlFact]
    public async Task TheViewListsWhatConversationsAndMembersAreGivenWithinTheDeliveryBound()
    {
        var owner = await UserAsync("instruction-owner");
        await using var factory = new DatabaseApplicationFactory(PostgreSqlFactAttribute.ConnectionString!, owner, _root);
        using var client = factory.CreateClient();
        var agent = await CreateAgentAsync(client);
        var workspace = Path.Combine(_root, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"), agent.ToString("D"));

        // No workspace yet: no file, and reading creates nothing.
        var view = await ViewAsync(client, agent);
        Assert.True(view.GetProperty("available").GetBoolean());
        Assert.Equal($"/workspaces/{agent:D}", view.GetProperty("workspacePath").GetString());
        Assert.Equal(ProjectInstructions.MaximumContentBytes, view.GetProperty("deliveryLimitBytes").GetInt32());
        Assert.Equal(0, view.GetProperty("files").GetArrayLength());
        Assert.False(Directory.Exists(workspace));

        // CLAUDE.md alone is the fallback, for conversations and members alike.
        Directory.CreateDirectory(workspace);
        await File.WriteAllTextAsync(Path.Combine(workspace, "CLAUDE.md"), "claude rules\n");
        var fallback = Assert.Single((await ViewAsync(client, agent)).GetProperty("files").EnumerateArray());
        Assert.Equal(("CLAUDE.md", true, true, 13L, 0L, "claude rules\n"), Shape(fallback));
        Assert.Equal(JsonValueKind.Null, fallback.GetProperty("problem").ValueKind);
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(workspace, "CLAUDE.md")), fallback.GetProperty("modifiedAt").GetDateTimeOffset().UtcDateTime);

        // An oversized AGENTS.md replaces it, cut at the bound a run is given; SUBAGENTS.md is the members' file.
        var oversized = new byte[40_000];
        Array.Fill(oversized, (byte)'a');
        Encoding.UTF8.GetBytes("é").CopyTo(oversized, ProjectInstructions.MaximumContentBytes - 1);
        await File.WriteAllBytesAsync(Path.Combine(workspace, "AGENTS.md"), oversized);
        await File.WriteAllTextAsync(Path.Combine(workspace, "SUBAGENTS.md"), "member rules\n");
        var files = (await ViewAsync(client, agent)).GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(2, files.Length);
        var delivered = new string('a', ProjectInstructions.MaximumContentBytes - 1);
        Assert.Equal(("AGENTS.md", true, false, 40_000L, 40_000L - (ProjectInstructions.MaximumContentBytes - 1), delivered), Shape(files[0]));
        Assert.Equal(("SUBAGENTS.md", false, true, 13L, 0L, "member rules\n"), Shape(files[1]));
        var run = await ProjectInstructions.ReadAsync(workspace, ".", CancellationToken.None);
        Assert.Equal((run!.Content, run.OmittedBytes), (files[0].GetProperty("content").GetString(), files[0].GetProperty("omittedBytes").GetInt64()));

        // A file a run would be told was not delivered is reported with the run's reason, without content.
        await File.WriteAllBytesAsync(Path.Combine(workspace, "AGENTS.md"), [0x61, 0xff, 0x62]);
        File.Delete(Path.Combine(workspace, "SUBAGENTS.md"));
        Directory.CreateDirectory(Path.Combine(_root, "outside"));
        await File.WriteAllTextAsync(Path.Combine(_root, "outside", "secret.md"), "outside the workspace\n");
        File.CreateSymbolicLink(Path.Combine(workspace, "SUBAGENTS.md"), Path.Combine(_root, "outside", "secret.md"));
        var refused = (await ViewAsync(client, agent)).GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(2, refused.Length);
        Assert.Equal(("AGENTS.md", "it is not valid UTF-8 text"), (refused[0].GetProperty("name").GetString(), refused[0].GetProperty("problem").GetString()));
        Assert.Equal("SUBAGENTS.md", refused[1].GetProperty("name").GetString());
        Assert.Equal((await ProjectInstructions.ReadAsync(workspace, ".", CancellationToken.None, member: true))!.Problem,
            refused[1].GetProperty("problem").GetString());
        Assert.Contains("symbolic link", refused[1].GetProperty("problem").GetString(), StringComparison.Ordinal);
        foreach (var file in refused)
            foreach (var name in new[] { "content", "sizeBytes", "omittedBytes", "modifiedAt" })
                Assert.Equal(JsonValueKind.Null, file.GetProperty(name).ValueKind);

        // Without the store's marker nothing is read: unavailable, not "no files".
        File.Delete(Path.Combine(_root, WorkspaceSettings.BackingMarkerName));
        var unavailable = await ViewAsync(client, agent);
        Assert.False(unavailable.GetProperty("available").GetBoolean());
        Assert.Equal(0, unavailable.GetProperty("files").GetArrayLength());
    }

    [PostgreSqlFact]
    public async Task AnotherAccountsAgentAndAMissingAgentAreNotFound()
    {
        var owner = await UserAsync("instruction-owner");
        var other = await UserAsync("instruction-other");
        await using var factory = new DatabaseApplicationFactory(PostgreSqlFactAttribute.ConnectionString!, owner, _root);
        using var client = factory.CreateClient();
        var agent = await CreateAgentAsync(client);
        var workspace = Path.Combine(_root, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"), agent.ToString("D"));
        Directory.CreateDirectory(workspace);
        await File.WriteAllTextAsync(Path.Combine(workspace, "AGENTS.md"), "owner's rules\n");
        Assert.Equal(1, (await ViewAsync(client, agent)).GetProperty("files").GetArrayLength());

        await using var otherFactory = new DatabaseApplicationFactory(PostgreSqlFactAttribute.ConnectionString!, other, _root);
        using var otherClient = otherFactory.CreateClient();
        foreach (var target in new[] { agent, Guid.NewGuid() })
        {
            using var response = await otherClient.GetAsync($"/api/agents/{target}/instruction-files");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.DoesNotContain("owner's rules", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    private static (string?, bool, bool, long, long, string?) Shape(JsonElement file) =>
        (file.GetProperty("name").GetString(), file.GetProperty("conversations").GetBoolean(), file.GetProperty("members").GetBoolean(),
            file.GetProperty("sizeBytes").GetInt64(), file.GetProperty("omittedBytes").GetInt64(), file.GetProperty("content").GetString());
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CodingProjectsPostgreSqlTests
{
    /// <summary>Branches of project conversations through the API, and what later happens to the original (docs/coding.md "Branch a
    /// conversation"). What the branch's files, history and prompt are: RunWorkerProjectBranchTests.</summary>
    public sealed class BranchedProjectCases
    {
        private static async Task<Guid> TurnAsync(Harness harness, Guid conversation, string asked, params (string Path, string Content)[] files)
        {
            var run = await AdmitTurnAsync(harness, conversation, asked);
            var worktree = harness.Service.Worktree((await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!);
            foreach (var (path, content) in files) await WriteAsync(worktree.ServerPath, path, content);
            await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, run, Token);
            await ExecuteAsync(harness, """
                INSERT INTO messages(id, owner_user_id, conversation_id, run_id, run_sequence, role, content, execution_scope_id)
                SELECT gen_random_uuid(), owner_user_id, conversation_id, run_id, 2, 'assistant', 'Done.', execution_scope_id
                FROM messages WHERE run_id = @run AND run_sequence = 0;
                """, ("run", run));
            await FinishRunAsync(harness, run);
            return run;
        }

        private static async Task<List<JsonElement>> MessagesAsync(Harness harness, Guid conversation) =>
            [.. (await GetJsonAsync(harness, $"/api/conversations/{conversation}/messages")).EnumerateArray()];

        private static async Task<(HttpStatusCode Status, JsonElement Body)> BranchAsync(Harness harness, Guid conversation, object request)
        {
            using var response = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/branch", request, Token);
            return (response.StatusCode, await Json(response));
        }

        // The answer does not wait for git: the page reads the state until the files are there.
        private static async Task<string> PreparedAsync(Harness harness, Guid conversation)
        {
            for (var attempt = 0; attempt < 300; attempt++)
            {
                var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
                Assert.Null(branch.WorktreeError);
                if (branch.WorktreeState == "present") return harness.Service.Worktree(branch).ServerPath;
                await Task.Delay(100, Token);
            }
            throw new TimeoutException("The branch's worktree was not made.");
        }

        private static Task<string> ReadAsync(string worktree, string path) => File.ReadAllTextAsync(Path.Combine(worktree, path), Token);

        [PostgreSqlFact]
        public async Task ABranchAsksAboutMissingFilesFirstAndOutlivesTheOriginal()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-branch");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, original) = await ProjectWithConversationAsync(harness, agent);
            var worktree = harness.Service.Worktree((await harness.Store.GetBranchAsync(harness.Owner.Id, original, Token))!).ServerPath;
            await TurnAsync(harness, original, "Write the parser", ("parser.txt", "first\n"));
            var large = Path.Combine(worktree, "model.bin");
            await File.WriteAllBytesAsync(large, new byte[GitEngine.LargeFileBytes + 1], Token);
            await TurnAsync(harness, original, "Go on", ("parser.txt", "second\n"));
            await TurnAsync(harness, original, "And on", ("parser.txt", "third\n"));
            await File.WriteAllBytesAsync(large, new byte[GitEngine.LargeFileBytes + 2], Token);
            var point = (await MessagesAsync(harness, original)).Single(message => message.GetProperty("content").GetString() == "And on")
                .GetProperty("id").GetGuid();

            Assert.Equal(HttpStatusCode.BadRequest, (await BranchAsync(harness, original, new { })).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await BranchAsync(harness, original, new { messageId = point, checkpointId = Guid.NewGuid() })).Status);
            var (status, body) = await BranchAsync(harness, original, new { messageId = point, requestId = "tap-1" });
            Assert.Equal((HttpStatusCode.Conflict, "files_differ"), (status, body.GetProperty("code").GetString()));
            Assert.EndsWith("so the branch would start without it: model.bin.", body.GetProperty("error").GetString());
            Assert.Single(await harness.Store.ListBranchesAsync(harness.Owner.Id, project, includeRetired: true, Token));

            // The person goes on: the same request, once.
            (status, body) = await BranchAsync(harness, original, new { messageId = point, requestId = "tap-1", acceptFiles = true });
            Assert.True(status == HttpStatusCode.Created, body.GetRawText());
            Assert.Equal("And on", body.GetProperty("draft").GetProperty("content").GetString());
            Assert.Equal(project, body.GetProperty("conversation").GetProperty("projectId").GetGuid());
            var branch = body.GetProperty("conversation").GetProperty("id").GetGuid();
            (status, body) = await BranchAsync(harness, original, new { messageId = point, requestId = "tap-1", acceptFiles = true });
            Assert.Equal((HttpStatusCode.OK, branch), (status, body.GetProperty("conversation").GetProperty("id").GetGuid()));
            var files = await PreparedAsync(harness, branch);
            Assert.Equal(("second\n", false), (await ReadAsync(files, "parser.txt"), File.Exists(Path.Combine(files, "model.bin"))));

            // Where it started is a checkpoint of its own, counted from the last one that came along, and no change for a pull request.
            var listed = (await GetJsonAsync(harness, $"/api/conversations/{branch}/checkpoints")).GetProperty("checkpoints").EnumerateArray().ToList();
            Assert.Equal(["Branched here, some files differ"], listed.Where(item => item.GetProperty("branchStart").GetBoolean())
                .Select(item => item.GetProperty("label").GetString()));
            var started = await GetJsonAsync(harness, $"/api/conversations/{branch}/checkpoints/{listed[0].GetProperty("id").GetGuid()}/diff");
            Assert.Equal(("previous", ""), (started.GetProperty("base").GetString(), started.GetProperty("diff").GetString()));
            var summaries = (await new CodingUpstreamDirectory(harness.Store, harness.Service.Engine).FindConversationBranchAsync(harness.Owner.Id, branch, Token))!;
            Assert.DoesNotContain(CodingService.BranchedLabels, label => JsonSerializer.Serialize(summaries).Contains(label, StringComparison.Ordinal));

            // The original goes, with its worktree and refs, and git collects.
            using (var deleted = await harness.Client.DeleteAsync($"/api/conversations/{original}", Token)) Assert.True(deleted.IsSuccessStatusCode, deleted.StatusCode.ToString());
            var root = ExecRootDescriptor.Project(harness.Owner.Id, agent, project);
            var maintenance = harness.Factory.Services.GetRequiredService<CodingMaintenance>();
            await maintenance.ReconcileAsync(harness.Owner.Id, project, root, harness.Clock.GetUtcNow().UtcDateTime, Token);
            Assert.False(Directory.Exists(worktree));
            await GitAsync(harness, root, "gc", "--quiet", "--prune=now");
            var turns = listed.Where(item => item.GetProperty("kind").GetString() == "turn" && !item.GetProperty("branchStart").GetBoolean()).ToList();
            Assert.Equal(2, turns.Count);
            Assert.Contains("+second", (await GetJsonAsync(harness, $"/api/conversations/{branch}/checkpoints/{turns[0].GetProperty("id").GetGuid()}/diff"))
                .GetProperty("diff").GetString());
            using (var rewound = await harness.Client.PostAsJsonAsync($"/api/conversations/{branch}/rewind",
                       new { checkpointId = turns[1].GetProperty("id").GetGuid(), scope = "files" }, Token))
                Assert.True(rewound.IsSuccessStatusCode, await rewound.Content.ReadAsStringAsync(Token));
            Assert.Equal("first\n", await ReadAsync(files, "parser.txt"));
            Assert.Equal(["Write the parser", "Done.", "Go on", "Done."], (await MessagesAsync(harness, branch)).Select(message => message.GetProperty("content").GetString()));
        }

        [PostgreSqlFact]
        public async Task ARemovedWorktreesFilesComeFromItsArchiveAndARestartFinishesThePreparation()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-branch-archive");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, original) = await ProjectWithConversationAsync(harness, agent);
            await TurnAsync(harness, original, "Write the parser", ("parser.txt", "first\n"));
            var worktree = harness.Service.Worktree((await harness.Store.GetBranchAsync(harness.Owner.Id, original, Token))!).ServerPath;
            await WriteAsync(worktree, "notes.txt", "by hand\n");
            await ExecuteAsync(harness, "UPDATE project_branches SET status = 'merged' WHERE conversation_id = @id;", ("id", original));
            var root = ExecRootDescriptor.Project(harness.Owner.Id, agent, project);
            Assert.Equal(1, await harness.Factory.Services.GetRequiredService<CodingMaintenance>()
                .ReconcileAsync(harness.Owner.Id, project, root, harness.Clock.GetUtcNow().UtcDateTime, Token));

            var (status, body) = await BranchAsync(harness, original, new { messageId = (await MessagesAsync(harness, original))[^1].GetProperty("id").GetGuid() });
            Assert.True(status == HttpStatusCode.Created, body.GetRawText());
            var branch = body.GetProperty("conversation").GetProperty("id").GetGuid();
            var files = await PreparedAsync(harness, branch);
            Assert.Equal(("first\n", "by hand\n"), (await ReadAsync(files, "parser.txt"), await ReadAsync(files, "notes.txt")));

            // The server stopped before the worktree was made: the next one makes it without waiting for a message.
            var start = (await harness.Store.ListCheckpointsAsync(harness.Owner.Id, branch, 1, null, Token))[0];
            await harness.Service.Engine.RemoveWorktreeAsync(root, branch, Token);
            await GitAsync(harness, root, "update-ref", "-d", start.RefName!);
            await ExecuteAsync(harness, """
                UPDATE project_branches SET worktree_state = 'pending' WHERE conversation_id = @id;
                UPDATE coding_checkpoints SET ref_name = NULL WHERE id = @start;
                """, ("id", branch), ("start", start.Id));
            Assert.False(Directory.Exists(files));
            await harness.Service.ResumePreparationsAsync(harness.Owner.Id, Token);
            Assert.Equal("by hand\n", await ReadAsync(await PreparedAsync(harness, branch), "notes.txt"));
            Assert.Equal(start.CommitSha, await GitAsync(harness, root, "rev-parse", start.RefName!));

            // It stopped at the very last step, with everything made: the branch must not stay "Preparing the files…".
            await ExecuteAsync(harness, "UPDATE project_branches SET worktree_state = 'pending' WHERE conversation_id = @id;", ("id", branch));
            await harness.Service.ResumePreparationsAsync(harness.Owner.Id, Token);
            await PreparedAsync(harness, branch);
        }

        [PostgreSqlFact]
        public async Task CollectingGarbageKeepsWhatABranchThatCouldNotBePreparedStartsWith()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-branch-pack");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, original) = await ProjectWithConversationAsync(harness, agent);
            await TurnAsync(harness, original, "Write the parser", ("parser.txt", "first\n"));
            var worktree = harness.Service.Worktree((await harness.Store.GetBranchAsync(harness.Owner.Id, original, Token))!).ServerPath;
            await WriteAsync(worktree, "notes.txt", "by hand\n");
            var (_, body) = await BranchAsync(harness, original, new { messageId = (await MessagesAsync(harness, original))[^1].GetProperty("id").GetGuid() });
            var branch = body.GetProperty("conversation").GetProperty("id").GetGuid();
            await PreparedAsync(harness, branch);

            // Its worktree could not be made, three weeks ago: no ref of the branch exists, and the original's are gone.
            var root = ExecRootDescriptor.Project(harness.Owner.Id, agent, project);
            var made = (await harness.Store.GetBranchAsync(harness.Owner.Id, branch, Token))!;
            await harness.Service.Engine.RemoveWorktreeAsync(root, branch, Token);
            foreach (var reference in (await GitAsync(harness, root, "for-each-ref", "--format=%(refname)", "refs/harness/", $"refs/heads/{made.BranchName}")).Split('\n'))
                await GitAsync(harness, root, "update-ref", "-d", reference);
            await ExecuteAsync(harness, """
                UPDATE project_branches SET worktree_state = 'pending', worktree_error = 'The share is offline.' WHERE conversation_id = @id;
                UPDATE coding_checkpoints SET ref_name = NULL WHERE conversation_id = @id AND label = 'Branched here';
                UPDATE coding_maintenance SET due_at = CASE task WHEN 'pack' THEN '2000-01-01'::timestamptz ELSE 'infinity' END WHERE project_id = @project;
                """, ("id", branch), ("project", project));
            var objects = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(worktree))!, ExecutionRootLayout.RepositoryDirectory, "objects");
            foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-21));
            }
            Assert.True(await harness.Factory.Services.GetRequiredService<CodingMaintenance>().RunOneAsync(Token, project));

            var files = harness.Service.Worktree(await harness.Service.EnsureWorktreeAsync(made with { WorktreeState = "pending" }, Token)).ServerPath;
            Assert.Equal(("first\n", "by hand\n"), (await ReadAsync(files, "parser.txt"), await ReadAsync(files, "notes.txt")));
        }

        [PostgreSqlFact]
        public async Task AtAMessageFromBeforeAChatWasInTheProjectItsFirstFilesAreOffered()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-branch-moved");
            var agent = await CreateAgentAsync(harness.Client);
            var chat = await CreateChatAsync(harness, agent, "Site rebuild");
            await WriteAsync(Path.Combine(harness.OwnerRoot, agent.ToString("D")), "site/index.html", "one\n");
            await FinishRunAsync(harness, await AdmitTurnAsync(harness, chat, "Look at the site"));
            await FinishRunAsync(harness, await AdmitTurnAsync(harness, chat, "Rebuild it"));
            using (var moved = await harness.Client.PostAsJsonAsync("/api/projects",
                       new { name = "Site", import = new { conversationId = chat, path = "site" } }, Token))
                Assert.True(moved.StatusCode == HttpStatusCode.Created, await moved.Content.ReadAsStringAsync(Token));
            await TurnAsync(harness, chat, "Change the title", ("index.html", "two\n"));
            var messages = await MessagesAsync(harness, chat);
            var before = messages.Single(message => message.GetProperty("content").GetString() == "Rebuild it").GetProperty("id").GetGuid();

            var (status, body) = await BranchAsync(harness, chat, new { messageId = before });
            Assert.Equal((HttpStatusCode.Conflict, "At this message the chat was not in the project yet, so the branch would start with the project's first files."),
                (status, body.GetProperty("error").GetString()));
            (_, body) = await BranchAsync(harness, chat, new { messageId = before, acceptFiles = true });
            Assert.Equal("one\n", await ReadAsync(await PreparedAsync(harness, body.GetProperty("conversation").GetProperty("id").GetGuid()), "index.html"));
            (_, body) = await BranchAsync(harness, chat, new { messageId = messages[^1].GetProperty("id").GetGuid() });
            Assert.Equal("two\n", await ReadAsync(await PreparedAsync(harness, body.GetProperty("conversation").GetProperty("id").GetGuid()), "index.html"));
        }
    }
}

using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerContextToolsTests
{

    /// <summary>One of RunWorkerContextToolsTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerContextToolsProjectInstructionCases
    {
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AdoptedCompactionRedeliversRootInstructionsOnceAndKeepsRetainedNestedResults(bool native)
        {
            await using var fixture = await Fixture.CreateAsync(native: native, largeHistory: true);
            var ct = TestContext.Current.CancellationToken;
            var root = fixture.Workspaces.EnsureAgentWorkspace(fixture.User.Id, fixture.AgentId);
            await File.WriteAllTextAsync(Path.Combine(root, "AGENTS.md"), "ROOT_RULE\n", ct);
            Directory.CreateDirectory(Path.Combine(root, "pkg"));
            await File.WriteAllTextAsync(Path.Combine(root, "pkg", "AGENTS.md"), "NESTED_RULE\n", ct);
            await File.WriteAllTextAsync(Path.Combine(root, "pkg", "file.txt"), "content\n", ct);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = fixture.Maintenance(metrics, broadcaster, compactable: true);
            var read = new HarnessToolCall("read-before", FileTools.ReadName, "{\"path\":\"pkg/file.txt\"}");
            var again = new HarnessToolCall("read-after", FileTools.ReadName, "{\"path\":\"pkg/file.txt\"}");
            var compact = new HarnessToolCall("successful-compact", ContextTools.CompactName,
                "{\"hint\":\"Preserve the prior requirement.\"}");
            var turns = 0;
            string? firstRead = null, secondRead = null;
            var executor = new Executor(fixture.Claim.ProviderType, async request =>
            {
                turns++;
                var carrier = Assert.Single(request.Messages, message => message.Content?.Contains("ROOT_RULE", StringComparison.Ordinal) == true);
                Assert.Equal(HarnessMessageKind.User, carrier.Kind);
                // An agent without a status also gets its task ledger before the user's message.
                Assert.Contains("[Harness project instructions]\n", carrier.Content, StringComparison.Ordinal);
                Assert.EndsWith("\n\nACTIVE_SOURCE_MARKER " + new string('a', 30_000), carrier.Content, StringComparison.Ordinal);
                if (turns == 1)
                {
                    Assert.Contains(request.Messages, message => message.Content?.Contains("OLD_SOURCE_MARKER", StringComparison.Ordinal) == true);
                    if (!native) return Tools(read, compact);
                    firstRead = (await request.OrderedToolCallback!(new(read, []), ct)).Content;
                    Assert.True((await request.OrderedToolCallback!(new(compact, []), ct)).ContextCheckpointRequested);
                    return Done(native: true) with { AssistantContent = "", ContextCheckpoint = true };
                }
                if (turns == 2)
                {
                    // The adopted compaction is a new window: one fresh baseline at the
                    // retained input, and the retained read still carries its nested file.
                    // The summary ends with the user's messages from it; the message itself is gone.
                    Assert.DoesNotContain(request.Messages, message => message.Content?.Contains("OLD_SOURCE_MARKER", StringComparison.Ordinal) == true
                        && !message.Content.Contains(TaskLedgerTexts.SummaryHeader, StringComparison.Ordinal));
                    Assert.Contains(request.Messages, message => message.Content?.Contains(Metrics.Summary, StringComparison.Ordinal) == true);
                    var retained = Assert.Single(request.Messages, message => message.Content?.Contains("NESTED_RULE", StringComparison.Ordinal) == true);
                    Assert.Equal((HarnessMessageKind.ToolResult, "read-before"), (retained.Kind, retained.ToolCallId));
                    firstRead ??= retained.Content;
                    if (!native) return Tools(again);
                    secondRead = (await request.OrderedToolCallback!(new(again, []), ct)).Content;
                    return Done(native);
                }
                secondRead = Assert.Single(request.Messages, message => message.ToolCallId == "read-after").Content;
                return Done(native);
            });

            await fixture.ExecuteAsync(executor, native ? null : metrics, maintenance, native);

            Assert.Equal(native ? 2 : 3, turns);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
            Assert.Contains(ProjectInstructions.ResultProperty, firstRead, StringComparison.Ordinal);
            Assert.DoesNotContain(ProjectInstructions.ResultProperty, secondRead, StringComparison.Ordinal);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(ct);
            await using var frames = new NpgsqlCommand("""
                SELECT count(*), count(DISTINCT f.window_key) FROM project_instruction_frames f WHERE f.run_id=@run
                """, connection);
            frames.Parameters.AddWithValue("run", fixture.Claim.Id);
            await using var reader = await frames.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            // The pre-compaction frame was retired when the new window recorded its own.
            Assert.Equal((1L, 1L), (reader.GetInt64(0), reader.GetInt64(1)));
        }

        // The SSH host frame belongs to a context window like the instruction frame, so a compaction the run
        // adopts mid-run delivers it again at the retained input; before, only the instruction frames were.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AdoptedCompactionRedeliversTheSshHostFrame(bool native)
        {
            await using var fixture = await Fixture.CreateAsync(native: native, largeHistory: true);
            var ct = TestContext.Current.CancellationToken;
            await using var relay = new SshProxyRelay(NullLogger<SshProxyRelay>.Instance);
            var store = new SshStore(fixture.ConnectionString);
            var ssh = new SshService(store, new CredentialProtector(RandomNumberGenerator.GetBytes(32)), new SshSessions(relay),
                NullLogger<SshService>.Instance);
            var (material, publicKey) = SshKeys.Generate(SshKeys.GenerateEd25519);
            var keyId = Guid.NewGuid();
            await store.CreateKeyAsync(fixture.User.Id, keyId, "frame-key", publicKey, ssh.ProtectKey(keyId, material), "generated", ct);
            await store.CreateHostAsync(fixture.User.Id, Guid.NewGuid(),
                new("frame-router", "127.0.0.1", 22, "admin", keyId, "linux", ["edge"], "test host", true), ct);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = fixture.Maintenance(metrics, broadcaster, compactable: true);
            var compact = new HarnessToolCall("successful-compact", ContextTools.CompactName,
                "{\"hint\":\"Preserve the prior requirement.\"}");
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, async request =>
            {
                turns++;
                var carrier = Assert.Single(request.Messages, message => message.Content?.Contains(SshFrames.BlockOpen, StringComparison.Ordinal) == true);
                Assert.Equal(HarnessMessageKind.User, carrier.Kind);
                Assert.Contains("frame-router", carrier.Content, StringComparison.Ordinal);
                Assert.Contains(request.Tools!, tool => tool.Name == SshTool.Name);
                if (turns == 1)
                {
                    Assert.Contains(request.Messages, message => message.Content?.Contains("OLD_SOURCE_MARKER", StringComparison.Ordinal) == true);
                    if (!native) return Tools(compact);
                    Assert.True((await request.OrderedToolCallback!(new(compact, []), ct)).ContextCheckpointRequested);
                    return Done(native: true) with { AssistantContent = "", ContextCheckpoint = true };
                }
                // The summary ends with the user's messages from it; the message itself is gone.
                Assert.DoesNotContain(request.Messages, message => message.Content?.Contains("OLD_SOURCE_MARKER", StringComparison.Ordinal) == true
                    && !message.Content.Contains(TaskLedgerTexts.SummaryHeader, StringComparison.Ordinal));
                return Done(native);
            });

            await fixture.ExecuteAsync(executor, native ? null : metrics, maintenance, native, ssh: ssh);

            Assert.Equal(2, turns);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(ct);
            await using var frames = new NpgsqlCommand("SELECT count(*) FROM ssh_frames WHERE run_id=@run", connection);
            frames.Parameters.AddWithValue("run", fixture.Claim.Id);
            // The pre-compaction frame was retired when the new window recorded its own.
            Assert.Equal(1L, (long)(await frames.ExecuteScalarAsync(ct))!);
        }
    }
}

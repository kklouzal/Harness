using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ManagedBrowserDeletionPostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData(false, false, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    public async Task DeleteWaitsForBothProofsAndRetainsRowsUntilRetry(bool agent, bool settled, bool retired, bool hasFailure)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"browser-delete-{Guid.NewGuid():N}", "Browser deletion owner"));
        var workspace = Path.Combine(Path.GetTempPath(), $"harness-browser-delete-{Guid.NewGuid():N}");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<PlaywrightScopeCloseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new DeletionRuntime(async (_, _, _) =>
        {
            entered.TrySetResult();
            return await release.Task;
        });
        Task<HttpResponseMessage>? deletion = null;
        DatabaseApplicationFactory? factory = null;
        HttpClient? client = null;
        Exception? primary = null;
        try
        {
            factory = CreateFactory(cs, owner, workspace, runtime);
            client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            runtime.SetOwners((conversation.AgentId, conversation.Id));
            var path = agent ? $"/api/agents/{conversation.AgentId}" : $"/api/conversations/{conversation.Id}";
            deletion = client.DeleteAsync(path);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(deletion.IsCompleted);
            Assert.True(await ConversationExists(cs, conversation.Id));
            Assert.False(Directory.Exists(Path.Combine(workspace, conversation.AgentId.ToString("D"))));
            Assert.Equal((conversation.AgentId, agent ? (Guid?)null : conversation.Id), Assert.Single(runtime.Scopes));

            release.TrySetResult(new(settled, retired, 1, true, hasFailure ? "private runtime diagnostics must stay private" : null));
            using (var failed = await deletion.WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
                var answer = await failed.Content.ReadAsStringAsync();
                Assert.DoesNotContain("private runtime diagnostics", answer, StringComparison.Ordinal);
                Assert.Contains("Cannot delete until browser cleanup is confirmed.", answer, StringComparison.Ordinal);
            }
            Assert.True(await ConversationExists(cs, conversation.Id));
            Assert.False(Directory.Exists(Path.Combine(workspace, conversation.AgentId.ToString("D"))));

            runtime.Close = (_, _, _) => Task.FromResult(new PlaywrightScopeCloseResult(true, true, 1, true));
            using (var accepted = await client.DeleteAsync(path))
                Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
            Assert.False(await ConversationExists(cs, conversation.Id));
            Assert.Equal(settled && retired ? 1 : 2, runtime.Scopes.Count);
            Assert.False(Directory.Exists(Path.Combine(workspace, conversation.AgentId.ToString("D"))));
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            release.TrySetResult(new(false, false, 1, true, "Fixture teardown"));
            var cleanupFailures = new List<Exception>();
            async Task Cleanup(Func<Task> operation)
            {
                try { await operation(); }
                catch (Exception failure) { cleanupFailures.Add(failure); }
            }
            await Cleanup(async () => { if (deletion is not null) using (await deletion) { } });
            await Cleanup(() => { client?.Dispose(); return Task.CompletedTask; });
            await Cleanup(async () => { if (factory is not null) await factory.DisposeAsync(); });
            await Cleanup(() => PostgresTestSupport.DeleteUsers(cs, owner.Id));
            await Cleanup(() =>
            {
                if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
                return Task.CompletedTask;
            });
            if (cleanupFailures.Count > 0)
                throw new AggregateException(primary is null ? cleanupFailures : [primary, .. cleanupFailures]);
        }
    }

    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MissingAuthorityNeverClosesBrowsersAndTransportFailurePreservesRows(bool agent, bool malformed)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"browser-delete-failure-{Guid.NewGuid():N}", "Browser deletion owner"));
        var runtime = new DeletionRuntime((_, _, _) =>
            Task.FromException<PlaywrightScopeCloseResult>(malformed
                ? new JsonException("private runtime transport detail") : new IOException("private runtime transport detail")));
        try
        {
            await using var factory = CreateFactory(cs, owner, null, runtime);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            runtime.SetOwners((conversation.AgentId, conversation.Id));
            var absent = agent ? $"/api/agents/{Guid.NewGuid()}" : $"/api/conversations/{Guid.NewGuid()}";
            using (var missing = await client.DeleteAsync(absent)) Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Empty(runtime.Scopes);

            var path = agent ? $"/api/agents/{conversation.AgentId}" : $"/api/conversations/{conversation.Id}";
            using (var failed = await client.DeleteAsync(path))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
                Assert.DoesNotContain("private runtime transport detail", await failed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            Assert.Single(runtime.Scopes);
            Assert.True(await ConversationExists(cs, conversation.Id));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task ParentDeletionRetainsLateChildAndClosesOnlyTheActualDelegatedTree()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"browser-delete-child-{Guid.NewGuid():N}", "Browser deletion owner",
            "http://stub/prefix/", "test-model", "1"));
        var physical = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new DeletionRuntime((_, _, _) => Task.FromResult(new PlaywrightScopeCloseResult(true, true, 1, true)));
        RunExecutionSettlement? settlement = null;
        RunExecutionSettlement.Execution? lease = null;
        DatabaseApplicationFactory? factory = null;
        HttpClient? client = null;
        Exception? primary = null;
        try
        {
            factory = CreateFactory(cs, owner, null, runtime);
            client = factory.CreateClient();
            var parent = await PostgresTestSupport.CreateConversation(client);
            var child = Guid.NewGuid();
            var sibling = Guid.NewGuid();
            var parentRun = Guid.NewGuid();
            var childRun = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var clock = new NpgsqlCommand("SELECT clock_timestamp()", connection);
                var lifecycle = Assert.IsType<DateTime>(await clock.ExecuteScalarAsync());
                await using var command = new NpgsqlCommand("""
                    INSERT INTO conversations(id,owner_user_id,agent_id,title)
                    VALUES(@child,@owner,@agent,'Delegated browser'),(@sibling,@owner,@agent,'Unrelated browser');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,started_at,completed_at)
                    VALUES(@parent_run,@owner,@parent,'succeeded',@lifecycle,@lifecycle,@lifecycle),
                          (@child_run,@owner,@child,'queued',@lifecycle,NULL,NULL);
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,
                        requested_at,started_at,completed_at,exit_code)
                    VALUES(@tool,@owner,@agent,@parent,@parent_run,1,1,'delegate',gen_random_uuid(),
                        'subagent_create','{}','subagent_create','succeeded',@lifecycle,@lifecycle,@lifecycle,0);
                    INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id) VALUES(@child_run,@owner,@parent,@parent,@child,'task-1','Delegated browser',@tool);
                    INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,
                        parent_execution_scope_id,child_conversation_id,member_id,created_at,settled_at,reported_at)
                    SELECT @child_run,@owner,@parent,@parent_run,execution_scope_id,@child,@child_run,
                        @lifecycle,@lifecycle,@lifecycle FROM runs WHERE id=@parent_run;
                    """, connection);
                command.Parameters.AddWithValue("lifecycle", lifecycle);
                command.Parameters.AddWithValue("child", child);
                command.Parameters.AddWithValue("sibling", sibling);
                command.Parameters.AddWithValue("parent_run", parentRun);
                command.Parameters.AddWithValue("child_run", childRun);
                command.Parameters.AddWithValue("parent", parent.Id);
                command.Parameters.AddWithValue("agent", parent.AgentId);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("tool", Guid.NewGuid());
                await command.ExecuteNonQueryAsync();
            }
            runtime.SetOwners((parent.AgentId, parent.Id), (parent.AgentId, child), (parent.AgentId, sibling));
            settlement = factory.Services.GetRequiredService<RunExecutionSettlement>();
            lease = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(cs, () => { }));
            Assert.Equal(childRun, lease.Claim.Id);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var terminal = new NpgsqlCommand(
                    "UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run", connection);
                terminal.Parameters.AddWithValue("run", childRun);
                Assert.Equal(1, await terminal.ExecuteNonQueryAsync());
            }
            await settlement.RetireAsync(lease, _ => physical.Task, TimeSpan.Zero, CancellationToken.None,
                () => { }, () => confirmed.TrySetResult(), failure => Task.FromException(failure));
            lease.Dispose();
            using (var guarded = await client.DeleteAsync($"/api/conversations/{parent.Id}"))
                Assert.Equal(HttpStatusCode.Conflict, guarded.StatusCode);
            Assert.Empty(runtime.Scopes);
            Assert.True(await ConversationExists(cs, child));
            Assert.True(await ConversationExists(cs, parent.Id));

            physical.TrySetResult();
            await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(settlement.HoldsConversation(child));
            runtime.Close = (_, conversation, _) => Task.FromResult(conversation == child
                ? new PlaywrightScopeCloseResult(true, true, 1, true, "private child cleanup error")
                : new PlaywrightScopeCloseResult(true, true, 1, true));
            using (var failed = await client.DeleteAsync($"/api/conversations/{parent.Id}"))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
                Assert.DoesNotContain("private child cleanup error", await failed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            Assert.Contains((parent.AgentId, (Guid?)child), runtime.Scopes);
            Assert.DoesNotContain(runtime.Scopes, scope => scope.Conversation == sibling || scope.Conversation is null);
            Assert.True(await ConversationExists(cs, child));
            Assert.True(await ConversationExists(cs, parent.Id));

            runtime.Close = (_, _, _) => Task.FromResult(new PlaywrightScopeCloseResult(true, true, 1, true));
            using (var deleted = await client.DeleteAsync($"/api/conversations/{parent.Id}"))
                Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.Equal(new[] { parent.Id, child }.Order(), runtime.Scopes.Select(scope => scope.Conversation!.Value).Distinct().Order());
            Assert.DoesNotContain(runtime.Scopes, scope => scope.Conversation == sibling || scope.Conversation is null);
            Assert.All(runtime.Scopes, scope => Assert.Equal(parent.AgentId, scope.Agent));
            Assert.False(await ConversationExists(cs, child));
            Assert.False(await ConversationExists(cs, parent.Id));
            Assert.True(await ConversationExists(cs, sibling));
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            physical.TrySetResult();
            lease?.Dispose();
            var failures = new List<Exception>();
            async Task Cleanup(Func<Task> operation)
            {
                try { await operation(); }
                catch (Exception failure) { failures.Add(failure); }
            }
            await Cleanup(async () => { if (settlement is not null) await settlement.DrainRetirementsAsync(); });
            await Cleanup(() => { client?.Dispose(); return Task.CompletedTask; });
            await Cleanup(async () => { if (factory is not null) await factory.DisposeAsync(); });
            await Cleanup(() => PostgresTestSupport.DeleteUsers(cs, owner.Id));
            if (failures.Count > 0)
                throw new AggregateException(primary is null ? failures : [primary, .. failures]);
        }
    }

    // A deletion's cascade deletes its teams' members, so it takes their team locks before any row, as every team writer does
    // (SubagentStore.LockTeamsAsync). Here a retirement sweep holds the team lock and its member's row, then key-shares the
    // parent conversation (its wake insert). A deletion that locked the conversation first and cascaded into the member's row
    // would deadlock with it (40P01): PostgreSQL aborts one side, the user's deletion or the sweep.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletionTakesTheTeamLocksBeforeTheRowsItsCascadeReaches(bool agent)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"team-delete-{Guid.NewGuid():N}", "Team deletion owner"));
        var runtime = new DeletionRuntime((_, _, _) => Task.FromResult(new PlaywrightScopeCloseResult(true, true, 1, true)));
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var factory = CreateFactory(cs, owner, null, runtime);
            using var client = factory.CreateClient();
            var parent = await PostgresTestSupport.CreateConversation(client);
            var child = Guid.NewGuid();
            var member = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await using var command = new NpgsqlCommand("""
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@child,@owner,@agent,'Idle member');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at)
                    VALUES(@parent_run,@owner,@parent,'succeeded',clock_timestamp(),clock_timestamp()),
                          (@member,@owner,@child,'succeeded',clock_timestamp(),clock_timestamp());
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,command,status,requested_at,started_at,completed_at,exit_code)
                    VALUES(@tool,@owner,@agent,@parent,@parent_run,1,1,'delegate','subagent','succeeded',
                        clock_timestamp(),clock_timestamp(),clock_timestamp(),0);
                    INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id)
                    VALUES(@member,@owner,@parent,@parent,@child,'idle-1','Idle member',@tool);
                    INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,parent_execution_scope_id,
                        child_conversation_id,member_id,settled_at,reported_at)
                    SELECT @member,@owner,@parent,@parent_run,execution_scope_id,@child,@member,clock_timestamp(),clock_timestamp()
                    FROM runs WHERE id=@parent_run;
                    """, connection);
                command.Parameters.AddWithValue("child", child);
                command.Parameters.AddWithValue("member", member);
                command.Parameters.AddWithValue("parent_run", Guid.NewGuid());
                command.Parameters.AddWithValue("parent", parent.Id);
                command.Parameters.AddWithValue("agent", parent.AgentId);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("tool", Guid.NewGuid());
                await command.ExecuteNonQueryAsync(token);
            }
            Task<HttpResponseMessage> deletion;
            await using (var sweep = new NpgsqlConnection(cs))
            {
                await sweep.OpenAsync(token);
                await using var transaction = await sweep.BeginTransactionAsync(token);
                await SubagentStore.LockTeamAsync(sweep, transaction, parent.Id, token);
                await using (var command = new NpgsqlCommand(
                    "SET LOCAL lock_timeout='10s'; SELECT 1 FROM team_members WHERE id=@member FOR NO KEY UPDATE;", sweep, transaction))
                {
                    command.Parameters.AddWithValue("member", member);
                    await command.ExecuteNonQueryAsync(token);
                }
                deletion = client.DeleteAsync(agent ? $"/api/agents/{parent.AgentId}" : $"/api/conversations/{parent.Id}", token);
                await Task.Delay(500, token);
                Assert.False(deletion.IsCompleted);
                await using (var command = new NpgsqlCommand("SELECT 1 FROM conversations WHERE id=@parent FOR KEY SHARE;", sweep, transaction))
                {
                    command.Parameters.AddWithValue("parent", parent.Id);
                    await command.ExecuteNonQueryAsync(token);
                }
                await transaction.CommitAsync(token);
            }
            using (var deleted = await deletion.WaitAsync(TimeSpan.FromSeconds(10), token))
                Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.False(await ConversationExists(cs, parent.Id));
            Assert.False(await ConversationExists(cs, child));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // A subagent that waits for its own subagents is itself settled while they work: the deletion looks at every depth.
    [PostgreSqlFact]
    public async Task ASubagentBelowASettledOneKeepsTheConversation()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"nested-delete-{Guid.NewGuid():N}", "Nested deletion owner"));
        var runtime = new DeletionRuntime((_, _, _) => Task.FromResult(new PlaywrightScopeCloseResult(true, true, 1, true)));
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var factory = CreateFactory(cs, owner, null, runtime);
            using var client = factory.CreateClient();
            var parent = await PostgresTestSupport.CreateConversation(client);
            var nested = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var command = new NpgsqlCommand("""
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@child,@owner,@agent,'Waiting member'),(@grandchild,@owner,@agent,'Working member');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at)
                VALUES(@parent_run,@owner,@parent,'succeeded',clock_timestamp(),clock_timestamp()),
                      (@member,@owner,@child,'succeeded',clock_timestamp(),clock_timestamp()),
                      (@nested,@owner,@grandchild,'succeeded',clock_timestamp(),clock_timestamp());
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,command,status,requested_at,started_at,completed_at,exit_code)
                VALUES(@tool,@owner,@agent,@parent,@parent_run,1,1,'delegate','subagent','succeeded',clock_timestamp(),clock_timestamp(),clock_timestamp(),0),
                      (@nested_tool,@owner,@agent,@child,@member,1,1,'delegate','subagent','succeeded',clock_timestamp(),clock_timestamp(),clock_timestamp(),0);
                INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,parent_member_id,depth,conversation_id,handle,title,creation_tool_id)
                VALUES(@member,@owner,@parent,@parent,NULL,1,@child,'waiting-1','Waiting member',@tool),
                      (@nested,@owner,@parent,@child,@member,2,@grandchild,'working-1','Working member',@nested_tool);
                INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,parent_execution_scope_id,
                    child_conversation_id,member_id,settled_at,reported_at)
                SELECT @member,@owner,@parent,id,execution_scope_id,@child,@member,clock_timestamp(),clock_timestamp() FROM runs WHERE id=@parent_run
                UNION ALL SELECT @nested,@owner,@child,id,execution_scope_id,@grandchild,@nested,NULL,NULL FROM runs WHERE id=@member;
                """, connection))
            {
                command.Parameters.AddWithValue("child", Guid.NewGuid());
                command.Parameters.AddWithValue("grandchild", Guid.NewGuid());
                command.Parameters.AddWithValue("member", Guid.NewGuid());
                command.Parameters.AddWithValue("nested", nested);
                command.Parameters.AddWithValue("parent_run", Guid.NewGuid());
                command.Parameters.AddWithValue("parent", parent.Id);
                command.Parameters.AddWithValue("agent", parent.AgentId);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("tool", Guid.NewGuid());
                command.Parameters.AddWithValue("nested_tool", Guid.NewGuid());
                await command.ExecuteNonQueryAsync(token);
            }
            using (var refused = await client.DeleteAsync($"/api/conversations/{parent.Id}", token))
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            await using (var settle = new NpgsqlCommand("UPDATE subagent_tasks SET settled_at=clock_timestamp(),reported_at=clock_timestamp() WHERE id=@nested", connection))
            {
                settle.Parameters.AddWithValue("nested", nested);
                Assert.Equal(1, await settle.ExecuteNonQueryAsync(token));
            }
            using (var deleted = await client.DeleteAsync($"/api/conversations/{parent.Id}", token))
                Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static DatabaseApplicationFactory CreateFactory(string cs, CurrentUser user, string? workspace,
        DeletionRuntime runtime) => new(cs, user, workspace, services =>
        {
            services.RemoveAll<IOwnerRuntimes>();
            services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(runtime));
        });

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CronDeletionKeepsItsHistoryUntilNativeRetirementIsConfirmed(bool operationalFailure)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"cron-browser-delete-{Guid.NewGuid():N}", "Cron browser deletion");
        var owner = await TestDatabase.InitializeAsync(config);
        var runtime = new DeletionRuntime((_, _, _) => Task.FromResult(operationalFailure
            ? new PlaywrightScopeCloseResult(true, true, 1, true, "private scheduled browser failure")
            : new PlaywrightScopeCloseResult(false, false, 1, true)));
        try
        {
            await using var factory = CreateFactory(cs, owner, null, runtime);
            using var client = factory.CreateClient();
            var sibling = await PostgresTestSupport.CreateConversation(client);
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config).GetDefaultChatAsync(owner.Id, default));
            var store = factory.Services.GetRequiredService<CronJobStore>();
            var created = await store.CreateAsync(owner.Id, sibling.AgentId,
                new("Scheduled browser fixture", 60, 60, false, false, provider, provider.Model, null), DateTime.UtcNow, default);
            Assert.Equal(CronMutationStatus.Succeeded, created.Status);
            var jobId = created.Job!.Id;
            Guid conversation;
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("SELECT conversation_id FROM cron_jobs WHERE id=@id", connection);
                command.Parameters.AddWithValue("id", jobId);
                conversation = Assert.IsType<Guid>(await command.ExecuteScalarAsync());
            }
            runtime.SetOwners((sibling.AgentId, conversation), (sibling.AgentId, sibling.Id));
            using (var rejected = await client.DeleteAsync($"/api/cron-jobs/{jobId}"))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
                Assert.DoesNotContain("private scheduled browser failure", await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            Assert.True(await ConversationExists(cs, conversation));
            Assert.Equal(jobId, Assert.Single((await store.ListAsync(owner.Id, sibling.AgentId, default))!).Id);
            Assert.Equal((sibling.AgentId, (Guid?)conversation), Assert.Single(runtime.Scopes));
            runtime.Close = (_, _, _) => Task.FromResult(new PlaywrightScopeCloseResult(true, true, 1, true));
            using (var accepted = await client.DeleteAsync($"/api/cron-jobs/{jobId}"))
                Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
            Assert.False(await ConversationExists(cs, conversation));
            Assert.True(await ConversationExists(cs, sibling.Id));
            Assert.Empty((await store.ListAsync(owner.Id, sibling.AgentId, default))!);
            Assert.All(runtime.Scopes, scope => Assert.Equal((sibling.AgentId, (Guid?)conversation), scope));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static async Task<bool> ConversationExists(string cs, Guid id)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM conversations WHERE id=@id)", connection);
        command.Parameters.AddWithValue("id", id);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    // This fixture admits no native operation. Only the scope-control receipt
    // is injected, so HTTP/database ordering is tested independently of native
    // owner proof, which requires separate matching-image integration coverage.
    private sealed class DeletionRuntime(
        Func<Guid, Guid?, CancellationToken, Task<PlaywrightScopeCloseResult>> close) : IExecRuntime
    {
        internal Func<Guid, Guid?, CancellationToken, Task<PlaywrightScopeCloseResult>> Close = close;
        internal ConcurrentQueue<(Guid Agent, Guid? Conversation)> Scopes { get; } = new();
        private readonly ExecFileFence fence = new(Guid.NewGuid(), 0);
        private readonly List<PlaywrightOwnershipSlot> owners = [];
        internal void SetOwners(params (Guid Agent, Guid Conversation)[] scopes)
        {
            owners.Clear();
            owners.AddRange(scopes.Select((scope, index) => new PlaywrightOwnershipSlot(scope.Agent, scope.Conversation,
                "", (ulong)index + 1, 0, true, true, false, false, false, false, false, false, false)));
        }
        public Task<PlaywrightOwnershipCatalog> GetPlaywrightOwnershipAsync(CancellationToken token) =>
            Task.FromResult(new PlaywrightOwnershipCatalog(fence, Array.AsReadOnly(owners.ToArray())));
        public async Task<PlaywrightScopeCloseResult> ClosePlaywrightSessionsAsync(Guid agentId, Guid? conversationId,
            PlaywrightOwnershipCatalog expected, CancellationToken token)
        {
            Assert.Equal(fence, expected.Fence);
            var selected = owners.Where(slot => slot.AgentId == agentId && (conversationId is null || slot.ConversationId == conversationId)).ToArray();
            Assert.NotEmpty(selected);
            Assert.Equal(selected.Select(slot => (slot.SlotId, slot.ActivityRevision)).Order(),
                expected.Owners.Select(slot => (slot.SlotId, slot.ActivityRevision)).Order());
            Scopes.Enqueue((agentId, conversationId));
            var result = await Close(agentId, conversationId, token);
            if (result.ControlAdmitted)
            {
                var ids = selected.Select(slot => slot.SlotId).ToHashSet();
                if (result.SettlementConfirmed && result.ResourcesRetired) owners.RemoveAll(slot => ids.Contains(slot.SlotId));
                else for (var i = 0; i < owners.Count; i++)
                    if (ids.Contains(owners[i].SlotId)) owners[i] = owners[i] with { ActivityRevision = owners[i].ActivityRevision + 1 };
            }
            return result;
        }
        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout,
            Guid executionId, CancellationToken token, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
            int? activeSessionLimit, CancellationToken token) => throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId,
            PlaywrightPageTool.Arguments arguments, CancellationToken token) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset,
            int waitSeconds, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId,
            CancellationToken token) => Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([]);
        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken token) => Task.CompletedTask;
        public Task CloseAllInteractiveSessionsAsync(CancellationToken token) => Task.CompletedTask;
    }
}

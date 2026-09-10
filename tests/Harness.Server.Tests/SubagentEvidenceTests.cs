using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task DelegatedPromptAndReportAreNotPresentedAsFreshHumanRequests()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Finish(child, "succeeded", "The inspected code passed the specified checks.");
            var scope = Assert.IsType<Guid>(await f.Scalar("SELECT execution_scope_id FROM runs WHERE id=@child", ("child", child.Id)));
            var user = Assert.IsType<Guid>(await f.Scalar("SELECT id FROM messages WHERE run_id=@child AND role='user'", ("child", child.Id)));
            var assistant = Assert.IsType<Guid>(await f.Scalar("SELECT id FROM messages WHERE run_id=@child AND role='assistant'", ("child", child.Id)));
            await using var connection = await f.Open();
            await using var transaction = await connection.BeginTransactionAsync(f.Token);
            var prompt = await SkillLearningStore.ReadSourceAsync(connection, transaction, scope,
                new("message", user, DateTime.UtcNow, ""), f.Token);
            var report = await SkillLearningStore.ReadSourceAsync(connection, transaction, scope,
                new("message", assistant, DateTime.UtcNow, ""), f.Token);
            Assert.NotNull(prompt); Assert.NotNull(report);
            Assert.Equal("delegated_instruction", prompt.Value.Origin);
            Assert.StartsWith("delegated_instruction: ", prompt.Value.Content);
            Assert.Equal("delegated_assistant_report", report.Value.Origin);
            Assert.Contains("specified checks", report.Value.Content);
            Assert.Equal(SkillContract.HashContent("Inspect the assigned boundary and report evidence."), prompt.Value.Hash);
        });
    }
}

using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// How a report that does not fit is stored and delivered (LongWakes): the store's side of docs/execution.md, Reports.
public sealed partial class SubagentStoreTests
{
    private static string LongReport(int length) => string.Concat(Enumerable.Range(1, length / 20 + 1).Select(line => $"line {line:D6} 🙂 done\n"))[..(length - 1)] + ".";

    private static ConversationWakeStore Wakes(Fixture f) => new(f.Configuration, new ConversationWakeSignal());

    private static Task EndParentRun(Fixture f, string status = "succeeded") => f.Execute(
        "UPDATE runs SET status=@status,started_at=COALESCE(started_at,created_at),completed_at=clock_timestamp() WHERE id=@run", ("status", status));

    // The turn the scheduler queues for what is due, running; null when nothing starts one.
    private static async Task<RunWorker.RunClaim?> NextWakeTurn(Fixture f)
    {
        if (await Wakes(f).TryQueueDueRunAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, f.Parent.ProviderType, null,
                DateTime.UtcNow.AddSeconds(1), f.Token) is not { } queued) return null;
        await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@next", ("next", queued.RunId));
        return f.Parent = f.Parent with { Id = queued.RunId };
    }

    private static Task<ConversationWakeBoundaryDelivery?> Part(Fixture f, Guid wake, int characters) => Wakes(f).TryDeliverAtProviderBoundaryAsync(
        f.Parent, DateTime.UtcNow.AddSeconds(1), f.Token, passiveOnly: true, room: WakeRoom.None with { PartOf = wake, PartCharacters = characters });

    private static async Task<string> Input(Fixture f) =>
        (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@run AND role='user'"))!;

    [PostgreSqlFact]
    public async Task ALongReportGoesOnWithItsNextPartAfterARestartAUserTurnAndAFailedTurn()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Complete(child, LongReport(100_000));
            var (wake, report) = ((Guid)(await f.Scalar("SELECT id FROM conversation_wakes WHERE source_id=@child", ("child", child.Id)))!,
                (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE source_id=@child", ("child", child.Id)))!);
            await EndParentRun(f);

            // It is longer than a turn's own message may be before its prompt is counted, so the turn starts without it.
            Assert.NotNull(await NextWakeTurn(f));
            Assert.Equal(LongWakes.Announcement, await Input(f));
            var none = await Wakes(f).TryDeliverAtProviderBoundaryAsync(f.Parent, DateTime.UtcNow.AddSeconds(1), f.Token, passiveOnly: true, room: WakeRoom.None);
            Assert.Equal(0, none!.Count);
            Assert.Equal(report, Assert.Single(none.Withheld).Remaining);
            var first = await Part(f, wake, 40_000);
            Assert.Contains($"[Harness event part 1 of 3]\nSubagent: {child.Handle}\n", first!.Content, StringComparison.Ordinal);
            // One part a turn, and nothing starts while that turn works. A native turn gets the rest in its own turns too.
            Assert.Null(await Part(f, wake, 40_000));
            Assert.Equal(0L, await f.AutonomousWakes(f.Parent.ConversationId));
            Assert.Null(await Wakes(f).ReserveSteeringAsync(f.Parent.OwnerUserId, wake, f.Parent.Id, f.Token));

            // The user's next turn goes first and is not held up by the rest.
            await EndParentRun(f);
            Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId));
            await f.NextParentRun();
            await AddParentUserMessage(f);
            Assert.Equal(0, (await Wakes(f).TryDeliverAtProviderBoundaryAsync(f.Parent, DateTime.UtcNow.AddSeconds(1), f.Token, room: WakeRoom.None))!.Count);
            await EndParentRun(f);

            // A turn that fails before it takes its part is not repeated; the part stays for the next turn, whoever starts it.
            Assert.NotNull(await NextWakeTurn(f));
            await EndParentRun(f, "failed");
            Assert.Null(await NextWakeTurn(f));
            await f.NextParentRun();
            await AddParentUserMessage(f);
            var second = await Part(f, wake, 40_000);
            Assert.Contains("[Harness event part 2 of 3]", second!.Content, StringComparison.Ordinal);
            await EndParentRun(f);

            // The rest fits, so it is the last part, whole.
            Assert.NotNull(await NextWakeTurn(f));
            var last = await Wakes(f).TryDeliverAtProviderBoundaryAsync(f.Parent, DateTime.UtcNow.AddSeconds(1), f.Token, passiveOnly: true,
                room: WakeRoom.None with { Counted = new HashSet<Guid> { wake } });
            Assert.Contains("[Harness event part 3 of 3]", last!.Content, StringComparison.Ordinal);
            var ends = (int[])(await f.Scalar("SELECT part_ends FROM conversation_wakes WHERE id=@wake", ("wake", wake)))!;
            Assert.Equal(2, ends.Length);
            Assert.Contains("\n\n" + report[..ends[0]], first.Content, StringComparison.Ordinal);
            Assert.Contains("\n\n" + report[ends[0]..ends[1]], second.Content, StringComparison.Ordinal);
            Assert.Contains("\n\n" + report[ends[1]..], last.Content, StringComparison.Ordinal);

            // A part can be read again, exactly as it came.
            var shown = await f.Status($"{child.Handle}#2");
            Assert.Equal(report[ends[0]..ends[1]], Assert.Single(shown.EnumerateArray()).GetProperty("report").GetString());
            await EndParentRun(f);
            Assert.Null(await NextWakeTurn(f));
        });
    }

    [PostgreSqlFact]
    public async Task ARevocationBetweenPartsEndsTheDelivery()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Complete(child, LongReport(100_000));
            var wake = (Guid)(await f.Scalar("SELECT id FROM conversation_wakes WHERE source_id=@child", ("child", child.Id)))!;
            await EndParentRun(f);
            Assert.NotNull(await NextWakeTurn(f));
            Assert.Equal(1, (await Part(f, wake, 40_000))!.Count);
            await f.Execute("""
                UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@run;
                UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1 WHERE conversation_id=@conversation;
                """);
            Assert.Null(await NextWakeTurn(f));
            await f.NextParentRun();
            await AddParentUserMessage(f);
            Assert.Null(await Wakes(f).TryDeliverAtProviderBoundaryAsync(f.Parent, DateTime.UtcNow.AddSeconds(1), f.Token));
        });
    }

    // Status never cuts a report: it shows it whole, or says where the rest is and leaves its delivery as it was.
    [PostgreSqlFact]
    public async Task StatusShowsAReportWholeOrLeavesItsDeliveryAlone()
    {
        await WithStore(async f =>
        {
            var small = await f.Create("Small part");
            await f.Complete(small, "\"x < y\" in café.\n" + LongReport(20_000));
            var large = await f.Create("Large part");
            await f.Complete(large, LongReport(50_000));
            var status = await f.Status();
            // As the agent wrote it: an escaped quote or accent costs six characters of context.
            Assert.Contains("\\\"x < y\\\" in café.", status.GetRawText(), StringComparison.Ordinal);
            var listed = status.EnumerateArray().ToDictionary(item => item.GetProperty("handle").GetString()!, item => item.GetProperty("report").GetString()!);
            Assert.EndsWith(LongReport(20_000), listed[small.Handle], StringComparison.Ordinal);
            Assert.Contains("arrives by itself", listed[large.Handle], StringComparison.Ordinal);
            Assert.Equal(["observed"], await Kinds(small));
            Assert.Equal(["-"], await Kinds(large));

            await AddParentUserMessage(f);
            Assert.Contains(LongReport(50_000), (await Wakes(f).TryDeliverAtProviderBoundaryAsync(f.Parent, DateTime.UtcNow.AddSeconds(1), f.Token))!.Content, StringComparison.Ordinal);
            Assert.Contains($"{large.Handle}#1 to {large.Handle}#2", (await f.Status(large.Handle))[0].GetProperty("report").GetString(), StringComparison.Ordinal);
            var pages = new List<string>();
            foreach (var part in new[] { 1, 2 }) pages.Add((await f.Status($"{large.Handle}#{part}"))[0].GetProperty("report").GetString()!);
            Assert.EndsWith("\n\n" + LongReport(50_000), string.Concat(pages), StringComparison.Ordinal);
            Assert.Contains("has 2 parts", (await f.Status($"{large.Handle}#3"))[0].GetProperty("report").GetString(), StringComparison.Ordinal);

            async Task<string[]> Kinds(Child child)
            {
                await using var connection = await f.Open();
                await using var command = new NpgsqlCommand("SELECT COALESCE(delivery_kind,'-') FROM conversation_wakes WHERE source_id=@child", connection);
                command.Parameters.AddWithValue("child", child.Id);
                return [(string)(await command.ExecuteScalarAsync(f.Token))!];
            }
        });
    }

    // A provider that keeps its own context reports how full it is after each turn; a long report is judged by that.
    [PostgreSqlFact]
    public async Task ANativeTurnTakesWhatItsLastReportLeftFreeAndPartsBeyondThat()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Complete(child, LongReport(200_000));
            var report = (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE source_id=@child", ("child", child.Id)))!;
            async Task Reported(long used, long maximum) => await f.Execute(
                "UPDATE runs SET provider_context_tokens=@used,provider_context_maximum_tokens=@maximum WHERE id=@run", ("used", used), ("maximum", maximum));

            // While a turn works it joins only when it takes at most half of the free room.
            await Reported(20_000, 200_000);
            await AddParentUserMessage(f);
            var due = (await Wakes(f).PeekDueAsync(DateTime.UtcNow.AddSeconds(1), f.Token))!;
            Assert.Empty(Assert.Single(due.Wakes).Content); // The scan does not read it.
            Assert.True(await Wakes(f).MaySteerAsync(due, due.Wakes[0], f.Token));
            await Reported(100_000, 200_000);
            Assert.False(await Wakes(f).MaySteerAsync(due, due.Wakes[0], f.Token));

            await EndParentRun(f);
            Assert.NotNull(await NextWakeTurn(f));
            await f.Execute("UPDATE runs SET provider_context_tokens=150000 WHERE conversation_id=@conversation AND provider_context_tokens IS NOT NULL");
            var part = (await Wakes(f).DeliverByEstimateAsync(f.Parent, DateTime.UtcNow.AddSeconds(1), f.Token))!;
            // 25,000 free tokens hold a part of about half of them.
            Assert.Contains("[Harness event part 1 of ", part.Content, StringComparison.Ordinal);
            var end = ((int[])(await f.Scalar("SELECT part_ends FROM conversation_wakes WHERE source_id=@child", ("child", child.Id)))!)[0];
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(report[..end]), 25_000, 38_000);
            await EndParentRun(f);

            Assert.NotNull(await NextWakeTurn(f));
            await f.Execute("UPDATE runs SET provider_context_tokens=20000 WHERE conversation_id=@conversation AND provider_context_tokens IS NOT NULL");
            var rest = (await Wakes(f).DeliverByEstimateAsync(f.Parent, DateTime.UtcNow.AddSeconds(1), f.Token))!;
            Assert.True(rest.TookLong);
            Assert.Contains("[Harness event part 2 of 2]", rest.Content, StringComparison.Ordinal);
            Assert.Contains("\n\n" + report[end..], rest.Content, StringComparison.Ordinal);
        });
    }
}

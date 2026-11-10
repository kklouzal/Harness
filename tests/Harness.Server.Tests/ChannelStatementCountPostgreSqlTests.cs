using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Database statements per channel event on the hot paths (audit F6): text admission, the inbox worker's
/// lineage check, and voice collection. Counted from Npgsql's own tracing, for this test's trace only, so
/// other tests running at once are not counted.
/// </summary>
public sealed partial class ChannelTransportPostgreSqlTests
{
    private sealed class NpgsqlUsage : IDisposable
    {
        private readonly Activity _root = new Activity("channel-statement-count").Start();
        private readonly ActivityListener _listener;
        private readonly List<string> _operations = [];

        internal NpgsqlUsage()
        {
            var trace = _root.TraceId;
            _listener = new()
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                    options.Parent.TraceId == trace ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
                ActivityStopped = activity =>
                {
                    // Statements only: a physical connection open depends on what the shared pool holds.
                    if (activity.TraceId != trace || activity.GetTagItem("db.query.text") is not string statement) return;
                    lock (_operations) _operations.Add(statement);
                }
            };
            ActivitySource.AddActivityListener(_listener);
        }

        internal IReadOnlyList<string> Operations { get { lock (_operations) return [.. _operations]; } }

        public void Dispose()
        {
            _listener.Dispose();
            _root.Stop();
        }
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelStatementCountPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task ChannelHotPathsUseTheStatementsTheirDecisionsNeed()
        {
            await using var fixture = await GlobalConnection.CreateAsync();
            await fixture.BindAsync(fixture.Other, "room");
            await fixture.BindAsync(fixture.Other, "voice-room", mode: "voice");
            // The host starts on first use, with work of its own: not counted.
            _ = fixture.Inbox;
            var authorization = fixture.Factory.Services.GetRequiredService<ChannelVoiceContextAuthorization>();

            IReadOnlyList<string> admission;
            using (var usage = new NpgsqlUsage())
            {
                await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("counted", "allowed", "hello") with
                { Address = new("server", "room", null) }, CancellationToken.None);
                admission = usage.Operations;
            }
            Assert.Equal("admitted", await ReceiptDispositionAsync(fixture, "message:counted"));

            IReadOnlyList<string> claim;
            using (var usage = new NpgsqlUsage())
            {
                var receipt = Require(await fixture.Inbox.ClaimAsync(CancellationToken.None));
                Assert.True(receipt.LineageCurrent);
                claim = usage.Operations;
            }

            IReadOnlyList<string> voice;
            using (var usage = new NpgsqlUsage())
            {
                var authority = await authorization.ReadAsync(fixture.Context(), new("server", "voice-room"), "allowed", CancellationToken.None);
                Assert.True(authority is { CanCollect: true, CanTrigger: true });
                voice = usage.Operations;
            }
            // Before (a370c8b5): admission 12 statements, on a system connection held open across the owner's
            // transaction (two pool connections per event); claim 4 (the lineage read on a connection of its own);
            // voice 4 on three connections. Now: one owner-free read, then only the locked reads that can change.
            Assert.Equal(8, admission.Count);
            Assert.Equal(3, claim.Count);
            Assert.Equal(3, voice.Count);
        }
    }
}

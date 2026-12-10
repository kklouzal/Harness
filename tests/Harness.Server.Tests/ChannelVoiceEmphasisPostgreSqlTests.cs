using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Voice emphasis markup (docs/channels.md#voice-emphasis): the turn carries the marked transcript, while the name check
// and the stored content stay plain; the markup is cleared with any change to the content.
public sealed partial class ChannelTransportPostgreSqlTests
{
    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceEmphasisPostgreSqlCases
    {
        private static Task SayMarkedAsync(VoiceFixture voice, string key, string user, string? name, string content, string markup) =>
            voice.Inbox.ReceiveAsync(voice.Account, Envelope(key, user, content) with
            { ChannelMode = "voice", NativeUserDisplayName = name, ContentMarkup = markup }, CancellationToken.None);

        [PostgreSqlFact]
        public async Task TurnsCarryTheMarkupWhileTheNameCheckAndStoredContentStayPlain()
        {
            await WithVoiceFixtureAsync("emphasis", async voice =>
            {
                // Head and a waiting utterance join one turn, each with its markup.
                await SayMarkedAsync(voice, "a1", "allowed", "james", "Runner, I need this now", "*Runner*, I need **this** now");
                await SayMarkedAsync(voice, "a2", "ann", null, "Runner, and that", "Runner, and *that*");
                var first = (await voice.ProcessHeadAsync()).Id;
                var run = await voice.RunOfAsync(first);
                Assert.Equal("[user: james]: *Runner*, I need **this** now\n\n[user: Ann]: Runner, and *that*",
                    await voice.InputAsync(run));
                Assert.Equal("Runner, I need this now", await ScalarAsync<string>(voice.Cs,
                    "SELECT content FROM channel_inbound_events WHERE id=@id", first));

                // A superseding utterance re-reads the carried events' markup.
                await voice.StartAsync(run);
                var third = await voice.SayAsync("a3", "ann", null, "Runner, also lunch");
                var combined = await voice.RunOfAsync(third);
                Assert.NotEqual(run, combined);
                Assert.Equal("[user: james]: *Runner*, I need **this** now\n\n[user: Ann]: Runner, and *that*\n\nRunner, also lunch",
                    await voice.InputAsync(combined));
            }, requireAgentName: true);
        }

        [PostgreSqlFact]
        public async Task AnyChangeToTheContentClearsItsMarkupAndOnlyAMatchingMarkupIsStored()
        {
            await WithVoiceFixtureAsync("emphasis-integrity", async voice =>
            {
                await SayMarkedAsync(voice, "b1", "ann", null, "keep it", "keep *it*");
                var id = await ScalarAsync<Guid>(voice.Cs,
                    "SELECT id FROM channel_inbound_events WHERE event_key='message:b1' AND owner_user_id=@id", voice.Owner);
                Assert.Equal("keep *it*", await ScalarAsync<string>(voice.Cs,
                    "SELECT content_markup FROM channel_inbound_events WHERE id=@id", id));
                await ExecuteAsync(voice.Cs, "UPDATE channel_inbound_events SET updated_at=clock_timestamp() WHERE id=@id", id);
                Assert.Equal("keep *it*", await ScalarAsync<string>(voice.Cs,
                    "SELECT content_markup FROM channel_inbound_events WHERE id=@id", id));
                await ExecuteAsync(voice.Cs, "UPDATE channel_inbound_events SET content='changed' WHERE id=@id", id);
                Assert.True(await ScalarAsync<bool>(voice.Cs,
                    "SELECT content_markup IS NULL FROM channel_inbound_events WHERE id=@id", id));
                foreach (var markup in new[] { "changed *now*", "changed" })
                {
                    var failure = await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteAsync(voice.Cs,
                        $"UPDATE channel_inbound_events SET content_markup='{markup}' WHERE id=@id", id));
                    Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
                }
                await ExecuteAsync(voice.Cs, "UPDATE channel_inbound_events SET content_markup='*changed*' WHERE id=@id", id);
                await ExecuteAsync(voice.Cs, "UPDATE channel_inbound_events SET status='ignored', content=NULL WHERE id=@id", id);
                Assert.True(await ScalarAsync<bool>(voice.Cs,
                    "SELECT content_markup IS NULL FROM channel_inbound_events WHERE id=@id", id));
            });
        }
    }
}

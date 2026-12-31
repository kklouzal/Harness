using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// ask_user in channels (docs/channels.md#answering-a-question): the questions of a call one after the other, what counts as an
// answer, and what the agent gets.
public sealed partial class ChannelTransportPostgreSqlTests
{
    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelQuestionsPostgreSqlCases
    {
        private const string ThreeQuestions = """
            {"questions":[
                {"prompt":"Which color?","choices":[{"label":"Red"},{"label":"Blue"}]},
                {"prompt":"Which sizes?","choices":["S","M","L"],"allow_multiple":true},
                {"prompt":"What is its name?"}]}
            """;

        private sealed record QuestionFixture(string Cs, Guid Owner, ConversationResponse Conversation, Guid Binding, ChannelInboxStore Inbox,
            ChannelInboxWorker Worker, ChannelAccountContext Account)
        {
            internal async Task<ChannelInboundReceipt> SendAsync(string key, string content, Guid? question = null, string? replyTo = null,
                string user = "allowed")
            {
                await ReceiveAsync(key, content, question, replyTo, user);
                return await ProcessAsync();
            }

            internal Task ReceiveAsync(string key, string content, Guid? question = null, string? replyTo = null, string user = "allowed") =>
                Inbox.ReceiveAsync(Account, Envelope(key, user, content) with
                {
                    QuestionId = question,
                    RepliedTo = replyTo is null ? null : new(replyTo, "bot", DateTime.UtcNow, "Question")
                }, CancellationToken.None);

            internal async Task<ChannelInboundReceipt> ProcessAsync()
            {
                await ExecuteAsync(Cs, "UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE owner_user_id=@id AND status='received'", Owner);
                var receipt = Require(await Inbox.ClaimAsync(CancellationToken.None));
                await Worker.ProcessAsync(receipt, CancellationToken.None);
                return receipt;
            }

            internal Task<string> StateAsync(ChannelInboundReceipt receipt) => ScalarAsync<string>(Cs,
                "SELECT status || ':' || COALESCE(disposition, '') || CASE WHEN run_id IS NULL THEN '' ELSE ':run' END FROM channel_inbound_events WHERE id=@id", receipt.Id);

            internal Task<string> TurnAsync(ChannelInboundReceipt receipt) => ScalarAsync<string>(Cs, UserTurnSql, receipt.Id);

            internal async Task EndAsync(ChannelInboundReceipt receipt) => await CompleteRunAsync(Cs,
                await ScalarAsync<Guid>(Cs, "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id), Owner, Conversation.Id, "Done.");

            internal async Task<Guid> AskAsync(ChannelInboundReceipt receipt, string arguments)
            {
                await EndAsync(receipt);
                await ExecuteAsync(Cs, $$"""
                    WITH call AS (
                        INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                            provider_turn_id, provider_tool_name, provider_arguments_json, command, status, provider_result_content, exit_code,
                            requested_at, started_at, completed_at)
                        SELECT gen_random_uuid(), r.owner_user_id, c.agent_id, r.conversation_id, r.id, 1, 2, 'ask', gen_random_uuid(), 'ask_user',
                            '{{arguments}}', 'ask_user', 'succeeded', '{"status":"awaiting_user"}', 0, clock_timestamp(), clock_timestamp(), clock_timestamp()
                        FROM channel_inbound_events e JOIN runs r ON r.id=e.run_id JOIN conversations c ON c.id=r.conversation_id WHERE e.id=@id
                        RETURNING conversation_id, owner_user_id, run_id, id)
                    INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id)
                    SELECT conversation_id, owner_user_id, run_id, id FROM call;
                    """, receipt.Id);
                var call = await ScalarAsync<Guid>(Cs, """
                    SELECT t.id FROM channel_inbound_events e JOIN tool_executions t ON t.run_id=e.run_id WHERE e.id=@id
                    """, receipt.Id);
                Assert.True(AskUserTool.TryParseArguments(arguments, out var parsed, out _));
                await PostAsync(receipt, ChannelQuestions.Present(call, parsed!, 0));
                return call;
            }

            internal Task PostAsync(ChannelInboundReceipt receipt, ChannelOutboxStore.ChannelPresentationProjection message) =>
                PostToChannelAsync(Cs, receipt.Id, message);

            internal Task<Guid[]> OpenAsync() => ScalarAsync<Guid[]>(Cs,
                "SELECT COALESCE(array_agg(tool_execution_id ORDER BY created_at), '{}') FROM pending_user_questions WHERE conversation_id=@id", Conversation.Id);

            internal Task<long> RunsAsync() => ScalarAsync<long>(Cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", Conversation.Id);

            /// <summary>The last message sent back: its card's question ID, and its text. It is given the native ID <paramref name="messageId"/>.</summary>
            internal async Task<(string? Question, string Content)> SentAsync(string messageId)
            {
                var id = await ScalarAsync<Guid>(Cs, "SELECT id FROM channel_outbox WHERE owner_user_id=@id ORDER BY created_at DESC, id LIMIT 1", Owner);
                await ExecuteAsync(Cs, $"UPDATE channel_outbox SET status='sent', dispatched_at=clock_timestamp(), external_message_id='{messageId}' WHERE id=@id", id);
                return (await ScalarAsync<object>(Cs, "SELECT presentation->'question'->>'id' FROM channel_outbox WHERE id=@id", id) as string,
                    await ScalarAsync<string>(Cs, "SELECT content FROM channel_outbox WHERE id=@id", id));
            }
        }

        private static async Task WithFixtureAsync(string name, Func<QuestionFixture, Task> body, bool multiUser = false)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"channel-questions-{name}-{Guid.NewGuid():N}", "Questions"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var (account, binding) = (Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(cs, owner.Id, account, binding, conversation.AgentId, conversation.Id, multiUser: multiUser);
                await ExecuteAsync(cs, """
                    INSERT INTO channel_allowed_users (id, owner_user_id, binding_id, native_user_id, display_name, enabled)
                    SELECT gen_random_uuid(), owner_user_id, id, 'ann', 'Ann', TRUE FROM channel_bindings WHERE id=@id;
                    """, binding);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                await body(new(cs, owner.Id, conversation, binding, inbox, CreateInboxWorker(factory, inbox),
                    new(account, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }))));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task TheQuestionsOfACallAreAskedInTurnAndTheLastAnswerStartsOneTurnWithAllOfThem()
        {
            await WithFixtureAsync("steps", async fixture =>
            {
                var call = await fixture.AskAsync(await fixture.SendAsync("ask", "Make a shirt"), ThreeQuestions);

                // Words that name no choice are an ordinary message; the question stays open.
                var aside = await fixture.SendAsync("aside", "Is cotton fine too?");
                Assert.Equal("admitted:turn_admitted:run", await fixture.StateAsync(aside));
                Assert.Equal("Is cotton fine too?", await fixture.TurnAsync(aside));
                Assert.Equal([call], await fixture.OpenAsync());
                await fixture.EndAsync(aside);
                var runs = await fixture.RunsAsync();

                // The card's control is the answer; the next question follows, and no turn starts yet.
                var first = await fixture.SendAsync("first", "Blue", question: call);
                Assert.Equal("admitted:question_answered", await fixture.StateAsync(first));
                var second = await fixture.SentAsync("card-2");
                Assert.Equal(AskUserTool.QuestionId(call, 1).ToString("N"), second.Question);
                Assert.StartsWith("Question 2 of 3\n\nWhich sizes?", second.Content, StringComparison.Ordinal);

                // Right after the card, the numbers alone answer it. The answered question's card is over.
                Assert.Equal("admitted:question_answered", await fixture.StateAsync(await fixture.SendAsync("sizes", "1, 3")));
                Assert.Equal(AskUserTool.QuestionId(call, 2).ToString("N"), (await fixture.SentAsync("card-3")).Question);
                Assert.Equal("ignored:stale_question", await fixture.StateAsync(await fixture.SendAsync("again", "1", question: call)));
                Assert.Equal(runs, await fixture.RunsAsync());

                // Free text answers a question when it replies to the question's message.
                var last = await fixture.SendAsync("last", "Sunny", replyTo: "card-3");
                Assert.Equal("admitted:turn_admitted:run", await fixture.StateAsync(last));
                Assert.Equal("Q1: Which color?\nA1: Blue\nQ2: Which sizes?\nA2: S; L\nQ3: What is its name?\nA3: Sunny", await fixture.TurnAsync(last));
                Assert.Empty(await fixture.OpenAsync());
                Assert.Equal(runs + 1, await fixture.RunsAsync());
            });
        }

        [PostgreSqlFact]
        public async Task QuestionsCanBeSkippedAndSkippingAllOfThemDismissesTheCall()
        {
            await WithFixtureAsync("skip", async fixture =>
            {
                await fixture.AskAsync(await fixture.SendAsync("ask", "Make a shirt"), ThreeQuestions);
                await fixture.SendAsync("skip-1", "Skip");
                await fixture.SentAsync("card-2");
                await fixture.SendAsync("skip-2", "skip");
                await fixture.SentAsync("card-3");
                var answered = await fixture.SendAsync("name", "Sunny", replyTo: "card-3");
                Assert.Equal("Q1: Which color?\nA1: (skipped)\nQ2: Which sizes?\nA2: (skipped)\nQ3: What is its name?\nA3: Sunny", await fixture.TurnAsync(answered));

                await fixture.AskAsync(answered, ThreeQuestions);
                var runs = await fixture.RunsAsync();
                var sent = "";
                foreach (var key in new[] { "a", "b", "c" })
                {
                    await fixture.SendAsync($"skip-{key}", "skip");
                    sent = (await fixture.SentAsync($"after-{key}")).Content;
                }
                Assert.Empty(await fixture.OpenAsync());
                Assert.Equal(runs, await fixture.RunsAsync());
                Assert.Equal("You skipped every question, so nothing was sent.", sent);
            });
        }

        [PostgreSqlTheory]
        [InlineData("before")]
        [InlineData("person")]
        [InlineData("agent")]
        public async Task AChoiceInAMessageOfItsOwnIsAnAnswerOnlyAsTheNextMessageAfterTheCard(string between)
        {
            await WithFixtureAsync(between, async fixture =>
            {
                const string arguments = """{"questions":[{"prompt":"Delete the old files?","choices":["Yes","No"]}]}""";
                var asking = await fixture.SendAsync("ask", "Clean up");
                // Sent while the agent worked, before it asked anything.
                if (between == "before") await fixture.ReceiveAsync("text", "yes");
                var call = await fixture.AskAsync(asking, arguments);
                if (between == "person") await fixture.EndAsync(await fixture.SendAsync("other", "Is anybody coming to lunch?", user: "ann"));
                if (between == "agent") await fixture.PostAsync(asking, new("The build is green. Shall I tell the others?", null));
                if (between != "before") await fixture.ReceiveAsync("text", "yes");

                var text = await fixture.ProcessAsync();
                Assert.Equal("admitted:turn_admitted:run", await fixture.StateAsync(text));
                Assert.Equal([call], await fixture.OpenAsync());
                await fixture.EndAsync(text);

                // The control still answers it.
                await fixture.SendAsync("answer", "No", question: call);
                Assert.Empty(await fixture.OpenAsync());
            });
        }

        [PostgreSqlFact]
        public async Task WithTwoOpenCallsOnlyTheNamedOneIsAnswered()
        {
            await WithFixtureAsync("two", async fixture =>
            {
                const string color = """{"questions":[{"prompt":"Which color?","choices":["Red","Blue"]}]}""";
                const string size = """{"questions":[{"prompt":"Which size?","choices":["S","M"]}]}""";
                var older = await fixture.AskAsync(await fixture.SendAsync("ask", "Make a shirt"), color);
                var newer = await fixture.AskAsync(await fixture.SendAsync("more", "And trousers"), size);

                // "1" could answer either, so it answers neither.
                var unclear = await fixture.SendAsync("unclear", "1");
                Assert.Equal("1", await fixture.TurnAsync(unclear));
                Assert.Equal([older, newer], await fixture.OpenAsync());
                await fixture.EndAsync(unclear);

                // The older one's control. Other turns came between, so the message says what it answers.
                var answer = await fixture.SendAsync("older", "1", question: older);
                Assert.Equal("Q: Which color?\nA: Red", await fixture.TurnAsync(answer));
                Assert.Equal([newer], await fixture.OpenAsync());
            });
        }

        [PostgreSqlFact]
        public async Task ASingleQuestionAnsweredAtOnceIsAnsweredInTheWordsThatWereSent()
        {
            await WithFixtureAsync("single", async fixture =>
            {
                await fixture.AskAsync(await fixture.SendAsync("ask", "Make a shirt"), """{"questions":[{"prompt":"Which color?","choices":["Red","Blue"]}]}""");
                Assert.Equal("blue", await fixture.TurnAsync(await fixture.SendAsync("answer", "blue")));
                Assert.Empty(await fixture.OpenAsync());
            });
        }

        [PostgreSqlFact]
        public async Task InAChannelOfSeveralPeopleTheTurnSaysWhoGaveWhichAnswer()
        {
            await WithFixtureAsync("people", async fixture =>
            {
                var call = await fixture.AskAsync(await fixture.SendAsync("ask", "Make a shirt"),
                    """{"questions":[{"prompt":"Which color?","choices":["Red","Blue"]},{"prompt":"Which size?","choices":["S","M"]}]}""");
                await fixture.SendAsync("color", "Blue", user: "ann");
                var last = await fixture.SendAsync("size", "M", question: AskUserTool.QuestionId(call, 1));
                var turn = await fixture.TurnAsync(last);
                Assert.StartsWith("[user: ", turn, StringComparison.Ordinal);
                Assert.Contains("A1: Blue (answered by ", turn, StringComparison.Ordinal);
                Assert.EndsWith("A2: M", turn, StringComparison.Ordinal);
            }, multiUser: true);
        }

        [PostgreSqlFact]
        public async Task InVoiceWhatIsSaidRightAfterAQuestionIsItsAnswer()
        {
            await WithVoiceFixtureAsync("question", async voice =>
            {
                async Task<Guid> AskAsync(Guid run, string prompt)
                {
                    await voice.CompleteAsync(run, prompt);
                    await ExecuteAsync(voice.Cs, $$"""
                        WITH call AS (
                            INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                                provider_turn_id, provider_tool_name, provider_arguments_json, command, status, provider_result_content, exit_code,
                                requested_at, started_at, completed_at)
                            SELECT gen_random_uuid(), r.owner_user_id, c.agent_id, r.conversation_id, r.id, 1, 2, 'ask', gen_random_uuid(), 'ask_user',
                                '{"questions":[{"prompt":"{{prompt}}"}]}', 'ask_user', 'succeeded', '{"status":"awaiting_user"}', 0,
                                clock_timestamp(), clock_timestamp(), clock_timestamp()
                            FROM runs r JOIN conversations c ON c.id=r.conversation_id WHERE r.id=@id
                            RETURNING conversation_id, owner_user_id, run_id, id)
                        INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id)
                        SELECT conversation_id, owner_user_id, run_id, id FROM call;
                        """, run);
                    return await ScalarAsync<Guid>(voice.Cs, "SELECT id FROM tool_executions WHERE run_id=@id", run);
                }
                Task<Guid[]> OpenAsync() => ScalarAsync<Guid[]>(voice.Cs,
                    "SELECT COALESCE(array_agg(tool_execution_id ORDER BY created_at), '{}') FROM pending_user_questions WHERE conversation_id=@id", voice.Conversation.Id);

                var asked = await AskAsync(await voice.RunOfAsync(await voice.SayAsync("v1", "allowed", null, "Paint the room")), "Which color?");
                Assert.Equal([asked], await OpenAsync());
                var answer = await voice.RunOfAsync(await voice.SayAsync("v2", "allowed", null, "A light blue"));
                Assert.Empty(await OpenAsync());

                // What was said while the agent worked, before it asked, is not the answer.
                await voice.ReceiveAsync("early", "allowed", null, "Make it quick");
                var again = await AskAsync(answer, "Which wall?");
                var early = await voice.RunOfAsync((await voice.ProcessHeadAsync()).Id);
                Assert.Equal([again], await OpenAsync());

                // Once something else was said and answered, speech is no longer the answer.
                await voice.CompleteAsync(early, "I will.");
                await voice.SayAsync("v3", "allowed", null, "And what time is it?");
                Assert.Equal([again], await OpenAsync());
            }, coalescing: false, multiUser: false);
        }

        [PostgreSqlFact]
        public async Task OnlyQuestionsThatAreOverHaveTheirCardsRetired()
        {
            await WithFixtureAsync("cards", async fixture =>
            {
                var call = await fixture.AskAsync(await fixture.SendAsync("ask", "Make a shirt"), ThreeQuestions);
                await fixture.SendAsync("first", "Red");
                await fixture.SentAsync("card-2");
                await using var connection = new NpgsqlConnection(fixture.Cs);
                await connection.OpenAsync();
                // The question a card may still ask is the call's current one.
                Assert.Equal([AskUserTool.QuestionId(call, 1).ToString("N")], await ChannelQuestions.OpenQuestionIdsAsync(connection, fixture.Owner, CancellationToken.None));
                await fixture.SendAsync("second", "M");
                Assert.Equal([AskUserTool.QuestionId(call, 2).ToString("N")], await ChannelQuestions.OpenQuestionIdsAsync(connection, fixture.Owner, CancellationToken.None));
            });
        }
    }
}

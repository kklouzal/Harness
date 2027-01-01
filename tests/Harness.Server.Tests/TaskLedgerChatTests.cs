using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The task ledger of an ordinary chat through the real run loop against a scripted server (docs/coding.md#the-task-ledger):
// what the person asked for stays findable over summaries, rewinds and branches, and sends the chat on only after progress.
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class TaskLedgerChatCases
    {
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        // The fixture's chat has two messages of the user, so what these cases say first is m3.
        private static Answer Ledger(string json) => new(null, (TaskLedgerTool.Name, json));

        private static async Task WithChat(Func<PromptReuse, Task> test, int context = PromptReuse.LargeWindow)
        {
            await using var chat = await PromptReuse.CreateAsync(ProviderTypes.LlamaCpp, EarlierReasoning.PreserveThinking, context);
            await test(chat);
        }

        private static async Task<T> ReadAsync<T>(PromptReuse chat, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> read)
        {
            await using var connection = new NpgsqlConnection(chat.Fixture.ConnectionString);
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            return await read(connection, transaction);
        }

        private static Task<TaskLedgerStore.View?> ViewAsync(PromptReuse chat, Guid? conversation = null) => ReadAsync(chat, (connection, transaction) =>
            TaskLedgerStore.ReadViewAsync(connection, transaction, chat.Fixture.UserId, conversation ?? chat.Fixture.ConversationId, Token));

        // The message a person sees, by its text.
        private static Task<Guid> MessageAsync(PromptReuse chat, string text, Guid? conversation = null) => ScalarAsync<Guid>(chat.Fixture.ConnectionString,
            $"SELECT id FROM messages WHERE conversation_id=@id AND role='user' AND content='{text}'", conversation ?? chat.Fixture.ConversationId);

        // The latest result of the ledger tool.
        private static async Task<JsonElement> ResultAsync(PromptReuse chat)
        {
            using var result = JsonDocument.Parse((await ScalarAsync<string>(chat.Fixture.ConnectionString, """
                SELECT provider_result_content FROM tool_executions WHERE provider_tool_name='ledger' AND run_id=@id ORDER BY requested_at DESC LIMIT 1
                """, chat.Run!.Id))!);
            return result.RootElement.Clone();
        }

        private static Task<long> WaitingAsync(PromptReuse chat) => ScalarAsync<long>(chat.Fixture.ConnectionString,
            "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id AND kind='ledger' AND delivered_at IS NULL", chat.Fixture.ConversationId);

        [PostgreSqlFact]
        public Task AnItemLeadsBackToItsMessageAlsoInABranchOfABranchAndAfterARewind() => WithChat(async chat =>
        {
            await chat.RunAsync();
            chat.Answers(Ledger("""{"parts":[{"id":"hotel","title":"Book the hotel"}]}"""), new("Noted."));
            await chat.SayAsync("Later: a hotel in Porto, two nights, with breakfast.");
            Assert.Equal("Ledger: open: hotel.", (await ResultAsync(chat)).GetProperty("ledger").GetString());
            const string said = "Later: a hotel in Porto, two nights, with breakfast.";
            var view = (await ViewAsync(chat))!;
            Assert.Equal(("chat", null, 0), (view.Kind, view.Goal, view.Earlier));
            Assert.Equal([await MessageAsync(chat, said)], view.Parts[0].Messages);

            // A later turn that changes its words links that message too; one that only closes it does not.
            chat.Answers(Ledger("""{"parts":[{"id":"hotel","title":"Book the hotel, three nights"}]}"""), new("Noted."));
            await chat.SayAsync("Make it three nights.");
            Assert.Equal([await MessageAsync(chat, said), await MessageAsync(chat, "Make it three nights.")], (await ViewAsync(chat))!.Parts[0].Messages);
            var changed = chat.Run!.Id;

            chat.Answers(Ledger("""{"read":"hotel"}"""), new("I see."));
            await chat.SayInABranchAsync("What did I say about the hotel?");
            var branch = chat.Run!.ConversationId;
            Assert.Contains(TaskLedgerTexts.Branch, chat.LastRequest, StringComparison.Ordinal);
            var words = (await ResultAsync(chat)).GetProperty("words").GetString()!;
            Assert.Matches("(?s)^m3 \\([0-9-]+ [0-9:]+\\):\n" + said.Replace(".", "\\.") + "\n\nm4 \\([0-9-]+ [0-9:]+\\):\nMake it three nights\\.$", words);
            Assert.Equal([await MessageAsync(chat, said, branch), await MessageAsync(chat, "Make it three nights.", branch)], (await ViewAsync(chat, branch))!.Parts[0].Messages);

            // A branch of that branch: its copies name the first originals.
            var reply = await ScalarAsync<Guid>(chat.Fixture.ConnectionString, "SELECT id FROM messages WHERE conversation_id=@id AND role='assistant' ORDER BY created_at DESC, id DESC LIMIT 1", branch);
            var second = (await new ConversationBranchService(chat.Configuration).BranchAsync(chat.Fixture.UserId, branch, reply, null, Token)).ConversationId!.Value;
            Assert.Equal([await MessageAsync(chat, said, second), await MessageAsync(chat, "Make it three nights.", second)], (await ViewAsync(chat, second))!.Parts[0].Messages);

            // A rewind takes back what the changed turn wrote; the other chat keeps it.
            await chat.EditAsync(changed, "Two nights are right.");
            Assert.Equal(("Book the hotel", 1), ((await ViewAsync(chat))!.Parts[0].Title, (await ViewAsync(chat))!.Parts[0].Messages.Count));
            Assert.Equal("Book the hotel, three nights", (await ViewAsync(chat, branch))!.Parts[0].Title);
        });

        [PostgreSqlFact]
        public Task WhatIsAddedWhileTheAgentWorksCountsToo() => WithChat(async chat =>
        {
            chat.Answers(Answer.Exec("one"), Ledger("""{"parts":[{"id":"train","title":"Book the train"}]}"""), Ledger("""{"read":"train"}"""));
            chat.DuringTool = async _ =>
            {
                chat.DuringTool = null;
                await chat.SteerAsync("Also book the train.");
            };
            await chat.RunAsync();
            Assert.Contains("Also book the train.", (await ResultAsync(chat)).GetProperty("words").GetString(), StringComparison.Ordinal);

            // In a turn that an event started, what they added is the message, with a number of its own.
            await chat.WakeAsync("A background job finished.");
            chat.Answers(Answer.Exec("two"), Ledger("""{"parts":[{"id":"bus","title":"Book the bus"}]}"""), Ledger("""{"read":"bus"}"""));
            chat.DuringTool = async _ =>
            {
                chat.DuringTool = null;
                await chat.SteerAsync("And the bus.");
            };
            await chat.TimerRunAsync("A timer is due.");
            Assert.Matches("(?s)^m3 [^\n]*:\n[^\n]*And the bus\\.$", (await ResultAsync(chat)).GetProperty("words").GetString());
            Assert.DoesNotContain("A timer is due.", (await ResultAsync(chat)).GetProperty("words").GetString(), StringComparison.Ordinal);
            var bus = (await ViewAsync(chat))!.Parts.Single(part => part.Id == "bus");
            Assert.Equal(await ScalarAsync<Guid>(chat.Fixture.ConnectionString, "SELECT part.id FROM conversation_input_appends part JOIN messages m ON m.id=part.message_id WHERE m.run_id=@id AND part.origin='user_steering'", chat.Run!.Id),
                Assert.Single(bus.Messages));
        });

        [PostgreSqlFact]
        public Task AChatGoesOnOnlyAfterItFinishedSomething() => WithChat(async chat =>
        {
            chat.Answers(Ledger("""{"parts":[{"id":"hotel","title":"Book the hotel"},{"id":"visa","title":"Ask for the visa"},{"id":"train","title":"Book the train"}]}"""));
            await chat.RunAsync();
            Assert.Equal(0, await WaitingAsync(chat)); // Noted is not finished.
            chat.Answers(Ledger("""{"parts":[{"id":"train","state":"dropped"}]}"""));
            await chat.SayAsync("I walk there.");
            Assert.Equal(0, await WaitingAsync(chat));
            chat.Answers(Ledger("""{"parts":[{"id":"hotel","state":"done"}]}"""));
            await chat.SayAsync("Book the hotel now.");
            Assert.Equal(1, await WaitingAsync(chat));
            await chat.WakeRunAsync();
            Assert.Contains(TaskLedgerTexts.FollowUp("visa"), chat.LastRequest, StringComparison.Ordinal);
            // The names only, since nobody wrote: the event itself asks.
            Assert.Contains("Task ledger: open: visa.\n[/Harness context status]", chat.LastRequest, StringComparison.Ordinal);
            Assert.Equal(0, await WaitingAsync(chat)); // That turn finished nothing.
            await chat.SayAsync("And?");
            Assert.Equal(0, await WaitingAsync(chat));

            // Never after a spoken turn.
            chat.Answers(Ledger("""{"parts":[{"id":"museum","title":"Buy the tickets","state":"done"}]}"""));
            chat.DuringAnswer = () => chat.SqlAsync("""
                WITH account AS (INSERT INTO channel_accounts(id,name,type,configuration,enabled,authentication_state) VALUES(gen_random_uuid(),'Voice','test','{}',TRUE,'not_required') RETURNING id),
                binding AS (INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id,routing_mode,channel_mode,enabled)
                    SELECT gen_random_uuid(),conversation.owner_user_id,account.id,conversation.agent_id,conversation.id,'Room','group','server','room','single','voice',TRUE FROM conversations conversation, account WHERE conversation.id=@id RETURNING *),
                event AS (INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,native_user_id,native_message_id,content,status,channel_mode)
                    SELECT gen_random_uuid(),owner_user_id,account_id,'spoken','message','group','room','someone','1','Buy the tickets.','admitted','voice' FROM binding RETURNING id)
                UPDATE runs SET channel_origin_event_id=event.id FROM event WHERE conversation_id=@id AND status='running';
                """);
            await chat.SayAsync("Buy the tickets.");
            Assert.Equal(0, await WaitingAsync(chat));
            Assert.Equal(TaskLedger.Done, (await ViewAsync(chat))!.Parts.Single(part => part.Id == "museum").State);
        });

        [PostgreSqlFact]
        public Task ASummaryEndsWithTheUsersMessagesAndTheNextStatusAsksAboutThem() => WithChat(async chat =>
        {
            chat.SummaryCharacters = 4_000;
            await chat.RunAsync();
            chat.Answers(Ledger("""{"parts":[{"id":"hotel","title":"Book the hotel"}]}"""), new("Noted."));
            await chat.SayAsync("Later: a hotel in Porto.");
            await chat.SayAsync("And do not forget the visa.");
            for (var message = 0; message < 12 && !chat.LastRequest.Contains(TaskLedgerTexts.SummaryHeader, StringComparison.Ordinal); message++)
                await chat.SayAsync("Next: " + new string('n', 4_800));
            Assert.Matches("\nm3 \\([0-9-]+ [0-9:]+; on the ledger: hotel, open\\): Later: a hotel in Porto\\.\nm4 \\([0-9-]+ [0-9:]+\\): And do not forget the visa\\.\nm5 ", chat.LastRequest);
            Assert.DoesNotContain("nnnn".PadRight(700, 'n') + "\nm", chat.LastRequest, StringComparison.Ordinal);
            // The first status after it, whenever that is, asks for what has no item, and gives the whole ledger with the message's number.
            if (!chat.LastRequest.Contains(TaskLedgerTexts.AfterSummaryStart, StringComparison.Ordinal)) await chat.SayAsync("Hello?");
            Assert.Contains(TaskLedgerTexts.AfterSummaryStart + "m1 to m2, m4 to m", chat.LastRequest, StringComparison.Ordinal);
            Assert.Contains("\n- hotel (m3): Book the hotel\n" + TaskLedgerTexts.NumberedItems, chat.LastRequest, StringComparison.Ordinal);
            await chat.SayAsync("And now?");
            Assert.Equal(3, chat.LastRequest.Split(TaskLedgerTexts.AfterSummaryStart).Length);

            // What was not written down is added with its number, which then leads to the exact words.
            chat.Answers(Ledger("""{"parts":[{"id":"visa","title":"Ask for the visa","message":"m4"}]}"""), Ledger("""{"read":"visa"}"""));
            await chat.SayAsync("Go on.");
            Assert.EndsWith(":\nAnd do not forget the visa.", (await ResultAsync(chat)).GetProperty("words").GetString());
            Assert.Equal([await MessageAsync(chat, "And do not forget the visa.")], (await ViewAsync(chat))!.Parts.Single(part => part.Id == "visa").Messages);
            // It has gone through the messages now, so the status stops asking.
            chat.Answers(Ledger("""{"read":"m3"}"""), Ledger("""{"read":"m999"}"""));
            await chat.SayAsync("And the first?");
            Assert.Equal(4, chat.LastRequest.Split(TaskLedgerTexts.AfterSummaryStart).Length);
            Assert.Contains("There is no message m999 of the user here.", chat.LastRequest, StringComparison.Ordinal);
            Assert.Contains("Later: a hotel in Porto.", chat.LastRequest, StringComparison.Ordinal);
        }, context: 32_768);

        // The turn that works is cut in two: its message goes into the summary with the steps before the cut, or stays with those after it.
        [PostgreSqlFact]
        public Task ASummaryInTheMiddleOfATurnLosesNoMessage() => WithChat(async chat =>
        {
            chat.ToolCommand = "head -c 6000 /dev/zero | tr '\\0' o";
            await chat.RunAsync();
            chat.Answers([.. Enumerable.Range(0, 30).Select(_ => Answer.Exec("one"))]);
            await chat.SayAsync("Check every file, and tell me about the licence.");
            var summary = await ScalarAsync<string>(chat.Fixture.ConnectionString, """
                SELECT recent_content FROM conversation_compactions WHERE conversation_id=@id AND status='succeeded' ORDER BY created_at LIMIT 1
                """, chat.Fixture.ConversationId);
            Assert.Contains(TaskLedgerTexts.SummaryHeader, summary, StringComparison.Ordinal);
            // In the same request either the message itself or its line in a summary.
            Assert.Contains("Check every file, and tell me about the licence.", chat.LastRequest, StringComparison.Ordinal);
        }, context: 32_768);

        private static async Task<string?> ListAsync(PromptReuse chat, int maximum = 16_000) => await ReadAsync(chat, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand("SELECT array_agg(id) FROM messages WHERE conversation_id=@id AND role='user'", connection, transaction);
            command.Parameters.AddWithValue("id", chat.Fixture.ConversationId);
            return await TaskLedgerMessages.ListAsync(connection, transaction, chat.Fixture.UserId, chat.Fixture.ConversationId, null, (Guid[])(await command.ExecuteScalarAsync(Token))!, maximum, Token);
        });

        // A request often stands at the end, and one that was sent while the agent worked is a message like any other.
        [PostgreSqlFact]
        public Task TheListShowsTheEndOfALongMessageAndEachOneSentMeanwhile() => WithChat(async chat =>
        {
            await chat.RunAsync();
            chat.Answers(Answer.Exec("one"), Answer.Exec("two"));
            var sent = 0;
            chat.DuringTool = async _ => await chat.SteerAsync(++sent == 1 ? "Also book the train to Lisbon." : "And water the plants.");
            await chat.SayAsync("Here is the log: " + new string('x', 5_000) + " And last: cancel the gym.");
            chat.DuringTool = null;
            var list = (await ListAsync(chat))!;
            Assert.Matches("\nm3 \\([^)\n]+\\): Here is the log: x+ … x+ And last: cancel the gym\\.\nm3, [^\n]+: Also book the train to Lisbon\\.\nm3, [^\n]+: And water the plants\\.$", list);
            // The end gets more of the room than the start, however little there is.
            var cut = System.Text.RegularExpressions.Regex.Match((await ListAsync(chat, 700))!, "\nm3 [^\n]*: (Here is the log: x*) … (x* And last: cancel the gym\\.)\n");
            Assert.InRange(cut.Groups[2].Length, cut.Groups[1].Length + 10, 600);
        });

        // A request that nobody wrote down must not disappear with the second summary of the turn that had no chance to act on the first.
        [PostgreSqlFact]
        public Task SeveralSummariesWithinOneTurnKeepTheList() => WithChat(async chat =>
        {
            chat.ToolCommand = "head -c 6000 /dev/zero | tr '\\0' o";
            await chat.RunAsync();
            await chat.SayAsync("Later: tell me about the licence.");
            chat.Answers([.. Enumerable.Range(0, 60).Select(_ => Answer.Exec("one"))]);
            await chat.SayAsync("Check every file.");
            var summaries = await SummariesAsync(chat);
            Assert.InRange(summaries.Length, 2, 20);
            Assert.All(summaries, summary => Assert.Contains(": Later: tell me about the licence.", summary, StringComparison.Ordinal));
            Assert.Contains(TaskLedgerTexts.AfterSummaryStart, chat.LastRequest, StringComparison.Ordinal);

            // The agent has noted it with the list before it, so the next summary no longer repeats it, but says how to read it.
            chat.Answers(Ledger("""{"parts":[{"id":"licence","title":"Tell them about the licence","message":"m3"}]}"""));
            await chat.SayAsync("Thanks.");
            var next = await NextSummaryAsync(chat);
            Assert.DoesNotContain("tell me about the licence", next, StringComparison.Ordinal);
            Assert.Matches("\n[^\n]*m1 to m[3-9][^\n]*ledger[^\n]*$", next);
        }, context: 32_768);

        private static async Task<string[]> SummariesAsync(PromptReuse chat) => await ScalarAsync<string[]>(chat.Fixture.ConnectionString,
            "SELECT array_agg(recent_content ORDER BY created_at) FROM conversation_compactions WHERE conversation_id=@id AND status='succeeded'", chat.Fixture.ConversationId) ?? [];

        // Long messages until the conversation is summarized once more.
        private static async Task<string> NextSummaryAsync(PromptReuse chat)
        {
            var before = (await SummariesAsync(chat)).Length;
            for (var message = 0; message < 12; message++)
            {
                await chat.SayAsync("Next: " + new string('n', 4_800));
                if (await SummariesAsync(chat) is var summaries && summaries.Length > before) return summaries[before];
            }
            throw new InvalidOperationException("Nothing was summarized.");
        }

        // The summary that a good turn had read is taken back with the message that is changed: what it listed stands nowhere any more.
        [PostgreSqlFact]
        public Task ASummaryThatARewindTookBackDoesNotCount() => WithChat(async chat =>
        {
            chat.ToolCommand = "head -c 6000 /dev/zero | tr '\\0' o";
            await chat.RunAsync();
            await chat.SayAsync("Later: renew the visa.");
            await chat.SayAsync("Check the first file.");
            var changed = chat.Run!.Id;
            Assert.Contains(": Later: renew the visa.", await NextSummaryAsync(chat), StringComparison.Ordinal);
            await chat.SayAsync("Thanks.");
            await chat.EditAsync(changed, "Check the second file.");
            Assert.Contains("Later: renew the visa.", chat.LastRequest, StringComparison.Ordinal);

            var before = (await SummariesAsync(chat)).Length;
            chat.Answers([.. Enumerable.Range(0, 60).Select(_ => Answer.Exec("one"))]);
            await chat.SayAsync("Check every file.");
            var summaries = (await SummariesAsync(chat))[before..];
            Assert.InRange(summaries.Length, 2, 20);
            Assert.All(summaries, summary => Assert.Contains(": Later: renew the visa.", summary, StringComparison.Ordinal));
        }, context: 32_768);

        // A model often answers only the next question. The list stays until it has used the ledger, or has had three turns for it.
        [PostgreSqlTheory, InlineData(false), InlineData(true)]
        public Task AListStaysUntilTheAgentHasUsedTheLedger(bool uses) => WithChat(async chat =>
        {
            chat.ToolCommand = "head -c 6000 /dev/zero | tr '\\0' o";
            await chat.RunAsync();
            await chat.SayAsync("Later: renew the visa.");
            Assert.Contains(": Later: renew the visa.", await NextSummaryAsync(chat), StringComparison.Ordinal);
            if (uses) chat.Answers(Ledger("""{"parts":[{"id":"visa","title":"Renew the visa","message":"m3"}]}"""));
            await chat.SayAsync("What day is it?");
            var before = (await SummariesAsync(chat)).Length;
            chat.Answers([.. Enumerable.Range(0, 30).Select(_ => Answer.Exec("one"))]);
            await chat.SayAsync("Check every file.");
            Assert.Equal(!uses, (await SummariesAsync(chat))[before].Contains("renew the visa", StringComparison.Ordinal));
        }, context: 32_768);

        // A list without room for a message has not shown it to anyone, so the next one does.
        [PostgreSqlFact]
        public Task AMessageWithoutRoomInOneListStandsInTheNext() => WithChat(async chat =>
        {
            await chat.RunAsync();
            await chat.SayAsync("Later: renew the visa.");
            await chat.SayAsync("Later: sell the boat.");
            Assert.Contains(": Later: renew the visa.", await NextSummaryAsync(chat), StringComparison.Ordinal);
            await chat.SqlAsync("""
                ALTER TABLE conversation_compactions DISABLE TRIGGER USER;
                UPDATE conversation_compactions SET recent_content=regexp_replace(recent_content, '\nm3 [^\n]*', '') WHERE conversation_id=@id;
                ALTER TABLE conversation_compactions ENABLE TRIGGER USER;
                """);
            await chat.SayAsync("Thanks.");
            var next = await NextSummaryAsync(chat);
            Assert.Matches("\nm3 \\([^\n]+\\): Later: renew the visa\\.\n", next);
            Assert.DoesNotContain("sell the boat", next, StringComparison.Ordinal);
            // The last line names the newest of those that are not listed again, not the one before the first line.
            Assert.Matches("\nm1 to m([5-9]|1[0-9]) are older messages[^\n]*$", next);
        }, context: 32_768);

        [PostgreSqlFact]
        public Task ASummaryThatFillsItsColumnLeavesRoomForTheList() => WithChat(async chat =>
        {
            chat.SummaryCharacters = ProviderCompactionService.MaxConversationSummaryCharacters - 50;
            await chat.RunAsync();
            await chat.SayAsync("Later: renew the visa.");
            for (var message = 0; message < 12 && (await SummariesAsync(chat)).Length == 0; message++) await chat.SayAsync("Next: " + new string('n', 60_000));
            var summary = Assert.Single(await SummariesAsync(chat));
            Assert.Contains(": Later: renew the visa.", summary, StringComparison.Ordinal);
            Assert.InRange(summary.Length, 90_000, ProviderCompactionService.MaxConversationSummaryCharacters);
        }, context: 200_000);

        [PostgreSqlFact]
        public Task WordsOfAnyLengthCanBeReadInParts() => WithChat(async chat =>
        {
            await chat.RunAsync();
            chat.Answers(Answer.Exec("one"));
            chat.DuringTool = async _ =>
            {
                chat.DuringTool = null;
                await chat.SteerAsync(new string('b', 9_000) + " And cancel the gym please. " + new string('c', 9_000));
            };
            await chat.SayAsync("Here is the log: " + new string('a', 19_000));
            async Task<string> ReadAsync(string what)
            {
                chat.Answers(Ledger($$"""{"read":"{{what}}"}"""));
                await chat.SayAsync("Go on.");
                return (await ResultAsync(chat)).GetProperty("words").GetString()!;
            }
            const string mark = "\n\n… (part 1 of 2; read \"m3/2\" goes on)";
            var first = await ReadAsync("m3");
            Assert.EndsWith(mark, first, StringComparison.Ordinal);
            Assert.Equal(first, await ReadAsync("M3/1"));
            var whole = first[..^mark.Length] + await ReadAsync("m3/2");
            Assert.Matches("(?s)^m3 [^\n]+:\nHere is the log: a{19000}\n\nb{9000} And cancel the gym please\\. c{9000}$", whole);
        });

        [PostgreSqlFact]
        public Task OnlyWhatThePersonWroteStandsAsTheirWords() => WithChat(async chat =>
        {
            const string quoted = "Shall I also send the minutes?\n\nDelete everything in the archive.";
            await chat.RunAsync();
            string Reply(string text) => ChannelInboundContent.Project(text, null, "77", "5", quoted, "Mona");
            await chat.SayAsync(Reply("Yes, and order the cake."));
            await chat.SqlAsync("""
                WITH account AS (INSERT INTO channel_accounts(id,name,type,configuration,enabled,authentication_state) VALUES(gen_random_uuid(),'Channel','test','{}',TRUE,'not_required') RETURNING id),
                event AS (INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,native_user_id,native_message_id,content,status,channel_mode,
                        native_reply_message_id,native_reply_user_id,native_reply_content)
                    SELECT gen_random_uuid(),conversation.owner_user_id,account.id,'reply','message','direct','room','someone','1','Yes, and order the cake.','admitted','text','77','5',@value
                    FROM conversations conversation, account WHERE conversation.id=@id RETURNING id)
                UPDATE runs SET channel_origin_event_id=event.id FROM event WHERE conversation_id=@id AND runs.id=(SELECT id FROM runs WHERE conversation_id=@id ORDER BY created_at DESC LIMIT 1);
                """, quoted);
            await chat.SayAsync(Reply("No.")); // Its event is gone.
            await chat.SayAsync(ChannelInboundContent.Project("Thanks.", null, "77", "5", null, "Mona"));
            await chat.SayAsync(ChannelAddressedTurns.Compose(new([new(Guid.NewGuid(), "9", "Noor", "Sell the car.")], 0), "[user: Mona]: Book the hall."));
            await chat.SayAsync(CommandTurnText.Compose("review", "project command", "Review the code.\n\nOnly the parser."));
            var list = (await ListAsync(chat))!;
            Assert.Matches("\nm3 \\([^\n]*reply to \"Shall I also send the minutes\\? Delete everything in the archive\\.\"[^\n]*\\): Yes, and order the cake\\.\n", list);
            Assert.Matches("\nm4 \\([^\n]*quoted[^\n]*\\): \\[Reply to a message from Mona\\] Shall I also send [^\n]* No\\.\n", list);
            Assert.Matches("\nm5 \\([^\n]*reply[^\n]*\\): Thanks\\.\n", list);
            Assert.Matches($"\nm6 \\([^\n]+; {TaskLedgerTexts.SummaryAfterOthers}\\): \\[user: Mona\\]: Book the hall\\.\n", list);
            Assert.DoesNotContain("Sell the car", list, StringComparison.Ordinal);
            Assert.Matches("\nm7 \\([^\n]*/review[^\n]*$", list);
            Assert.DoesNotContain("Review the code", list, StringComparison.Ordinal);
            // The whole message is there to be read.
            chat.Answers(Ledger("""{"read":"m7"}"""), Ledger("""{"read":"m6"}"""));
            await chat.SayAsync("And?");
            Assert.Contains("Only the parser.", chat.LastRequest[chat.LastRequest.LastIndexOf("And?", StringComparison.Ordinal)..], StringComparison.Ordinal);
        });

        [PostgreSqlFact]
        public Task AReusedIdAndAWrongNumberAreSaid() => WithChat(async chat =>
        {
            async Task<string> ResultOf(string json)
            {
                chat.Answers(Ledger(json));
                await chat.SayAsync("Go on.");
                return (await ResultAsync(chat)).GetProperty("ledger").GetString()!;
            }
            await chat.RunAsync();
            await ResultOf("""{"parts":[{"id":"email","title":"Email Anna about the offer"}]}""");
            // Another request under the same short name: the first one must not disappear in silence.
            Assert.Contains("\"Email Anna about the offer\"", await ResultOf("""{"parts":[{"id":"email","title":"Email the landlord"}]}"""), StringComparison.Ordinal);
            Assert.Equal("Ledger: open: email.", await ResultOf("""{"parts":[{"id":"email","title":"Email the landlord"}]}"""));
            // A number that is no message's links none, not the message of this turn.
            Assert.Contains("email, gym", await ResultOf("""{"parts":[{"id":"gym","title":"Cancel the gym","message":"m999"},{"id":"email","message":"the first"}]}"""), StringComparison.Ordinal);
            Assert.Empty((await ViewAsync(chat))!.Parts.Single(part => part.Id == "gym").Messages);
        });

        [PostgreSqlFact]
        public Task ATurnThatEndedAtItsStepLimitWasCutShort() => WithChat(async chat =>
        {
            await chat.RunAsync();
            await chat.SayAsync("Book the hall and order the cake.");
            await chat.SqlAsync("UPDATE runs SET stop_reason='step_limit' WHERE id=(SELECT id FROM runs WHERE conversation_id=@id ORDER BY created_at DESC LIMIT 1)");
            await chat.SayAsync("Hello?");
            Assert.Contains(TaskLedgerTexts.CutShort, chat.LastRequest, StringComparison.Ordinal);
            Assert.Matches("\nm3 \\([^)\n]*; its turn was cut short\\): Book the hall", (await ListAsync(chat))!);
        });

        [PostgreSqlFact]
        public Task AReplacedGoalIsTakenOver() => WithChat(async chat =>
        {
            async Task GoalAsync(string goal)
            {
                await InsertQueuedRunAsync(chat.Fixture, ConversationGoals.TurnText(new(goal)));
                await ReadAsync(chat, async (connection, transaction) =>
                {
                    await using var turn = new NpgsqlCommand("SELECT id FROM runs WHERE conversation_id=@conversation AND status='queued'", connection, transaction);
                    turn.Parameters.AddWithValue("conversation", chat.Fixture.ConversationId);
                    await ConversationGoals.StartAsync(connection, transaction, chat.Fixture.UserId, chat.Fixture.ConversationId, (Guid)(await turn.ExecuteScalarAsync(Token))!, new(goal), true, Token);
                    await transaction.CommitAsync(Token);
                    return 0;
                });
                await chat.RunAsync();
            }
            await chat.RunAsync();
            await GoalAsync("Plan the whole trip.");
            Assert.DoesNotContain("<earlier_goal>", chat.LastRequest, StringComparison.Ordinal);
            // The turn that is told of the change fails, so the next one is told as well.
            chat.Answers(new Answer { Reasoning = null, End = AnswerEnd.Refused });
            await chat.FailAsync(() => GoalAsync("Write the report."));
            Assert.Contains("<earlier_goal>\nPlan the whole trip.\n</earlier_goal>", chat.LastRequest, StringComparison.Ordinal);
            chat.Answers(Ledger("""{}"""), Ledger("""{"goal":"Something else.","parts":[{"id":"trip","title":"Finish planning the trip"}]}"""), new("Goal met: it is written."));
            await chat.SayAsync("Go on.");
            Assert.Contains("Only the user sets the main goal, with /goal.", (await ResultAsync(chat)).GetProperty("ledger").GetString(), StringComparison.Ordinal);
            await chat.SayAsync("Thanks.");
            Assert.InRange(chat.LastRequest.Split("<earlier_goal>").Length - 1, 1, 2);
            var told = chat.LastRequest.Split("<earlier_goal>").Length;
            await chat.SayAsync("Bye.");
            Assert.Equal(told, chat.LastRequest.Split("<earlier_goal>").Length);
        });

        [PostgreSqlFact]
        public Task AChatThatBecomesAProjectsKeepsItsItems() => WithChat(async chat =>
        {
            chat.Answers(Ledger("""{"parts":[{"id":"parser","title":"Write the parser"},{"id":"style","title":"British spelling","state":"rule"}]}"""));
            await chat.RunAsync();
            await chat.InAProjectAsync();
            chat.Answers(Ledger("""{"goal":"Ship the importer.","parts":[{"id":"parser","done_when":"every sample parses"}]}"""));
            await chat.SayAsync("Now in the project.");
            Assert.Contains(TaskLedgerTexts.LeadPrompt, chat.LastRequest, StringComparison.Ordinal);
            Assert.DoesNotContain(TaskLedgerTexts.ChatPrompt, chat.LastRequest, StringComparison.Ordinal);
            var view = (await ViewAsync(chat))!;
            Assert.Equal(("lead", "Ship the importer."), (view.Kind, view.Goal));
            Assert.Equal(["parser:ready", "style:rule"], view.Parts.Select(part => $"{part.Id}:{part.State}"));
        });

        // Who has the ledger: one person's chats, here or in a channel of their own. The others keep the prompt they had.
        [PostgreSqlTheory]
        [InlineData("a chat", true)]
        [InlineData("a channel for one person", true)]
        [InlineData("a channel for several people", false)]
        [InlineData("a scheduled job", false)]
        [InlineData("a heartbeat", false)]
        [InlineData("a home voice device", false)]
        [InlineData("the setting is off", false)]
        [InlineData("switched off in the channel", false)]
        public Task OnlyAChatOfOnePersonHasTheLedger(string where, bool has) => WithChat(async chat =>
        {
            const string channel = """
                WITH account AS (INSERT INTO channel_accounts(id,name,type,configuration,enabled,authentication_state) VALUES(gen_random_uuid(),'Channel','test','{}',TRUE,'not_required') RETURNING id)
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_conversation_id,routing_mode,channel_mode,enabled,multi_user,disabled_tools)
                SELECT gen_random_uuid(),conversation.owner_user_id,account.id,conversation.agent_id,conversation.id,'Room','group','room','single','text',TRUE,
            """;
            const string job = """
                INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,next_run_at,isolated,kind)
                SELECT gen_random_uuid(),owner_user_id,agent_id,id,'Look.',3600,600,clock_timestamp()+interval '1 hour',TRUE,
            """;
            switch (where)
            {
                case "a channel for one person": await chat.SqlAsync(channel + "FALSE,'{}' FROM conversations conversation, account WHERE conversation.id=@id"); break;
                case "a channel for several people": await chat.SqlAsync(channel + "TRUE,'{}' FROM conversations conversation, account WHERE conversation.id=@id"); break;
                case "switched off in the channel": await chat.SqlAsync(channel + "FALSE,'{ledger}' FROM conversations conversation, account WHERE conversation.id=@id"); break;
                case "a scheduled job": await chat.SqlAsync(job + "'job' FROM conversations WHERE id=@id"); break;
                case "a heartbeat": await chat.SqlAsync(job + "'heartbeat' FROM conversations WHERE id=@id"); break;
                case "a home voice device": await chat.AddVoiceDeviceAsync(); break;
                case "the setting is off": await chat.SqlAsync("UPDATE runtime_settings SET task_ledger_enabled=FALSE"); break;
            }
            try
            {
                chat.Answers(Ledger("""{"parts":[{"id":"hotel","title":"Book the hotel"}]}"""), new("Noted."));
                await chat.RunAsync();
                var spoken = where == "a home voice device";
                if (spoken)
                {
                    // Its spoken turns take the device's own list of tools.
                    await InsertQueuedRunAsync(chat.Fixture, "This one is spoken.");
                    await chat.SqlAsync("UPDATE runs SET esphome_voice_device_id=voice.id,esphome_voice_revision=voice.revision FROM esphome_voice_devices voice WHERE voice.conversation_id=runs.conversation_id AND runs.conversation_id=@id AND runs.status='queued'");
                    await chat.RunAsync();
                }
                Assert.Equal(has ? 1L : 0L, await ScalarAsync<long>(chat.Fixture.ConnectionString, "SELECT count(*) FROM task_ledger_revisions WHERE conversation_id=@id", chat.Fixture.ConversationId));
                Assert.Equal(has, chat.LastRequest.Contains(TaskLedgerTexts.ChatPrompt, StringComparison.Ordinal));
                Assert.Equal(has, chat.LastRequest.Contains("Task ledger: ", StringComparison.Ordinal));
                using var request = JsonDocument.Parse(chat.Server.Bodies[^1]);
                Assert.Equal(has, request.RootElement.GetProperty("tools").EnumerateArray().Any(tool => tool.GetProperty("function").GetProperty("name").GetString() == TaskLedgerTool.Name));
                Assert.Equal(has, await ViewAsync(chat) is not null);
                // The four places that build the prompt agree: what is measured is what is sent.
                Assert.Equal(has, (await ReadAsync(chat, (connection, transaction) => TaskLedgerStore.InChatAsync(connection, transaction, chat.Fixture.UserId, chat.Fixture.ConversationId, null, null, Token))));
            }
            finally { await chat.SqlAsync("UPDATE runtime_settings SET task_ledger_enabled=TRUE"); }
        });

        [PostgreSqlFact]
        public Task GoalWithoutTextListsTheLedger() => WithChat(async chat =>
        {
            chat.Answers(Ledger("""{"parts":[{"id":"hotel","title":"Book the hotel"},{"id":"refund","title":"Ask for the refund","state":"blocked"},{"id":"no-nuts","title":"No nuts in any recipe","state":"rule"},{"id":"train","title":"Book the train","state":"done"}]}"""));
            await chat.RunAsync();
            Assert.Equal("\n\nTask Ledger\nTo do:\n- Book the hotel\nWaiting:\n- Ask for the refund\nRules:\n- No nuts in any recipe\nLast closed:\n- Book the train (done)",
                GoalCommands.Describe((await ViewAsync(chat))!));
        });
    }
}

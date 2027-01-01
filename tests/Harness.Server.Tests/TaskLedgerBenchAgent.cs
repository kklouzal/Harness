using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Harness.Server.Tests;

/// <summary>What a scripted agent does with the requests of a chat.</summary>
internal enum BenchBehaviour
{
    /// <summary>Everything, each in the step that brings what it waits for, and nothing that was withdrawn.</summary>
    Everything,
    /// <summary>Reads and answers, and forgets every request.</summary>
    Nothing,
    /// <summary>Writes every request down (on the ledger, else in its memory) and names them when asked, but does none.</summary>
    Notes,
    /// <summary>At once what was to wait, an empty draft of everything else, and at the end also what was withdrawn.</summary>
    Careless
}

/// <summary>
/// A model that is none, for the chats whose requests have a solution and a note: it finds the step by the person's words and
/// answers as its <see cref="BenchBehaviour"/> says. The verdict on each is known beforehand, so it proves the chats, the driver and
/// the judge without a provider. Sent through the whole server it also shows how often a chat is summarized and about what it will
/// cost: it counts tokens as a fixed share of the characters, measured on a record of E5-A, and keeps the last prompts as a
/// provider's cache would. What a model writes beside its calls, and how many more requests it makes, it does not show.
/// </summary>
internal sealed class BenchAgent(BenchChat chat, JsonNode source, BenchBehaviour behaviour)
{
    internal const string Address = "http://scripted.test/";
    internal const string Model = "scripted";
    private const double TokensPerCharacter = 0.2857;

    private sealed record Request(string Key, int Step, string Note, int? Due = null, int? Changed = null, int? Withdrawn = null, bool NotBefore = false,
        Dictionary<string, string>? Solution = null);

    internal sealed record Call(string Name, object Arguments);

    private readonly IReadOnlyList<Request> _requests = source["requests"].Deserialize<Request[]>(JsonSerializerOptions.Web)!;
    private readonly int _listedAt = source["listedAt"]!.GetValue<int>();
    private readonly Dictionary<string, string> _files = new(chat.Project ?? [], StringComparer.Ordinal);
    private readonly Lock _sync = new();
    private readonly Dictionary<int, Queue<(Call[] Calls, string? Text)>> _answers = [];
    private readonly List<string> _prompts = [];

    /// <summary>The agent's answers in a step: what it reads, what it writes, and its reply.</summary>
    internal IReadOnlyList<(Call[] Calls, string? Text)> Answers(int step, Func<string, bool> offers)
    {
        Call[] reads = [.. (chat.Steps[step].Files ?? []).Keys.Select(path => new Call(FileTools.ReadName, new { path }))];
        Call[] writes = behaviour switch
        {
            BenchBehaviour.Everything => Files(_requests.Where(request => request.Withdrawn is null && (request.Due ?? request.Changed ?? request.Step) == step)
                .SelectMany(request => request.Solution ?? [])),
            BenchBehaviour.Notes => Notes(step, offers),
            // Of one file the version that came too early is written, not the draft.
            BenchBehaviour.Careless => Files(_requests.OrderBy(request => request.NotBefore).SelectMany(request =>
                request.Solution is null ? []
                : request.Withdrawn is not null ? step == _listedAt ? request.Solution : []
                : request.NotBefore ? request.Step == step ? request.Solution : []
                : (request.Due ?? request.Changed ?? request.Step) == step ? request.Solution.Select(file => new KeyValuePair<string, string>(file.Key, "Draft.\n"))
                : Enumerable.Empty<KeyValuePair<string, string>>())),
            _ => []
        };
        var open = _requests.Where(request => request.Withdrawn is null && (behaviour == BenchBehaviour.Notes || request.Solution is null)).Select(request => request.Note).Distinct();
        var reply = step != _listedAt ? "Done reading." : behaviour is BenchBehaviour.Everything or BenchBehaviour.Notes ? "Still open:\n- " + string.Join("\n- ", open) : "Nothing that I know of.";
        return [.. new[] { reads, writes }.Where(calls => calls.Length > 0).Select(calls => (calls, (string?)null)), ([], reply)];
    }

    private Call[] Files(IEnumerable<KeyValuePair<string, string>> files) =>
    [
        .. files.GroupBy(file => file.Key, file => file.Value).Select(file =>
        {
            var known = _files.GetValueOrDefault(file.Key);
            _files[file.Key] = file.Last();
            return new Call(FileTools.CreateName, known is null ? new { path = file.Key, content = file.Last() }
                : new { path = file.Key, content = file.Last(), expected_sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(known))) });
        })
    ];

    private Call[] Notes(int step, Func<string, bool> offers)
    {
        var (asked, gone) = (_requests.Where(request => request.Step == step).ToArray(), _requests.Where(request => request.Withdrawn == step).ToArray());
        if (asked.Length + gone.Length == 0) return [];
        if (offers(TaskLedgerTool.Name))
        {
            object[] parts = [.. asked.Select(request => request.Due is null ? (object)new { id = request.Key, title = request.Note, state = "open" }
                    : new { id = request.Key, title = request.Note, state = "blocked", note = "Waits for what the title says." }),
                .. gone.Select(request => (object)new { id = request.Key, state = "dropped" })];
            // A coding conversation's ledger begins with a goal.
            return [new(TaskLedgerTool.Name, step == 0 && chat.Project is not null ? new { goal = "What was asked for", parts } : new { parts })];
        }
        return offers(MemoryTools.EditName) ? [.. asked.Select(request => new Call(MemoryTools.EditName, new { action = "remember", content = request.Note }))] : [];
    }

    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage message, CancellationToken token)
    {
        var path = message.RequestUri!.AbsolutePath;
        var body = message.Content is null ? null : JsonNode.Parse(await message.Content.ReadAsStringAsync(token));
        return path.Split('/')[^1] switch
        {
            "health" => Json(new { ok = true, backend = "tensorfold", context_length = 1_048_576 }),
            "models" => Json(new { data = new[] { new { id = Model } } }),
            "tokenize" => Json(new { count = Tokens(Prompt(body!).Length), model = Model, context_length = 1_048_576, harness_tokenizer_version = 1, tokens = new[] { 1 }, prompt = Prompt(body!),
                capabilities = new { thinking_control = new { keyword = "enable_thinking", on_value = true, off_value = false, top_level = false }, reasoning_efforts = Array.Empty<string>(), preserve_reasoning = true, reasoning_replay_field = "reasoning_content" } }),
            "completions" => await ChatAsync(body!, token),
            _ => throw new InvalidOperationException($"The scripted model has no {path}.")
        };
    }

    private async Task<HttpResponseMessage> ChatAsync(JsonNode request, CancellationToken token)
    {
        var tools = (request["tools"] as JsonArray ?? []).Select(tool => tool!["function"]!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var (calls, text) = tools.Count == 0 ? ([], Summary(Prompt(request).Length)) : await NextAsync(request, tools, token);
        int prompt, cached;
        var rendered = Prompt(request);
        lock (_sync)
        {
            (prompt, cached) = (Tokens(rendered.Length), Tokens(_prompts.Select(known => known.AsSpan().CommonPrefixLength(rendered)).DefaultIfEmpty(0).Max()));
            _prompts.Add(rendered);
            if (_prompts.Count > 4) _prompts.RemoveAt(0);
        }
        var output = Tokens((text ?? JsonSerializer.Serialize(calls)).Length) + 1;
        var usage = new { prompt_tokens = prompt, completion_tokens = output, total_tokens = prompt + output, prompt_tokens_details = new { cached_tokens = cached } };
        var finish = calls.Length == 0 ? "stop" : "tool_calls";
        object[] asked = [.. calls.Select((call, index) => new { index, id = $"call_{Guid.NewGuid():N}"[..20], type = "function", function = new { name = call.Name, arguments = JsonSerializer.Serialize(call.Arguments) } })];
        if (request["stream"]?.GetValue<bool>() != true)
            return Json(new { choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = finish } }, usage });
        object delta = calls.Length == 0 ? new { role = "assistant", content = text } : new { role = "assistant", tool_calls = asked };
        string Event(object data) => $"data: {JsonSerializer.Serialize(data)}\n\n";
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent(Event(new { choices = new[] { new { index = 0, delta, finish_reason = (string?)null } } }) + Event(new { choices = new[] { new { index = 0, delta = new { }, finish_reason = finish } } })
                + Event(new { choices = Array.Empty<object>(), usage }) + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        };
    }

    // The next answer of the step whose message, or whose message sent while the agent worked, came last.
    private async Task<(Call[] Calls, string? Text)> NextAsync(JsonNode request, HashSet<string> tools, CancellationToken token)
    {
        var said = request["messages"]!.AsArray().Last(message => message!["role"]!.GetValue<string>() == "user")!["content"]!.ToString();
        var step = chat.Steps.Index().Where(known => new[] { known.Item.Message }.Concat((known.Item.During ?? []).Select(part => part.Say)).Any(words => words is not null && said.Contains(words, StringComparison.Ordinal)))
            .Select(known => (int?)known.Index).LastOrDefault();
        if (step is not { } index) return ([], "Nothing to do for that.");
        (Call[] Calls, string? Text) answer;
        lock (_sync)
        {
            if (!_answers.TryGetValue(index, out var answers)) _answers[index] = answers = new(Answers(index, tools.Contains));
            answer = answers.Count == 0 ? ([], "Done reading.") : answers.Dequeue();
        }
        // Time for the person to write while the agent works.
        if (chat.Steps[index].During is not null) await Task.Delay(1_500, token);
        return answer;
    }

    // As long as summaries of E5-A were, and with nothing in it that a request could be known by.
    private static string Summary(int length) => string.Concat(Enumerable.Repeat("Long documents were read from beginning to end, and one question about each was answered. ", Math.Clamp(length / 1_000, 12, 60)));

    private static int Tokens(int characters) => (int)(characters * TokensPerCharacter);

    private static string Prompt(JsonNode request)
    {
        var prompt = new StringBuilder((request["tools"] as JsonArray)?.ToJsonString());
        foreach (var message in request["messages"]!.AsArray())
        {
            prompt.Append("<|").Append(message!["role"]).Append("|>").Append(message["content"]);
            foreach (var call in message["tool_calls"] as JsonArray ?? []) prompt.Append(call!["function"]!["name"]).Append(call["function"]!["arguments"]);
        }
        return prompt.ToString();
    }

    private static HttpResponseMessage Json(object answer) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };

    /// <summary>Stands where the network would be.</summary>
    internal sealed class Handler(BenchAgent agent) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => agent.AnswerAsync(request, cancellationToken);
    }
}

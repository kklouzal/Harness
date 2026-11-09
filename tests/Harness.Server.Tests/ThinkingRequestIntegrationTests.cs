using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ThinkingRequestIntegrationTests
{
    // Exact official template, pinned to de4b8e4d43b917e7706784d8bb445c9af86a3540.
    // SHA256 c3cf9e34abf4f9e36c2d72165aa9c132d3e2a725b6c2586aaa3a8af9d7a81041.
    private const string FlashNextTemplate = "{%- set image_count = namespace(value=0) %}\n{%- set video_count = namespace(value=0) %}\n{%- macro render_content(content, do_vision_count, is_system_content=false) %}\n    {%- if content is string %}\n        {{- content }}\n    {%- elif content is iterable and content is not mapping %}\n        {%- for item in content %}\n            {%- if 'image' in item or 'image_url' in item or item.type == 'image' %}\n                {%- if is_system_content %}\n                    {{- raise_exception('System message cannot contain images.') }}\n                {%- endif %}\n                {%- if do_vision_count %}\n                    {%- set image_count.value = image_count.value + 1 %}\n                {%- endif %}\n                {%- if add_vision_id %}\n                    {{- 'Picture ' ~ image_count.value ~ ': ' }}\n                {%- endif %}\n                {{- '<|vision_start|><|image_pad|><|vision_end|>' }}\n            {%- elif 'video' in item or item.type == 'video' %}\n                {%- if is_system_content %}\n                    {{- raise_exception('System message cannot contain videos.') }}\n                {%- endif %}\n                {%- if do_vision_count %}\n                    {%- set video_count.value = video_count.value + 1 %}\n                {%- endif %}\n                {%- if add_vision_id %}\n                    {{- 'Video ' ~ video_count.value ~ ': ' }}\n                {%- endif %}\n                {{- '<|vision_start|><|video_pad|><|vision_end|>' }}\n            {%- elif 'text' in item %}\n                {{- item.text }}\n            {%- else %}\n                {{- raise_exception('Unexpected item type in content.') }}\n            {%- endif %}\n        {%- endfor %}\n    {%- elif content is none or content is undefined %}\n        {{- '' }}\n    {%- else %}\n        {{- raise_exception('Unexpected content type.') }}\n    {%- endif %}\n{%- endmacro %}\n{%- if not messages %}\n    {{- raise_exception('No messages provided.') }}\n{%- endif %}\n{%- set reasoning_instructions = '' %}\n{%- if enable_thinking is undefined or enable_thinking is true %}\n    {%- set resolved_reasoning_effort = reasoning_effort|default('xhigh') %}\n    {%- if resolved_reasoning_effort not in ('xhigh', 'medium', 'low') %}\n        {{- raise_exception('Unexpected reasoning effort ' ~ reasoning_effort ~ '. Supported types are xhigh (default), medium, and low.') }}\n    {%- endif %}\n    {%- if resolved_reasoning_effort == 'xhigh' %}\n        {%- set reasoning_instructions = 'Reasoning effort is set to xhigh. Please think carefully through the task, validate key assumptions, consider plausible alternatives, and prioritize correctness, consistency, and clarity in the final answer.' %}\n    {%- elif resolved_reasoning_effort == 'low' %}\n        {%- set reasoning_instructions = 'Reasoning effort is set to low. Keep your thinking brief and focused, moving directly to the conclusion without unnecessary elaboration.' %}\n    {%- endif %}\n{%- endif %}\n{%- if tools and tools is iterable and tools is not mapping %}\n    {{- '<|im_start|>system\\n' }}\n    {%- if reasoning_instructions %}\n        {{- reasoning_instructions + '\\n\\n' }}\n    {%- endif %}\n    {{- \"# Tools\\n\\nYou have access to the following functions:\\n\\n<tools>\" }}\n    {%- for tool in tools %}\n        {{- \"\\n\" }}\n        {{- tool | tojson }}\n    {%- endfor %}\n    {{- \"\\n</tools>\" }}\n    {{- '\\n\\nIf you choose to call a function ONLY reply in the following format with NO suffix:\\n\\n<tool_call>\\n<function=example_function_name>\\n<parameter=example_parameter_1>\\nvalue_1\\n</parameter>\\n<parameter=example_parameter_2>\\nThis is the value for the second parameter\\nthat can span\\nmultiple lines\\n</parameter>\\n</function>\\n</tool_call>\\n\\n<IMPORTANT>\\nReminder:\\n- Function calls MUST follow the specified format: an inner <function=...></function> block must be nested within <tool_call></tool_call> XML tags\\n- Required parameters MUST be specified\\n- You may provide optional reasoning for your function call in natural language BEFORE the function call, but NOT after\\n- If there is no function call available, answer the question like normal with your current knowledge and do not tell the user about function calls\\n</IMPORTANT>' }}\n    {%- if messages[0].role == 'system' %}\n        {%- set content = render_content(messages[0].content, false, true)|trim %}\n        {%- if content %}\n            {{- '\\n\\n' + content }}\n        {%- endif %}\n    {%- endif %}\n    {{- '<|im_end|>\\n' }}\n{%- else %}\n    {%- if messages[0].role == 'system' %}\n        {%- set content = render_content(messages[0].content, false, true)|trim %}\n        {%- if content %}\n            {{- '<|im_start|>system\\n' + (reasoning_instructions + '\\n\\n' if reasoning_instructions else '')  + content + '<|im_end|>\\n' }}\n        {%- elif reasoning_instructions %}\n            {{- '<|im_start|>system\\n' + reasoning_instructions + '<|im_end|>\\n' }}\n        {%- endif %}\n    {%- elif reasoning_instructions %}\n        {{- '<|im_start|>system\\n' + reasoning_instructions + '<|im_end|>\\n' }}\n    {%- endif %}\n{%- endif %}\n{%- set ns = namespace(multi_step_tool=true, last_query_index=messages|length - 1) %}\n{%- for message in messages[::-1] %}\n    {%- set index = (messages|length - 1) - loop.index0 %}\n    {%- if ns.multi_step_tool and message.role == \"user\" %}\n        {%- set content = render_content(message.content, false)|trim %}\n        {%- if not(content.startswith('<tool_response>') and content.endswith('</tool_response>')) %}\n            {%- set ns.multi_step_tool = false %}\n            {%- set ns.last_query_index = index %}\n        {%- endif %}\n    {%- endif %}\n{%- endfor %}\n{%- if ns.multi_step_tool %}\n    {{- raise_exception('No user query found in messages.') }}\n{%- endif %}\n{%- for message in messages %}\n    {%- set content = render_content(message.content, true)|trim %}\n    {%- if message.role == \"system\" %}\n        {%- if not loop.first %}\n            {{- raise_exception('System message must be at the beginning.') }}\n        {%- endif %}\n    {%- elif message.role == \"user\" %}\n        {{- '<|im_start|>' + message.role + '\\n' + content + '<|im_end|>' + '\\n' }}\n    {%- elif message.role == \"assistant\" %}\n        {%- set reasoning_content = '' %}\n        {%- if message.reasoning_content is string %}\n            {%- set reasoning_content = message.reasoning_content %}\n        {%- endif %}\n        {%- set reasoning_content = reasoning_content|trim %}\n        {%- if preserve_thinking is undefined or preserve_thinking is true or loop.index0 > ns.last_query_index %}\n            {{- '<|im_start|>' + message.role + '\\n<think>\\n' + reasoning_content + '\\n</think>\\n\\n' + content }}\n        {%- else %}\n            {{- '<|im_start|>' + message.role + '\\n' + content }}\n        {%- endif %}\n        {%- if message.tool_calls and message.tool_calls is iterable and message.tool_calls is not mapping %}\n            {%- for tool_call in message.tool_calls %}\n                {%- if tool_call.function is defined %}\n                    {%- set tool_call = tool_call.function %}\n                {%- endif %}\n                {%- if loop.first %}\n                    {%- if content|trim %}\n                        {{- '\\n\\n<tool_call>\\n<function=' + tool_call.name + '>\\n' }}\n                    {%- else %}\n                        {{- '<tool_call>\\n<function=' + tool_call.name + '>\\n' }}\n                    {%- endif %}\n                {%- else %}\n                    {{- '\\n<tool_call>\\n<function=' + tool_call.name + '>\\n' }}\n                {%- endif %}\n                {%- if tool_call.arguments is defined and tool_call.arguments != '' %}\n                    {%- for args_name, args_value in tool_call.arguments|items %}\n                        {{- '<parameter=' + args_name + '>\\n' }}\n                        {%- set args_value = args_value | string if args_value is string else args_value | tojson | safe %}\n                        {{- args_value }}\n                        {{- '\\n</parameter>\\n' }}\n                    {%- endfor %}\n                {%- endif %}\n                {{- '</function>\\n</tool_call>' }}\n            {%- endfor %}\n        {%- endif %}\n        {{- '<|im_end|>\\n' }}\n    {%- elif message.role == \"tool\" %}\n        {%- if loop.previtem and loop.previtem.role != \"tool\" %}\n            {{- '<|im_start|>user' }}\n        {%- endif %}\n        {{- '\\n<tool_response>\\n' }}\n        {{- content }}\n        {{- '\\n</tool_response>' }}\n        {%- if not loop.last and loop.nextitem.role != \"tool\" %}\n            {{- '<|im_end|>\\n' }}\n        {%- elif loop.last %}\n            {{- '<|im_end|>\\n' }}\n        {%- endif %}\n    {%- else %}\n        {{- raise_exception('Unexpected message role.') }}\n    {%- endif %}\n{%- endfor %}\n{%- if add_generation_prompt %}\n    {{- '<|im_start|>assistant\\n' }}\n    {%- if enable_thinking is defined and enable_thinking is false %}\n        {{- '<think>\\n\\n</think>\\n\\n' }}\n    {%- else %}\n        {{- '<think>\\n' }}\n    {%- endif %}\n{%- endif %}";

    [Theory]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.LlamaCpp)]
    public async Task SelectedReasoningEffortIsIdenticalForCountingAndGeneration(string type)
    {
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Test", type,
            new Uri("http://provider.invalid/"), "model", TimeSpan.FromSeconds(10), true, 0);
        var requests = new List<(string Path, JsonElement Body)>();
        using var handler = new Handler(async request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal(type == ProviderTypes.Vllm ? "/tokenizer_info" : "/props",
                    request.RequestUri!.AbsolutePath);
                return Json(JsonSerializer.Serialize(new { chat_template = FlashNextTemplate }));
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            var path = request.RequestUri!.AbsolutePath;
            var actualRequest = !body.TryGetProperty("messages", out var projected)
                || projected[0].GetProperty("content").GetString() == "Continue";
            if (actualRequest) requests.Add((path, body));
            if (!actualRequest)
            {
                var hasKwargs = body.TryGetProperty("chat_template_kwargs", out var kwargs);
                var effort = body.TryGetProperty("reasoning_effort", out var selected) ? selected.GetString()
                    : hasKwargs && kwargs.TryGetProperty("reasoning_effort", out selected) ? selected.GetString() : null;
                var enabled = !hasKwargs || !kwargs.TryGetProperty("enable_thinking", out var flag) || flag.GetBoolean();
                var token = !enabled ? 0 : effort switch { "low" => 1, "medium" => 2, "xhigh" => 3, _ => 4 };
                Assert.Equal(type == ProviderTypes.Vllm ? "/tokenize" : "/apply-template", path);
                return Json(type == ProviderTypes.Vllm
                    ? JsonSerializer.Serialize(new { count = 1, tokens = new[] { token } })
                    : JsonSerializer.Serialize(new { prompt = "control " + token }));
            }
            return path switch
            {
                "/apply-template" => Json("{\"prompt\":\"rendered\"}"),
                "/tokenize" => Json("{\"count\":2,\"tokens\":[1,2]}"),
                "/v1/chat/completions" => new(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Done\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream")
                },
                _ => throw new InvalidOperationException("Unexpected fixture request.")
            };
        });
        var factory = new Factory(handler);
        var discovery = new ThinkingControlDiscovery(factory);
        var context = new OpenAiCompatibleContextService(factory, discovery);
        var transport = new OpenAiChatTransport(factory, discovery);
        OpenAiCompatibleProviderAdapter adapter = type == ProviderTypes.Vllm
            ? new VllmProviderAdapter(context, new(factory), transport, new(factory))
            : new LlamaCppProviderAdapter(context, new(factory), transport, new(factory), new LlamaCppRerankTransport(factory));
        HarnessMessage[] messages = [HarnessMessage.User("Continue")];
        var options = new HarnessPromptMeasurementOptions("xhigh");

        await adapter.CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, [], options,
            CancellationToken.None);
        await adapter.CompleteChatAsync(provider, new(messages, provider.Model, Tools: [],
            MaxCompletionTokens: 100, ReasoningEffort: "xhigh"), CancellationToken.None);

        var measured = requests.Single(item => type == ProviderTypes.Vllm
            ? item.Path == "/tokenize" : item.Path == "/apply-template").Body;
        var generated = requests.Single(item => item.Path == "/v1/chat/completions").Body;
        Assert.Equal("xhigh", generated.GetProperty("reasoning_effort").GetString());
        if (type == ProviderTypes.Vllm)
        {
            Assert.False(measured.TryGetProperty("reasoning_effort", out _));
            var kwargs = measured.GetProperty("chat_template_kwargs");
            Assert.Equal("xhigh", kwargs.GetProperty("reasoning_effort").GetString());
            Assert.True(kwargs.GetProperty("enable_thinking").GetBoolean());
        }
        else
        {
            Assert.Equal("xhigh", measured.GetProperty("reasoning_effort").GetString());
            Assert.True(measured.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        }
        Assert.True(generated.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        Assert.True(JsonElement.DeepEquals(measured.GetProperty("chat_template_kwargs").GetProperty("enable_thinking"),
            generated.GetProperty("chat_template_kwargs").GetProperty("enable_thinking")));
        Assert.True(JsonElement.DeepEquals(measured.GetProperty("messages"), generated.GetProperty("messages")));
        Assert.False(measured.TryGetProperty("tools", out _));
        Assert.False(generated.TryGetProperty("tools", out _));
        Assert.False(measured.TryGetProperty("tool_choice", out _));
        Assert.False(generated.TryGetProperty("tool_choice", out _));
    }

    [Theory]
    [InlineData(ProviderTypes.Vllm, "thinking", false)]
    [InlineData(ProviderTypes.LlamaCpp, "thinking", false)]
    [InlineData(ProviderTypes.Vllm, "reasoning_effort", true)]
    [InlineData(ProviderTypes.LlamaCpp, "reasoning_effort", true)]
    public async Task CountingAndGenerationHonorConfiguredValuesForMainAndHiddenWork(string type, string keyword, bool topLevel)
    {
        var configuration = JsonSerializer.Serialize(new
        {
            thinkingKeyword = keyword,
            thinkingOnValue = topLevel ? "\"high\"" : "true",
            thinkingOffValue = topLevel ? "\"none\"" : "false",
            thinkingTopLevel = topLevel
        });
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Test", type,
            new Uri("http://provider.invalid/"), "model", TimeSpan.FromSeconds(10), true, 0,
            ConfigurationJson: configuration);
        var requests = new List<(string Path, JsonElement Body)>();
        using var handler = new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method); // Explicit overrides require no discovery traffic.
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((path, body));
            if (path == "/apply-template") return Json("{\"prompt\":\"rendered\"}");
            if (path == "/tokenize") return Json("{\"count\":2,\"tokens\":[1,2]}");
            Assert.Equal("/v1/chat/completions", path);
            return body.GetProperty("stream").GetBoolean()
                ? new(HttpStatusCode.OK) { Content = new StringContent("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Done\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") }
                : Json("{\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"Done\"},\"finish_reason\":\"stop\"}]}");
        });
        var factory = new Factory(handler);
        var discovery = ThinkingTestConfiguration.UnavailableMetadata();
        var context = new OpenAiCompatibleContextService(factory, discovery);
        var transport = new OpenAiChatTransport(factory, discovery);
        OpenAiCompatibleProviderAdapter adapter = type == ProviderTypes.Vllm
            ? new VllmProviderAdapter(context, new(factory), transport, new(factory))
            : new LlamaCppProviderAdapter(context, new(factory), transport, new(factory), new LlamaCppRerankTransport(factory));
        HarnessMessage[] messages = [HarnessMessage.User("Continue")];
        var measurementOptions = new HarnessPromptMeasurementOptions("on");
        await adapter.CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, [], measurementOptions, CancellationToken.None);
        await adapter.CompleteChatAsync(provider, new(messages, provider.Model, Tools: [], MaxCompletionTokens: 100,
            ReasoningEffort: "on"), CancellationToken.None);
        CheckRequests(enabled: true);
        requests.Clear();
        await new GoalLedgerTokenBudget(provider, adapter, 100, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            measurementOptions: measurementOptions)
            .MeasureAsync("Ledger guidance", "Continue", CancellationToken.None);
        var ledgerMeasurements = requests.Where(item => type == ProviderTypes.Vllm
            ? item.Path == "/tokenize" : item.Path == "/apply-template").ToArray();
        Assert.Equal(2, ledgerMeasurements.Length);
        foreach (var measurement in ledgerMeasurements)
        {
            var value = (topLevel && type != ProviderTypes.Vllm ? measurement.Body
                : measurement.Body.GetProperty("chat_template_kwargs")).GetProperty(keyword);
            if (topLevel) Assert.Equal("high", value.GetString());
            else Assert.True(value.GetBoolean());
        }
        requests.Clear();
        var options = new HarnessTextCompletionOptions(false);
        await adapter.CountPlainPromptTokensAsync(provider, messages, options, CancellationToken.None);
        await adapter.CompleteNonStreamingAsync(provider, messages, 100, null, 4096, HarnessPromptCaching.PreferReuse, options, CancellationToken.None);
        CheckRequests(enabled: false);

        void CheckRequests(bool enabled)
        {
            var measured = requests.Single(item => type == ProviderTypes.Vllm ? item.Path == "/tokenize" : item.Path == "/apply-template").Body;
            var generated = requests.Single(item => item.Path == "/v1/chat/completions").Body;
            var countedValue = (topLevel && type != ProviderTypes.Vllm ? measured
                : measured.GetProperty("chat_template_kwargs")).GetProperty(keyword);
            var generatedValue = (topLevel ? generated : generated.GetProperty("chat_template_kwargs")).GetProperty(keyword);
            Assert.True(JsonElement.DeepEquals(countedValue, generatedValue));
            if (topLevel) Assert.Equal(enabled ? "high" : "none", generatedValue.GetString());
            else Assert.Equal(enabled, generatedValue.GetBoolean());
        }
    }

    [Theory]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.LlamaCpp)]
    public void ProviderSettingsValidateAndPreserveOverride(string type)
    {
        var descriptor = type == ProviderTypes.Vllm ? VllmProviderAdapter.PluginDescriptor : LlamaCppProviderAdapter.PluginDescriptor;
        var valid = JsonSerializer.SerializeToElement(new
        {
            baseUrl = "http://provider.invalid/",
            thinkingKeyword = "thinking",
            thinkingOnValue = "true",
            thinkingOffValue = "false"
        });
        Assert.True(ProviderConfiguration.TryNormalize(descriptor, valid, out var normalized, out var error), error);
        using var saved = JsonDocument.Parse(normalized!.Json);
        Assert.Equal("thinking", saved.RootElement.GetProperty("thinkingKeyword").GetString());
        var invalid = JsonSerializer.SerializeToElement(new { baseUrl = "http://provider.invalid/", thinkingKeyword = "thinking" });
        Assert.False(ProviderConfiguration.TryNormalize(descriptor, invalid, out _, out error));
        Assert.Contains("on/off", error);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}

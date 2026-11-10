using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CodexAppServerClientTests
{
    [Theory]
    [InlineData(null, "ultra", "low", false)]
    [InlineData(null, "ultra", "low", true)]
    [InlineData("ultra", "low", "ultra", false)]
    [InlineData("future", "low", "future", false)]
    public async Task ProviderDefaultReplacesPersistentOverrideWithNativePolicy(
        string? configured, string explicitEffort, string expectedDefault, bool missingEffort)
    {
        var observed = new List<string?>();
        var configReads = 0;
        var catalogReads = 0;
        var factory = RuntimeFactory(async process =>
        {
            string? nativeEffort = configured;
            string? developerInstructions = null;
            for (var index = 0; index < 2; index++)
            {
                using var thread = await process.ReadClientMessageAsync();
                Assert.Equal(index == 0 ? "thread/start" : "thread/resume",
                    thread.RootElement.GetProperty("method").GetString());
                var parameters = thread.RootElement.GetProperty("params");
                if (index == 0) developerInstructions = parameters.GetProperty("developerInstructions").GetString();
                else Assert.False(parameters.TryGetProperty("developerInstructions", out _));
                await ReplyAsync(process, thread, new { thread = new { id = "thread-policy" }, model = "model-a", cwd = "/workspace" });
                while (true)
                {
                    using var request = await process.ReadClientMessageAsync();
                    switch (request.RootElement.GetProperty("method").GetString())
                    {
                        case "config/read":
                            configReads++;
                            Assert.Equal(1, index);
                            Assert.Equal("/workspace", request.RootElement.GetProperty("params").GetProperty("cwd").GetString());
                            Assert.False(request.RootElement.GetProperty("params").GetProperty("includeLayers").GetBoolean());
                            await ReplyAsync(process, request, missingEffort
                                ? new { config = new { }, origins = new { } }
                                : (object)new
                                {
                                    config = new { model_reasoning_effort = configured, ignored_private_field = "fixture-private" },
                                    origins = new { }
                                });
                            continue;
                        case "model/list":
                            catalogReads++;
                            Assert.Null(configured);
                            Assert.True(request.RootElement.GetProperty("params").GetProperty("includeHidden").GetBoolean());
                            await ReplyAsync(process, request, new { data = new[] { DefaultModel("model-a") }, nextCursor = (string?)null });
                            continue;
                        case "turn/start":
                            var turn = request.RootElement.GetProperty("params");
                            Assert.Equal("thread-policy", turn.GetProperty("threadId").GetString());
                            Assert.False(turn.TryGetProperty("collaborationMode", out _));
                            Assert.False(turn.TryGetProperty("developerInstructions", out _));
                            // Pinned native semantics: a missing/null effort keeps
                            // previous thread settings, not the provider default.
                            if (turn.TryGetProperty("effort", out var effort) && effort.ValueKind != JsonValueKind.Null)
                                nativeEffort = effort.GetString();
                            observed.Add(nativeEffort ?? "low");
                            await ReplyAsync(process, request, new
                            {
                                turn = new { id = $"turn-policy-{index}", status = "inProgress", items = Array.Empty<object>() }
                            });
                            await CompleteDefaultTurnAsync(process, "thread-policy", $"turn-policy-{index}");
                            break;
                        default:
                            throw new InvalidOperationException("Unexpected default-policy fixture request.");
                    }
                    break;
                }
            }
            Assert.Equal("Keep the coding policy.", developerInstructions);
            await process.ServerLifetime;
        }, automaticDefaults: false);
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var first = await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("explicit", Cwd: "/workspace", Model: "model-a",
                ReasoningEffort: explicitEffort, DeveloperInstructions: "Keep the coding policy."),
            timeout: TimeSpan.FromSeconds(5));
        var second = await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("Provider default", first.ThreadId, "/workspace", "model-a"),
            timeout: TimeSpan.FromSeconds(5));

        Assert.Equal(first.ThreadId, second.ThreadId);
        Assert.Equal(new[] { explicitEffort, expectedDefault }, observed);
        Assert.Equal(1, configReads);
        Assert.Equal(configured is null ? 1 : 0, catalogReads);
        Assert.False(factory.Process!.Disposed);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "/project/override")]
    public async Task ProviderDefaultReadsPolicyAtAuthoritativeThreadDirectory(bool resume, string? overrideCwd)
    {
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            Assert.Equal(resume ? "thread/resume" : "thread/start", thread.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, thread, new
            {
                thread = new { id = "thread-project" },
                model = "model-a",
                cwd = "/project/native"
            });
            using var policy = await process.ReadClientMessageAsync();
            Assert.Equal("config/read", policy.RootElement.GetProperty("method").GetString());
            Assert.Equal(overrideCwd ?? "/project/native",
                policy.RootElement.GetProperty("params").GetProperty("cwd").GetString());
            Assert.False(policy.RootElement.GetProperty("params").GetProperty("includeLayers").GetBoolean());
            // Project policy differs from the thread-agnostic model default.
            await ReplyAsync(process, policy, new { config = new { model_reasoning_effort = "ultra" } });
            using var turn = await process.ReadClientMessageAsync();
            Assert.Equal("turn/start", turn.RootElement.GetProperty("method").GetString());
            Assert.Equal("ultra", turn.RootElement.GetProperty("params").GetProperty("effort").GetString());
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "turn-project", status = "inProgress", items = Array.Empty<object>() }
            });
            await CompleteDefaultTurnAsync(process, "thread-project", "turn-project");
            await process.ServerLifetime;
        }, automaticDefaults: false);
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("default", resume ? "thread-project" : null, overrideCwd, "model-a"),
            timeout: TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("relative")]
    [InlineData("oversize")]
    [InlineData("invalid-text")]
    public async Task InvalidNativeWorkingDirectoryFailsBeforeDefaultLookup(string failure)
    {
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            var fields = new Dictionary<string, object?>
            {
                ["thread"] = new { id = "thread-invalid-cwd" },
                ["model"] = "model-a"
            };
            if (failure != "missing") fields["cwd"] = failure switch
            {
                "null" => null,
                "relative" => "relative/directory",
                "oversize" => "/" + new string('x', FileTools.MaxPathLength),
                "invalid-text" => "/invalid\u0000directory",
                _ => throw new InvalidOperationException("Unexpected working-directory fixture.")
            };
            await ReplyAsync(process, thread, fields);
            await process.ServerLifetime;
        }, automaticDefaults: false);
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("default", Model: "model-a"), timeout: TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task ProviderDefaultUsesSelectedModelMetadataIncludingNativeSelectionAndAliases(
        bool explicitModel, bool catalogAlias, bool paginated)
    {
        var catalogReads = 0;
        var factory = RuntimeFactory(async process =>
        {
            using var resume = await process.ReadClientMessageAsync();
            Assert.Equal("thread/resume", resume.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, resume, new
            {
                thread = new { id = "thread-selected" },
                model = explicitModel ? "model-a" : "model-b",
                cwd = "/workspace"
            });
            using var policy = await process.ReadClientMessageAsync();
            Assert.Equal("config/read", policy.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, policy, new { config = new { model_reasoning_effort = (string?)null }, origins = new { } });
            if (paginated)
            {
                using var page = await process.ReadClientMessageAsync();
                Assert.Equal("model/list", page.RootElement.GetProperty("method").GetString());
                await ReplyAsync(process, page, new { data = new[] { DefaultModel("model-a") }, nextCursor = "page-2" });
                catalogReads++;
            }
            using var catalog = await process.ReadClientMessageAsync();
            Assert.Equal("model/list", catalog.RootElement.GetProperty("method").GetString());
            if (paginated) Assert.Equal("page-2", catalog.RootElement.GetProperty("params").GetProperty("cursor").GetString());
            await ReplyAsync(process, catalog, new
            {
                data = new[] { DefaultModel(catalogAlias ? "catalog-id" : "model-b", "medium", "model-b") },
                nextCursor = (string?)null
            });
            catalogReads++;
            using var turn = await process.ReadClientMessageAsync();
            Assert.Equal("turn/start", turn.RootElement.GetProperty("method").GetString());
            Assert.Equal("medium", turn.RootElement.GetProperty("params").GetProperty("effort").GetString());
            Assert.False(turn.RootElement.GetProperty("params").TryGetProperty("collaborationMode", out _));
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "turn-selected", status = "inProgress", items = Array.Empty<object>() }
            });
            await CompleteDefaultTurnAsync(process, "thread-selected", "turn-selected");
            await process.ServerLifetime;
        }, automaticDefaults: false);
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var result = await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("default", "thread-selected", Model: explicitModel ? "model-b" : null),
            timeout: TimeSpan.FromSeconds(5));
        Assert.Equal("thread-selected", result.ThreadId);
        Assert.Equal(paginated ? 2 : 1, catalogReads);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("future", false)]
    public async Task NativeCatalogDefaultDoesNotRequireMembershipInSelectableEfforts(string effort, bool emptyEfforts)
    {
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new
            {
                thread = new { id = "thread-native-default" },
                model = "model-a",
                cwd = "/workspace"
            });
            using var policy = await process.ReadClientMessageAsync();
            Assert.Equal("config/read", policy.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, policy, new { config = new { } });
            using var catalog = await process.ReadClientMessageAsync();
            Assert.Equal("model/list", catalog.RootElement.GetProperty("method").GetString());
            var model = DefaultModel("model-a", effort);
            if (emptyEfforts) model = model with { SupportedReasoningEfforts = [] };
            // ModelPreset independently projects None as the default and its
            // supported vector. The pinned open-string schema adds no relation.
            await ReplyAsync(process, catalog, new { data = new[] { model }, nextCursor = (string?)null });
            using var turn = await process.ReadClientMessageAsync();
            Assert.Equal("turn/start", turn.RootElement.GetProperty("method").GetString());
            Assert.Equal(effort, turn.RootElement.GetProperty("params").GetProperty("effort").GetString());
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "turn-native-default", status = "inProgress", items = Array.Empty<object>() }
            });
            await CompleteDefaultTurnAsync(process, "thread-native-default", "turn-native-default");
            await process.ServerLifetime;
        }, automaticDefaults: false);
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("default", Model: "model-a"), timeout: TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("high")]
    [InlineData("ultra")]
    public async Task ExplicitEffortDoesNotReadProviderDefaultMetadata(string effort)
    {
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "thread-explicit" }, model = "model-a", cwd = "/workspace" });
            using var turn = await process.ReadClientMessageAsync();
            Assert.Equal("turn/start", turn.RootElement.GetProperty("method").GetString());
            Assert.Equal(effort, turn.RootElement.GetProperty("params").GetProperty("effort").GetString());
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "turn-explicit", status = "inProgress", items = Array.Empty<object>() }
            });
            await CompleteDefaultTurnAsync(process, "thread-explicit", "turn-explicit");
            await process.ServerLifetime;
        }, automaticDefaults: false);
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("explicit", Model: "model-a", ReasoningEffort: effort),
            timeout: TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("missing-config")]
    [InlineData("null-config")]
    [InlineData("invalid-config")]
    [InlineData("invalid-effort")]
    [InlineData("blank-effort")]
    [InlineData("missing-model")]
    [InlineData("missing-default")]
    [InlineData("blank-default")]
    [InlineData("duplicate-model")]
    [InlineData("ambiguous-alias")]
    [InlineData("bad-cursor")]
    [InlineData("duplicate-cursor")]
    [InlineData("page-limit")]
    [InlineData("model-limit")]
    public async Task InvalidDefaultMetadataFailsAdmissionWithoutRetainingPreviousEffort(string failure)
    {
        var catalogReads = 0;
        var catalogFailure = failure is not ("missing-config" or "null-config" or "invalid-config"
            or "invalid-effort" or "blank-effort");
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "thread-failed-default" }, model = "selected", cwd = "/workspace" });
            using var policy = await process.ReadClientMessageAsync();
            Assert.Equal("config/read", policy.RootElement.GetProperty("method").GetString());
            var policyJson = failure switch
            {
                "missing-config" => "{\"origins\":{}}",
                "null-config" => "{\"config\":null}",
                "invalid-config" => "{\"config\":[]}",
                "invalid-effort" => "{\"config\":{\"model_reasoning_effort\":1}}",
                "blank-effort" => "{\"config\":{\"model_reasoning_effort\":\" \"}}",
                _ => "{\"config\":{\"model_reasoning_effort\":null}}"
            };
            await ReplyAsync(process, policy, JsonSerializer.Deserialize<JsonElement>(policyJson));
            if (catalogFailure)
            {
                var responses = failure == "page-limit" ? 32 : failure == "duplicate-cursor" ? 2 : 1;
                for (var index = 0; index < responses; index++)
                {
                    using var request = await process.ReadClientMessageAsync();
                    Assert.Equal("model/list", request.RootElement.GetProperty("method").GetString());
                    catalogReads++;
                    object[] models = failure switch
                    {
                        "missing-model" or "bad-cursor" or "duplicate-cursor" or "page-limit" => [],
                        "missing-default" => [new { id = "selected", model = "selected", supportedReasoningEfforts = new[] { new { reasoningEffort = "low" } } }],
                        "blank-default" => [DefaultModel("selected", " ")],
                        "duplicate-model" => [DefaultModel("selected"), DefaultModel("selected")],
                        "ambiguous-alias" => [DefaultModel("one", name: "selected"), DefaultModel("two", name: "selected")],
                        "model-limit" => Enumerable.Range(0, 1_001).Select(value => (object)DefaultModel($"model-{value}")).ToArray(),
                        _ => throw new InvalidOperationException("Unexpected invalid-default fixture.")
                    };
                    var cursor = failure switch
                    {
                        "bad-cursor" => " padded ",
                        "duplicate-cursor" => "same",
                        "page-limit" => $"page-{index}",
                        _ => null
                    };
                    await ReplyAsync(process, request, new { data = models, nextCursor = cursor });
                }
            }
            await process.ServerLifetime;
        }, automaticDefaults: false);
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var pending = runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("default", Model: "selected"), timeout: TimeSpan.FromSeconds(5));
        if (failure == "missing-model") await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() => pending);
        else await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => pending);
        Assert.Equal(!catalogFailure ? 0 : failure == "page-limit" ? 32 : failure == "duplicate-cursor" ? 2 : 1,
            catalogReads);
    }

    [Fact]
    public async Task DefaultDiscoveryHonorsCallerCancellationBeforeTurnStart()
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "thread-cancel-default" }, model = "model-a", cwd = "/workspace" });
            using var policy = await process.ReadClientMessageAsync();
            Assert.Equal("config/read", policy.RootElement.GetProperty("method").GetString());
            requested.SetResult();
            await process.ServerLifetime;
        }, automaticDefaults: false);
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        using var cancellation = new CancellationTokenSource();
        var pending = runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("default", Model: "model-a"), timeout: TimeSpan.FromSeconds(5),
            cancellationToken: cancellation.Token);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task DefaultDiscoveryHasOneDeadlineAcrossCatalogPages() => await CodexAppServerClientTests.WithDoublingExecutionTimeoutAsync(
        TimeSpan.FromSeconds(1), async timeout =>
    {
        // The execution timeout also bounds thread/start; a loaded host repeats with twice the timeout (see
        // IsExecutionSetupTimeout). The replies' delays scale with it.
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "thread-timeout-default" }, model = "model-a", cwd = "/workspace" });
            using var policy = await process.ReadClientMessageAsync();
            await Task.Delay(timeout * 0.6);
            await ReplyAsync(process, policy, new { config = new { model_reasoning_effort = (string?)null } });
            using var first = await process.ReadClientMessageAsync();
            // Each response fits the one-second RPC timeout, but the pair
            // exceeds the single discovery deadline. Per-page resets would
            // incorrectly admit the following successful response and turn.
            await Task.Delay(timeout * 0.6);
            await ReplyAsync(process, first, new { data = new[] { DefaultModel("other") }, nextCursor = "next" });
            using var second = await process.ReadClientMessageAsync();
            Assert.Equal("next", second.RootElement.GetProperty("params").GetProperty("cursor").GetString());
            await ReplyAsync(process, second, new { data = new[] { DefaultModel("model-a") }, nextCursor = (string?)null });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "turn-timeout-default", status = "inProgress", items = Array.Empty<object>() }
            });
            await CompleteDefaultTurnAsync(process, "thread-timeout-default", "turn-timeout-default");
            await process.ServerLifetime;
        }, automaticDefaults: false);
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var pending = runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("default", Model: "model-a"), timeout: timeout);
        var error = await Assert.ThrowsAsync<TimeoutException>(() => pending.WaitAsync(timeout + TimeSpan.FromSeconds(10)));
        if (IsExecutionSetupTimeout(error, includeDiscovery: false)) return false;
        Assert.Contains("default reasoning discovery", error.Message, StringComparison.Ordinal);
        return true;
    });

    // A request timeout is the discovery's when the budget has elapsed, or is within one coarse timer tick of it
    // (a request timer may fire that early by Stopwatch); earlier, it is the request's own.
    [Fact]
    public void ARequestTimeoutWithinOneTimerTickOfTheDiscoveryBudgetIsTheDiscoveryTimeout()
    {
        var budget = TimeSpan.FromSeconds(1);
        var tolerance = CodexAppServerRuntime.DiscoveryTimerTolerance;
        Assert.True(CodexAppServerRuntime.DiscoveryBudgetElapsed(budget + TimeSpan.FromMilliseconds(600), budget));
        Assert.True(CodexAppServerRuntime.DiscoveryBudgetElapsed(budget, budget));
        Assert.True(CodexAppServerRuntime.DiscoveryBudgetElapsed(budget - TimeSpan.FromTicks(1), budget));
        Assert.True(CodexAppServerRuntime.DiscoveryBudgetElapsed(budget - tolerance, budget));
        Assert.False(CodexAppServerRuntime.DiscoveryBudgetElapsed(budget - tolerance - TimeSpan.FromTicks(1), budget));
        Assert.False(CodexAppServerRuntime.DiscoveryBudgetElapsed(TimeSpan.FromMilliseconds(400), budget));
    }

    [Fact]
    public void NativeConfigDtoKeepsOnlyItsOptionalReasoningPolicy()
    {
        var omitted = JsonSerializer.Deserialize<CodexAppServerProtocol.ConfigReadResponse>("{\"config\":{}}")!;
        Assert.Null(omitted.Config.ModelReasoningEffort);
        var value = JsonSerializer.Deserialize<CodexAppServerProtocol.ConfigReadResponse>(
            "{\"config\":{\"model_reasoning_effort\":\"ultra\",\"ignored_private_field\":\"fixture-private\"}}")!;
        Assert.Equal("ultra", value.Config.ModelReasoningEffort);
        var serialized = JsonSerializer.Serialize(value);
        Assert.DoesNotContain("fixture-private", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("ignored_private_field", serialized, StringComparison.Ordinal);
    }

    private static Task CompleteDefaultTurnAsync(FakeProcess process, string threadId, string turnId) =>
        process.WriteServerMessageAsync(new
        {
            method = "turn/completed",
            @params = new
            {
                threadId,
                turn = new { id = turnId, status = "completed", items = Array.Empty<object>() }
            }
        });
}

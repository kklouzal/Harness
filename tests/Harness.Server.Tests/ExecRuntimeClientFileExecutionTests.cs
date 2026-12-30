using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ExecRuntimeClientFileExecutionTests
{
    private static readonly Guid Instance = Guid.Parse("dc2d62a0-d1da-4f8a-80c2-071c341c39ca");
    private static readonly Guid Execution = Guid.Parse("e4c627f1-2061-4e9e-ae12-7d6aa9f17be4");
    private static readonly ExecFileFence Fence = new(Instance, 7);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"closed\":null}")]
    [InlineData("{\"closed\":\"0\",\"foregroundClosed\":0,\"foregroundSettlementConfirmed\":true}")]
    [InlineData("{\"closed\":-1}")]
    [InlineData("{\"closed\":2147483647}")]
    public async Task InteractiveCleanupRejectsMissingOrInvalidReceiptWithoutReplay(string reply)
    {
        foreach (var closeAll in new[] { false, true })
        {
            using var fixture = new RuntimeFixture(request => JsonResponse(
                request.Method == HttpMethod.Get ? "{}" : CleanupProtocolReply(reply)));
            await Assert.ThrowsAsync<JsonException>(() => closeAll
                ? fixture.Client.CloseAllInteractiveSessionsAsync(CancellationToken.None)
                : fixture.Client.CloseInteractiveSessionsAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None));
            Assert.Equal(1, fixture.Handler.Requests.Count(request => request.Method == HttpMethod.Post));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(ExecInteractiveTool.MaxTotalSessions)]
    public async Task InteractiveCleanupAcceptsExplicitBoundedReceipt(int count)
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(
            request.Method == HttpMethod.Get ? "{}" : CleanupProtocolReply($"{{\"closed\":{count},\"foregroundClosed\":0,\"foregroundSettlementConfirmed\":true}}")));
        await fixture.Client.CloseAllInteractiveSessionsAsync(CancellationToken.None);
        await fixture.Client.CloseInteractiveSessionsAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(2, fixture.Handler.Requests.Count(request => request.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task InteractiveCleanupBoundsTheResponseBeforeReadingAnInjectedClientsFullBody()
    {
        var reply = CleanupProtocolReply("{\"closed\":0,\"foregroundClosed\":0,\"foregroundSettlementConfirmed\":true}");
        var oversized = reply[..^1] + new string(' ', 3 * ExecRuntimeClient.MaximumRuntimeResponseBytes) + "}";
        using var stream = new ObservedReadStream(Encoding.UTF8.GetBytes(oversized));
        using var fixture = new RuntimeFixture((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) }),
            responseBufferSize: 4 * ExecRuntimeClient.MaximumRuntimeResponseBytes);

        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Client.CloseAllInteractiveSessionsAsync(default));
        Assert.Equal(HttpMethod.Post, Assert.Single(fixture.Handler.Requests).Method);
        Assert.True(stream.Disposed);
        Assert.InRange(stream.BytesRead, ExecRuntimeClient.MaximumRuntimeResponseBytes, stream.Bytes.Length - 1);
    }

    [Theory]
    [InlineData("{\"closed\":0}")]
    [InlineData("{\"closed\":0,\"foregroundClosed\":0}")]
    [InlineData("{\"closed\":0,\"foregroundClosed\":0,\"foregroundSettlementConfirmed\":false}")]
    [InlineData("{\"closed\":0,\"foregroundClosed\":-1,\"foregroundSettlementConfirmed\":true}")]
    [InlineData("{\"closed\":0,\"foregroundClosed\":0,\"foregroundSettlementConfirmed\":false,\"ForegroundSettlementConfirmed\":true}")]
    [InlineData("{\"closed\":-1,\"Closed\":0,\"foregroundClosed\":0,\"foregroundSettlementConfirmed\":true}")]
    public async Task OldOrUnconfirmedCleanupResponseIsNotForegroundSettlement(string reply)
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Method == HttpMethod.Get ? "{}" : CleanupProtocolReply(reply)));
        await Assert.ThrowsAsync<JsonException>(() => fixture.Client.CloseAllInteractiveSessionsAsync(default));
        Assert.Equal(1, fixture.Handler.Requests.Count(request => request.Method == HttpMethod.Post));
    }

    private static string CleanupProtocolReply(string json) => json == "{}"
        ? "{\"controlProtocolVersion\":4}" : "{\"controlProtocolVersion\":4," + json[1..];

    [Fact]
    public async Task ManagedScopeCleanupMissingRecoveryIsNarrowAvailabilityFailureWithoutEffects()
    {
        using var fixture = new RuntimeFixture(_ => throw new Xunit.Sdk.XunitException("No request should be sent."));
        await Assert.ThrowsAsync<PlaywrightCleanupUnavailableException>(() =>
            fixture.Client.ClosePlaywrightSessionsAsync(Execution, null, BrowserCatalog(), default));
        Assert.Empty(fixture.Handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedScopeCleanupSeparatesUnavailableTransportFromMalformedProof(bool malformed)
    {
        using var fixture = new RuntimeFixture(request => request.Path switch
        {
            "/v1/file-executions/state" => JsonResponse(State()),
            "/v1/file-executions/reset" => JsonResponse(Proof(Fence with { Generation = 8 })),
            "/health/live" => JsonResponse("{}"),
            "/v2/playwright/close" => malformed ? JsonResponse("{}")
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("unavailable") },
            _ => throw new Xunit.Sdk.XunitException("Unexpected scope cleanup route")
        });
        await fixture.Client.RecoverFileExecutionsAsync(default);
        if (malformed)
            await Assert.ThrowsAsync<JsonException>(() => fixture.Client.ClosePlaywrightSessionsAsync(Execution, Instance, BrowserCatalog(), default));
        else
            await Assert.ThrowsAsync<PlaywrightCleanupUnavailableException>(() => fixture.Client.ClosePlaywrightSessionsAsync(Execution, Instance, BrowserCatalog(), default));
        Assert.Single(fixture.Handler.Requests, request => request.Path == "/v2/playwright/close");
    }

    private static PlaywrightOwnershipCatalog BrowserCatalog() => new(Fence with { Generation = 8 },
        [new(Execution, Instance, "", 1, 0, Open: true, HasNativeOwner: true, Preparing: false,
            HasActiveOperations: false, HasUnsettledAction: false, CleanupInProgress: false,
            HasOperationalFailure: false, SettlementConfirmed: false, ResourcesRetired: false)]);

    [Theory]
    [InlineData("\\ud800", false)]
    [InlineData("\\udc00", false)]
    [InlineData("\\ud800", true)]
    [InlineData("\\udc00", true)]
    public async Task ManagedOwnershipClassifiesRawEscapedUnpairedPropertyNamesAsJsonErrors(string escaped, bool nested)
    {
        // Keep the literal escape on the wire. JsonNode/string serialization
        // could repair it before the deferred JsonProperty.Name decoder runs.
        var valid = JsonSerializer.Serialize(BrowserCatalog(), JsonSerializerOptions.Web);
        var name = "\"" + escaped + "\":0,";
        var malformed = nested ? valid.Replace("\"agentId\":", name + "\"agentId\":", StringComparison.Ordinal)
            : "{" + name + valid[1..];
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path switch
        {
            "/v1/file-executions/state" => State(),
            "/v1/file-executions/reset" => Proof(Fence with { Generation = 8 }),
            "/health/live" => "{}",
            "/v2/playwright/owners" => malformed,
            _ => throw new Xunit.Sdk.XunitException("Malformed ownership must never issue cleanup.")
        }));
        await fixture.Client.RecoverFileExecutionsAsync(default);
        await Assert.ThrowsAsync<JsonException>(() => fixture.Client.GetPlaywrightOwnershipAsync(default));
        Assert.Single(fixture.Handler.Requests, request => request.Path == "/v2/playwright/owners");
        Assert.DoesNotContain(fixture.Handler.Requests, request => request.Path == "/v2/playwright/close");
    }

    [Theory]
    [InlineData("missing-protocol")]
    [InlineData("missing-fence")]
    [InlineData("missing-owners")]
    [InlineData("missing-state")]
    [InlineData("unknown-field")]
    [InlineData("unknown-owner-field")]
    [InlineData("null-owners")]
    [InlineData("null-owner")]
    [InlineData("too-many")]
    [InlineData("duplicate-key")]
    [InlineData("duplicate-slot")]
    [InlineData("wrong-fence")]
    [InlineData("wrong-version")]
    [InlineData("empty-agent")]
    [InlineData("zero-slot")]
    [InlineData("long-session")]
    [InlineData("bad-session")]
    [InlineData("false-absence")]
    public async Task ManagedOwnershipRejectsMalformedOrUnboundedCatalogueBeforeAnyCleanup(string malformed)
    {
        var json = JsonSerializer.SerializeToNode(BrowserCatalog(), JsonSerializerOptions.Web)!.AsObject();
        var owners = json["owners"]!.AsArray();
        var owner = owners[0]!.AsObject();
        switch (malformed)
        {
            case "missing-protocol": json.Remove("controlProtocolVersion"); break;
            case "missing-fence": json.Remove("fence"); break;
            case "missing-owners": json.Remove("owners"); break;
            case "missing-state": owner.Remove("preparing"); break;
            case "unknown-field": json["unknown"] = true; break;
            case "unknown-owner-field": owner["unknown"] = true; break;
            case "null-owners": json["owners"] = null; break;
            case "null-owner": owners[0] = null; break;
            case "too-many": for (var count = 1; count < 9; count++) owners.Add(owner.DeepClone()); break;
            case "duplicate-key":
                var duplicateKey = owner.DeepClone().AsObject(); duplicateKey["slotId"] = 2; owners.Add(duplicateKey); break;
            case "duplicate-slot":
                var duplicateSlot = owner.DeepClone().AsObject(); duplicateSlot["conversationId"] = Guid.NewGuid(); owners.Add(duplicateSlot); break;
            case "wrong-fence": json["fence"]!["generation"] = 9; break;
            case "wrong-version": json["controlProtocolVersion"] = 0; break;
            case "empty-agent": owner["agentId"] = Guid.Empty; break;
            case "zero-slot": owner["slotId"] = 0; break;
            case "long-session": owner["session"] = new string('s', PlaywrightPageTool.MaxSessionLength + 1); break;
            case "bad-session": owner["session"] = "-unsupported"; break;
            case "false-absence": owner["hasNativeOwner"] = false; owner["settlementConfirmed"] = true; break;
            default: throw new Xunit.Sdk.XunitException("Unknown catalogue fixture case.");
        }
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path switch
        {
            "/v1/file-executions/state" => State(),
            "/v1/file-executions/reset" => Proof(Fence with { Generation = 8 }),
            "/health/live" => "{}",
            "/v2/playwright/owners" => json.ToJsonString(),
            _ => throw new Xunit.Sdk.XunitException("Malformed ownership must never issue cleanup.")
        }));
        await fixture.Client.RecoverFileExecutionsAsync(default);
        await Assert.ThrowsAsync<JsonException>(() => fixture.Client.GetPlaywrightOwnershipAsync(default));
        Assert.Single(fixture.Handler.Requests, request => request.Path == "/v2/playwright/owners");
        Assert.DoesNotContain(fixture.Handler.Requests, request => request.Path == "/v2/playwright/close");
    }

    [Theory]
    [InlineData("{\"settlementConfirmed\":true,\"resourcesRetired\":true,\"ownersObserved\":1,\"controlProtocolVersion\":4}")]
    [InlineData("{\"settlementConfirmed\":true,\"resourcesRetired\":true,\"ownersObserved\":1,\"controlAdmitted\":false,\"controlProtocolVersion\":4}")]
    [InlineData("{\"settlementConfirmed\":true,\"resourcesRetired\":true,\"ownersObserved\":0,\"controlAdmitted\":true,\"controlProtocolVersion\":4}")]
    public async Task ManagedCleanupRequiresExplicitAdmissionAndTheCapturedOwnerCount(string reply)
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path switch
        {
            "/v1/file-executions/state" => State(),
            "/v1/file-executions/reset" => Proof(Fence with { Generation = 8 }),
            "/health/live" => "{}",
            "/v2/playwright/close" => reply,
            _ => throw new Xunit.Sdk.XunitException("Unexpected scope cleanup route.")
        }));
        await fixture.Client.RecoverFileExecutionsAsync(default);
        await Assert.ThrowsAsync<JsonException>(() => fixture.Client.ClosePlaywrightSessionsAsync(
            Execution, Instance, BrowserCatalog(), default));
        Assert.Single(fixture.Handler.Requests, request => request.Path == "/v2/playwright/close");
    }

    [Fact]
    public async Task ManagedOwnershipIsDeepReadonlyAndEmptyScopesNeverIssueClose()
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path switch
        {
            "/v1/file-executions/state" => State(),
            "/v1/file-executions/reset" => Proof(Fence with { Generation = 8 }),
            "/health/live" => "{}",
            "/v2/playwright/owners" => JsonSerializer.Serialize(BrowserCatalog(), JsonSerializerOptions.Web),
            _ => throw new Xunit.Sdk.XunitException("Empty ownership scope must never issue cleanup.")
        }));
        await fixture.Client.RecoverFileExecutionsAsync(default);
        var captured = await fixture.Client.GetPlaywrightOwnershipAsync(default);
        var mutableView = Assert.IsAssignableFrom<IList<PlaywrightOwnershipSlot>>(captured.Owners);
        Assert.Throws<NotSupportedException>(() => mutableView.Clear());
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Client.ClosePlaywrightSessionsAsync(
            Execution, Guid.NewGuid(), captured, default));
        var obsolete = captured with { Fence = captured.Fence with { Generation = 9 } };
        await Assert.ThrowsAsync<JsonException>(() => fixture.Client.ClosePlaywrightSessionsAsync(
            Execution, Instance, obsolete, default));
        Assert.DoesNotContain(fixture.Handler.Requests, request => request.Path == "/v2/playwright/close");
    }

    [Fact]
    public async Task CleanupReobservesOnlyExplicitPendingAndNeverTreatsItAsProof()
    {
        var observations = 0;
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Method == HttpMethod.Get ? "{}"
            : JsonSerializer.Serialize(new InteractiveCloseResponse(0, 0, ++observations > 1,
                PendingLiveOwner: observations == 1), JsonSerializerOptions.Web)));
        await fixture.Client.CloseInteractiveSessionsAsync(Guid.NewGuid(), Guid.NewGuid(), default);
        Assert.Equal(2, observations);
        Assert.All(fixture.Handler.Requests.Where(request => request.Method == HttpMethod.Post), request =>
        {
            Assert.Equal("/v1/interactive", request.Path);
            using var json = JsonDocument.Parse(request.Body!);
            Assert.Equal("close_run", json.RootElement.GetProperty("action").GetString());
        });
    }

    [Fact]
    public async Task CleanupRejectsAnOlderRuntimeWithoutBrowserActionProofProtocol()
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Method == HttpMethod.Get ? "{}"
            : "{\"closed\":0,\"foregroundClosed\":0,\"foregroundSettlementConfirmed\":true}"));
        await Assert.ThrowsAsync<JsonException>(() => fixture.Client.CloseAllInteractiveSessionsAsync(default));
        Assert.Single(fixture.Handler.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task InteractiveStartUsesTheCurrentRecoveredRuntimeFence()
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path switch
        {
            "/v1/file-executions/state" => State(),
            "/v1/file-executions/reset" => Proof(Fence with { Generation = 8 }),
            "/health/live" => "{}",
            "/v1/interactive" => "{}",
            _ => throw new Xunit.Sdk.XunitException("Unexpected interactive route")
        }));
        await fixture.Client.RecoverFileExecutionsAsync(default);
        var agent = Guid.NewGuid();
        var run = Guid.NewGuid();
        await fixture.Client.ExecuteInteractiveAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, agent), run,
            new ExecInteractiveTool.Arguments("start", "fixture", null, null, null, false, 0, null, null),
            1, default);
        var request = Assert.Single(fixture.Handler.Requests, request => request.Path == "/v1/interactive");
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal(agent, body.RootElement.GetProperty("agentId").GetGuid());
        Assert.Equal(run, body.RootElement.GetProperty("runId").GetGuid());
        Assert.Equal(Instance, body.RootElement.GetProperty("fileFence").GetProperty("runtimeInstanceId").GetGuid());
        Assert.Equal(8, body.RootElement.GetProperty("fileFence").GetProperty("generation").GetInt64());
    }

    [Fact]
    public async Task InteractiveStartBeforeRecoverySendsNoRequest()
    {
        using var fixture = new RuntimeFixture(_ => throw new Xunit.Sdk.XunitException("No request was authorized."));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Client.ExecuteInteractiveAsync(
            ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), Guid.NewGuid(),
            new ExecInteractiveTool.Arguments("start", "must not run", null, null, null, false, 0, null, null),
            1, default));
        Assert.Contains("no command was sent", failure.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Handler.Requests);
    }

    [Fact]
    public async Task ForegroundUsesRunScopeAndCurrentFenceAndRequiresProtectedReceipt()
    {
        var scope = Guid.NewGuid();
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path switch
        {
            "/v1/file-executions/state" => State(),
            "/v1/file-executions/reset" => Proof(Fence with { Generation = 8 }),
            "/health/live" => "{}",
            "/v1/execute" => JsonSerializer.Serialize(new ExecTool.ExecResult("succeeded", "ok", "", 0, null,
                ProcessSettlementConfirmed: true, Fence: Fence with { Generation = 8 }, ExecutionId: Execution), JsonSerializerOptions.Web),
            _ => throw new Xunit.Sdk.XunitException("Unexpected foreground route")
        }));
        await fixture.Client.RecoverFileExecutionsAsync(default);
        var result = await fixture.Client.ExecuteAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), scope, "echo fixture", TimeSpan.FromSeconds(1), Execution, default);
        Assert.True(result.ProcessSettlementConfirmed);
        Assert.Equal("ok", result.Stdout);
        var request = Assert.Single(fixture.Handler.Requests, request => request.Path == "/v1/execute");
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal(scope, body.RootElement.GetProperty("runId").GetGuid());
        Assert.Equal(8, body.RootElement.GetProperty("fileFence").GetProperty("generation").GetInt64());
    }

    [Theory]
    [InlineData(ForegroundExecutionScope.ClosedCommandError)]
    [InlineData(ForegroundExecutionScope.BusyCommandError)]
    [InlineData(ForegroundExecutionScope.ExhaustedCommandError)]
    [InlineData(ForegroundExecutionScope.LateCommandError)]
    public async Task AnExplicitRejectionConfirmsNoCommandWasDispatched(string error)
    {
        using var fixture = new RuntimeFixture(request => request.Path switch
        {
            "/v1/file-executions/state" => JsonResponse(State()),
            "/v1/file-executions/reset" => JsonResponse(Proof(Fence with { Generation = 8 })),
            "/health/live" => JsonResponse("{}"),
            "/v1/execute" => new(HttpStatusCode.Conflict)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { error }))
            },
            _ => throw new Xunit.Sdk.XunitException("Unexpected runtime route")
        });
        await fixture.Client.RecoverFileExecutionsAsync(default);
        var failure = await Assert.ThrowsAsync<ForegroundDispatchRejectedException>(() => fixture.Client.ExecuteAsync(
            ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), Guid.NewGuid(), "true", TimeSpan.FromSeconds(1), Execution, default));
        Assert.Equal(error, failure.Message);
        Assert.Single(fixture.Handler.Requests, request => request.Path == "/v1/execute");
    }

    [Fact]
    public async Task DisposedRuntimeFailsBeforeSendingTheCommand()
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path switch
        {
            "/v1/file-executions/state" => State(),
            "/v1/file-executions/reset" => Proof(Fence with { Generation = 8 }),
            "/health/live" => "{}",
            _ => throw new Xunit.Sdk.XunitException("Unexpected runtime route")
        }));
        await fixture.Client.RecoverFileExecutionsAsync(default);
        fixture.Client.Dispose();
        var failure = await Assert.ThrowsAsync<ForegroundSettlementException>(() => fixture.Client.ExecuteAsync(
            ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), Guid.NewGuid(), "true", TimeSpan.FromSeconds(1), Execution, default));
        Assert.Contains("before this command could be sent", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Handler.Requests, request => request.Path == "/v1/execute");
    }

    [Theory]
    [InlineData("unconfirmed")]
    [InlineData("missing_confirmation")]
    [InlineData("wrong_execution")]
    [InlineData("wrong_generation")]
    [InlineData("numeric_string")]
    [InlineData("lost_response")]
    [InlineData("duplicate_confirmation")]
    public async Task UncertainForegroundAcknowledgementStopsRunWithoutReplaying(string failure)
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(new ExecTool.ExecResult("succeeded", "ok", "", 0, null,
            ProcessSettlementConfirmed: true, Fence: Fence with { Generation = 8 }, ExecutionId: Execution), JsonSerializerOptions.Web))!.AsObject();
        switch (failure)
        {
            case "unconfirmed": json["processSettlementConfirmed"] = false; break;
            case "missing_confirmation": json.Remove("processSettlementConfirmed"); break;
            case "wrong_execution": json["executionId"] = Guid.NewGuid().ToString(); break;
            case "wrong_generation": json["fence"]!["generation"] = 7; break;
            case "numeric_string": json["exitCode"] = "0"; break;
            case "duplicate_confirmation":
                json["processSettlementConfirmed"] = false;
                json["ProcessSettlementConfirmed"] = true;
                break;
        }
        using var fixture = new RuntimeFixture(request => request.Path switch
        {
            "/v1/file-executions/state" => JsonResponse(State()),
            "/v1/file-executions/reset" => JsonResponse(Proof(Fence with { Generation = 8 })),
            "/health/live" => JsonResponse("{}"),
            "/v1/execute" => failure == "lost_response" ? throw new HttpRequestException("owned fixture lost response") : JsonResponse(json.ToJsonString()),
            _ => throw new Xunit.Sdk.XunitException("Unexpected foreground route")
        });
        await fixture.Client.RecoverFileExecutionsAsync(default);
        await Assert.ThrowsAsync<ForegroundSettlementException>(() => fixture.Client.ExecuteAsync(
            ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), Guid.NewGuid(), "echo fixture", TimeSpan.FromSeconds(1), Execution, default));
        Assert.Equal(1, fixture.Handler.Requests.Count(request => request.Path == "/v1/execute"));
    }

    [Fact]
    public async Task RecoveryPublishesOnlyMatchingConfirmedGenerationAndNeverExecutesCommands()
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path switch
        {
            "/v1/file-executions/state" => State(),
            "/v1/file-executions/reset" => Proof(Fence with { Generation = 8 }),
            _ => throw new Xunit.Sdk.XunitException("Unexpected runtime route.")
        }));
        Assert.Null(fixture.Client.FileExecutionFence);
        var result = await fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None);
        Assert.True(result.SettlementConfirmed);
        Assert.Equal(Fence with { Generation = 8 }, fixture.Client.FileExecutionFence);
        Assert.Equal(new[] { "/v1/file-executions/state", "/v1/file-executions/reset" }, fixture.Handler.Requests.Select(request => request.Path));
        var reset = fixture.Handler.Requests[1];
        Assert.Equal(HttpMethod.Post, reset.Method);
        using var document = JsonDocument.Parse(reset.Body!);
        Assert.Equal(Instance, document.RootElement.GetProperty("fence").GetProperty("runtimeInstanceId").GetGuid());
        Assert.Equal(7, document.RootElement.GetProperty("fence").GetProperty("generation").GetInt64());
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public async Task AlreadyResettingStateCanJoinCurrentGenerationOrRetryNextGeneration(long generation)
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path == "/v1/file-executions/state"
            ? State(resetting: true) : Proof(Fence with { Generation = generation })));
        var result = await fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None);
        Assert.True(result.SettlementConfirmed);
        Assert.Equal(Fence with { Generation = generation }, fixture.Client.FileExecutionFence);
        Assert.Equal(1, fixture.Handler.Requests.Count(request => request.Method == HttpMethod.Post));
    }

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(1, 1, 1)]
    [InlineData(32, 65_536, 65_536)]
    [InlineData(TrackedFileExecutionRegistry.MaximumOccupied, 65_536, 65_536)]
    public async Task ValidStateCounterBoundsRemainRecoverable(int occupied, int retained, int capacity)
    {
        var state = JsonSerializer.Serialize(new ExecFileRuntimeState(Fence, false, occupied, retained, capacity), JsonSerializerOptions.Web);
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path == "/v1/file-executions/state"
            ? state : Proof(Fence with { Generation = 8 })));
        Assert.True((await fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None)).SettlementConfirmed);
        Assert.Equal(Fence with { Generation = 8 }, fixture.Client.FileExecutionFence);
    }

    [Fact]
    public async Task InitialZeroGenerationIsAValidRuntimeEpoch()
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path == "/v1/file-executions/state"
            ? State(generation: 0) : Proof(Fence with { Generation = 1 })));
        Assert.True((await fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None)).SettlementConfirmed);
        Assert.Equal(Fence with { Generation = 1 }, fixture.Client.FileExecutionFence);
    }

    [Fact]
    public async Task UnconfirmedRecoveryCannotPublishFenceOrAutomaticallyRetryMutation()
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path == "/v1/file-executions/state"
            ? State() : Proof(Fence with { Generation = 8 }, confirmed: false)));
        var result = await fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None);
        Assert.False(result.SettlementConfirmed);
        Assert.Null(fixture.Client.FileExecutionFence);
        Assert.Equal(2, fixture.Handler.Requests.Count);
        Assert.Equal(1, fixture.Handler.Requests.Count(request => request.Method == HttpMethod.Post));
    }

    // A generation is admitted only after it proved its identity over its socket, and nothing restarts its
    // components, so a refusal means it ended: recovery fails at once with no retry and no reset.
    [Fact]
    public async Task ARefusedRecoveryStateReadFailsAtOnceWithoutRetryOrReset()
    {
        using var fixture = new RuntimeFixture(_ => throw new HttpRequestException("Controlled fixture refusal."));
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None).WaitAsync(Deadline));
        Assert.Null(fixture.Client.FileExecutionFence);
        var request = Assert.Single(fixture.Handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/v1/file-executions/state", request.Path);
    }

    // Each control call is its own request, with no liveness poll before it (the shared sidecar's restart wait,
    // which against an ended generation only delayed the failure by 10 seconds).
    [Theory]
    [InlineData("list")]
    [InlineData("browser")]
    [InlineData("foreground")]
    public async Task ControlCallsSendOneRequestAndFailAtOnceWhenTheRuntimeIsGone(string operation)
    {
        var gone = false;
        using var fixture = new RuntimeFixture(request => gone ? throw new HttpRequestException("Controlled fixture refusal.")
            : request.Path switch
            {
                "/v1/file-executions/state" => JsonResponse(State()),
                "/v1/file-executions/reset" => JsonResponse(Proof(Fence with { Generation = 8 })),
                _ => JsonResponse(request.Path == "/v1/interactive" ? "[]" : "{}")
            });
        await fixture.Client.RecoverFileExecutionsAsync(default);
        fixture.Handler.Requests.Clear();
        if (operation == "list")
        {
            Assert.Empty(await fixture.Client.ListInteractiveSessionsAsync(Execution, Instance, default));
            Assert.Equal("/v1/interactive", Assert.Single(fixture.Handler.Requests).Path);
            fixture.Handler.Requests.Clear();
        }
        gone = true;
        Task call = operation switch
        {
            "list" => fixture.Client.ListInteractiveSessionsAsync(Execution, Instance, default),
            "browser" => fixture.Client.ExecutePlaywrightAsync(Execution, Instance, Execution, PlaywrightArguments(), default),
            _ => fixture.Client.ExecuteAsync(ExecRootDescriptor.Agent(Guid.NewGuid(), Execution), Instance, "true", TimeSpan.FromSeconds(1), Guid.NewGuid(), default)
        };
        var failure = await Record.ExceptionAsync(() => call.WaitAsync(Deadline));
        Assert.True(failure is HttpRequestException or ForegroundSettlementException { InnerException: HttpRequestException },
            failure?.ToString() ?? "The call succeeded against an ended runtime.");
        Assert.Equal(HttpMethod.Post, Assert.Single(fixture.Handler.Requests).Method);
    }

    private static PlaywrightPageTool.Arguments PlaywrightArguments()
    {
        Assert.True(PlaywrightPageTool.TryParseArguments("{\"action\":\"status\"}", out var arguments, out var error), error);
        return arguments!;
    }

    [Theory]
    [InlineData("null")]
    [InlineData("null_fence")]
    [InlineData("empty_instance")]
    [InlineData("negative_generation")]
    [InlineData("exhausted_generation")]
    [InlineData("fractional_generation")]
    [InlineData("string_generation")]
    [InlineData("missing_occupied")]
    [InlineData("missing_resetting")]
    [InlineData("negative_occupied")]
    [InlineData("too_many_occupied")]
    [InlineData("occupied_above_retained")]
    [InlineData("negative_retained")]
    [InlineData("retained_above_capacity")]
    [InlineData("zero_capacity")]
    [InlineData("oversized_capacity")]
    [InlineData("duplicate_state")]
    [InlineData("duplicate_fence")]
    [InlineData("malformed_json")]
    public async Task InvalidStateFailsClosedBeforeResetMutation(string failure)
    {
        using var fixture = new RuntimeFixture(_ => JsonResponse(InvalidState(failure)));
        await Assert.ThrowsAnyAsync<JsonException>(() => fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None));
        Assert.Null(fixture.Client.FileExecutionFence);
        var request = Assert.Single(fixture.Handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/v1/file-executions/state", request.Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizedStateIsBoundedAndCannotCauseResetEvenWithoutContentLength(bool knownLength)
    {
        using var stream = new ObservedReadStream(Encoding.UTF8.GetBytes(State().TrimEnd('}') + ",\"untrustedPadding\":\"" + new string('x', 262_144) + "\"}"));
        using var fixture = new RuntimeFixture(_ => knownLength
            ? JsonResponse(Encoding.UTF8.GetString(stream.Bytes))
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        var failure = await Record.ExceptionAsync(() => fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None));
        Assert.True(failure is JsonException or HttpRequestException, failure?.GetType().Name ?? "Oversized state was accepted.");
        Assert.Null(fixture.Client.FileExecutionFence);
        Assert.Single(fixture.Handler.Requests);
        if (!knownLength)
        {
            Assert.True(stream.Disposed);
            Assert.Equal(ExecRuntimeClient.MaximumFileControlResponseBytes + 1, stream.BytesRead);
        }
    }

    [Theory]
    [InlineData("invalid_utf8")]
    [InlineData("excessive_depth")]
    public async Task InvalidEncodingAndNestingFailBeforeResetMutation(string failure)
    {
        var content = failure == "invalid_utf8" ? new byte[] { 0x7b, 0xc3, 0x28, 0x7d }
            : Encoding.UTF8.GetBytes(State().TrimEnd('}') + ",\"extension\":" + new string('[', 9) + "0" + new string(']', 9) + "}");
        using var fixture = new RuntimeFixture(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(content)
        });
        await Assert.ThrowsAnyAsync<JsonException>(() => fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None));
        Assert.Single(fixture.Handler.Requests);
        Assert.Null(fixture.Client.FileExecutionFence);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("null_fence")]
    [InlineData("wrong_instance")]
    [InlineData("same_generation")]
    [InlineData("skipped_generation")]
    [InlineData("negative_generation")]
    [InlineData("missing_confirmation")]
    [InlineData("null_confirmation")]
    [InlineData("unexpected_execution")]
    [InlineData("duplicate_confirmation")]
    [InlineData("duplicate_fence")]
    public async Task InvalidResetProofCannotPublishLocalAdmissionOrReplayReset(string failure)
    {
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path == "/v1/file-executions/state"
            ? State() : InvalidProof(failure, cancellation: false)));
        await Assert.ThrowsAnyAsync<JsonException>(() => fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None));
        Assert.Null(fixture.Client.FileExecutionFence);
        Assert.Equal(2, fixture.Handler.Requests.Count);
        Assert.Equal(1, fixture.Handler.Requests.Count(request => request.Method == HttpMethod.Post));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("null_fence")]
    [InlineData("wrong_instance")]
    [InlineData("wrong_generation")]
    [InlineData("wrong_execution")]
    [InlineData("missing_execution")]
    [InlineData("missing_confirmation")]
    [InlineData("null_confirmation")]
    [InlineData("duplicate_confirmation")]
    [InlineData("duplicate_fence")]
    public async Task InvalidCancellationProofCannotClaimJoinOrReplayCancellation(string failure)
    {
        using var fixture = new RuntimeFixture(_ => JsonResponse(InvalidProof(failure, cancellation: true)));
        await Assert.ThrowsAnyAsync<JsonException>(() => fixture.Client.CancelFileExecutionAsync(Fence, Execution, CancellationToken.None));
        var request = Assert.Single(fixture.Handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/v1/file-executions/cancel", request.Path);
        Assert.Null(fixture.Client.FileExecutionFence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationReturnsOnlyExplicitMatchingSettlementAndDoesNotAlterGeneration(bool confirmed)
    {
        using var fixture = new RuntimeFixture(_ => JsonResponse(Proof(Fence, confirmed, Execution)));
        var result = await fixture.Client.CancelFileExecutionAsync(Fence, Execution, CancellationToken.None);
        Assert.Equal(confirmed, result.SettlementConfirmed);
        Assert.Equal(Fence, result.Fence);
        Assert.Equal(Execution, result.ExecutionId);
        Assert.Null(fixture.Client.FileExecutionFence);
        var request = Assert.Single(fixture.Handler.Requests);
        using var document = JsonDocument.Parse(request.Body!);
        Assert.Equal(Execution, document.RootElement.GetProperty("executionId").GetGuid());
        Assert.Equal(Instance, document.RootElement.GetProperty("fence").GetProperty("runtimeInstanceId").GetGuid());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRecoveryClearsPreviouslyPublishedFence(bool malformed)
    {
        var resetNumber = 0;
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path == "/v1/file-executions/state"
            ? State(generation: resetNumber == 0 ? 7 : 8)
            : ++resetNumber == 1 ? Proof(Fence with { Generation = 8 })
            : malformed ? "null" : Proof(Fence with { Generation = 9 }, confirmed: false)));
        Assert.True((await fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None)).SettlementConfirmed);
        Assert.NotNull(fixture.Client.FileExecutionFence);
        if (malformed)
            await Assert.ThrowsAnyAsync<JsonException>(() => fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None));
        else
            Assert.False((await fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None)).SettlementConfirmed);
        Assert.Null(fixture.Client.FileExecutionFence);
        Assert.Equal(2, fixture.Handler.Requests.Count(request => request.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task LostResetResponseHasAmbiguousOutcomeAndMustNotBeReplayed()
    {
        using var fixture = new RuntimeFixture(request => request.Path == "/v1/file-executions/state"
            ? JsonResponse(State()) : throw new HttpRequestException("Fixture connection lost after reset admission."));
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None));
        Assert.Null(fixture.Client.FileExecutionFence);
        Assert.Equal(1, fixture.Handler.Requests.Count(request => request.Path == "/v1/file-executions/reset"));
    }

    [Theory]
    [InlineData("state")]
    [InlineData("reset")]
    [InlineData("cancel")]
    [InlineData("execute")]
    public async Task ControlHttpFailureDoesNotReadRemoteBodyOrReplayMutation(string operation)
    {
        using var body = new ObservedReadStream(Encoding.UTF8.GetBytes("private remote body " + new string('x', 16_384)));
        using var fixture = new RuntimeFixture(request => operation == "reset" && request.Path == "/v1/file-executions/state"
            ? JsonResponse(State()) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StreamContent(body)
            });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => operation switch
        {
            "state" or "reset" => fixture.Client.RecoverFileExecutionsAsync(CancellationToken.None),
            "cancel" => fixture.Client.CancelFileExecutionAsync(Fence, Execution, CancellationToken.None),
            _ => fixture.Client.ExecuteBackgroundAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), Execution, Fence, "fixture-command", "stdout.log", "stderr.log", null, CancellationToken.None)
        });
        Assert.DoesNotContain("private remote body", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, body.BytesRead);
        Assert.True(body.Disposed);
        Assert.Null(fixture.Client.FileExecutionFence);
        Assert.Equal(operation == "reset" ? 2 : 1, fixture.Handler.Requests.Count);
        Assert.InRange(fixture.Handler.Requests.Count(request => request.Method == HttpMethod.Post), 0, 1);
    }

    [Theory]
    [InlineData("succeeded", 0, true, true)]
    [InlineData("failed", 1, true, true)]
    [InlineData("cancelled", null, false, false)]
    [InlineData("timed_out", null, true, true)]
    [InlineData("execution_failed", null, true, true)]
    [InlineData("succeeded", 0, false, false)]
    public async Task BackgroundResultKeepsExplicitSettlementAndDrainWithoutReplayingCommand(
        string status, int? exitCode, bool settled, bool drained)
    {
        using var fixture = new RuntimeFixture(_ => JsonResponse(ExecutionResult(status, exitCode, settled, drained)));
        var result = await fixture.Client.ExecuteBackgroundAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), Execution, Fence,
            "fixture-command", "stdout.log", "stderr.log", TimeSpan.FromMilliseconds(501), CancellationToken.None);
        Assert.Equal(status, result.Status);
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(settled, result.ProcessSettlementConfirmed);
        Assert.Equal(drained, result.OutputDrainConfirmed);
        Assert.Equal(Fence, result.Fence);
        Assert.Equal(Execution, result.ExecutionId);
        var request = Assert.Single(fixture.Handler.Requests);
        Assert.Equal("/v1/execute", request.Path);
        using var document = JsonDocument.Parse(request.Body!);
        Assert.Equal(Execution, document.RootElement.GetProperty("executionId").GetGuid());
        Assert.Equal(1, document.RootElement.GetProperty("timeoutSeconds").GetInt32());
        Assert.Equal(Instance, document.RootElement.GetProperty("fileFence").GetProperty("runtimeInstanceId").GetGuid());
        Assert.Null(fixture.Client.FileExecutionFence);
    }

    [Theory]
    [InlineData("wrong_execution")]
    [InlineData("wrong_fence")]
    [InlineData("negative_stdout")]
    [InlineData("negative_stderr")]
    [InlineData("unknown_status")]
    [InlineData("wrong_exit")]
    [InlineData("missing_settlement")]
    [InlineData("null_settlement")]
    [InlineData("missing_drain")]
    [InlineData("duplicate_status")]
    public async Task MalformedBackgroundResultDoesNotClaimSettlementOrReplayCommand(string failure)
    {
        var value = ExecutionResult("succeeded", 0, true, true);
        var result = (JsonObject)JsonNode.Parse(value)!;
        switch (failure)
        {
            case "wrong_execution": result["executionId"] = Guid.NewGuid().ToString(); break;
            case "wrong_fence": ((JsonObject)result["fence"]!)["generation"] = 8; break;
            case "negative_stdout": result["stdoutBytes"] = -1; break;
            case "negative_stderr": result["stderrBytes"] = -1; break;
            case "unknown_status": result["status"] = "pending"; break;
            case "wrong_exit": result["exitCode"] = 1; break;
            case "missing_settlement": result.Remove("processSettlementConfirmed"); break;
            case "null_settlement": result["processSettlementConfirmed"] = null; break;
            case "missing_drain": result.Remove("outputDrainConfirmed"); break;
            case "duplicate_status": value = value.TrimEnd('}') + ",\"Status\":\"succeeded\"}"; break;
        }
        using var fixture = new RuntimeFixture(_ => JsonResponse(failure == "duplicate_status" ? value : result.ToJsonString()));
        await Assert.ThrowsAnyAsync<JsonException>(() => fixture.Client.ExecuteBackgroundAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), Execution, Fence,
            "fixture-command", "stdout.log", "stderr.log", null, CancellationToken.None));
        Assert.Single(fixture.Handler.Requests);
        Assert.Null(fixture.Client.FileExecutionFence);
    }

    [Fact]
    public async Task CallerCancellationDuringStateReadDoesNotProceedToReset()
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new RuntimeFixture(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new Xunit.Sdk.XunitException("Canceled state read continued.");
        });
        var recovery = fixture.Client.RecoverFileExecutionsAsync(cancellation.Token);
        await entered.Task.WaitAsync(Deadline);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery);
        Assert.Single(fixture.Handler.Requests);
        Assert.Null(fixture.Client.FileExecutionFence);
    }

    [Fact]
    public async Task RequestsAreNumberedAsIssuedWithinTheRecoveredGeneration()
    {
        var generation = 7L;
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path switch
        {
            "/v1/file-executions/state" => State(generation: generation),
            "/v1/file-executions/reset" => Proof(Fence with { Generation = ++generation }),
            "/v1/file-executions/cancel" => Proof(Fence with { Generation = generation }, executionId: Execution),
            "/v1/interactive" => CleanupProtocolReply("{\"closed\":0,\"foregroundClosed\":0,\"foregroundSettlementConfirmed\":true}"),
            _ => throw new Xunit.Sdk.XunitException("Unexpected runtime route")
        }));
        // Before a generation is confirmed there is nothing to order.
        await fixture.Client.CloseAllInteractiveSessionsAsync(default);
        for (var recovery = 0; recovery < 2; recovery++)
        {
            await fixture.Client.RecoverFileExecutionsAsync(default);
            await fixture.Client.CancelFileExecutionAsync(fixture.Client.FileExecutionFence!, Execution, default);
            await fixture.Client.CloseInteractiveSessionsAsync(Guid.NewGuid(), Guid.NewGuid(), default);
        }
        Assert.Equal([null, null, "8/1", "8/2", null, "9/3", "9/4"],
            fixture.Handler.Requests.Where(request => request.Method == HttpMethod.Post).Select(request => request.Number));
    }

    private static ExecFileMoveRequest MoveOf(ExecFileFence fence) => new(fence, Execution, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 3_600);

    [Theory]
    [InlineData(ExecFileMoveResult.Moved, null)]
    [InlineData(ExecFileMoveResult.NotRunning, null)]
    [InlineData(ExecFileMoveResult.Refused, "No room.")]
    public async Task AMoveIsNumberedLikeEveryOtherRequestAndReturnsTheRuntimesAnswer(string outcome, string? error)
    {
        var current = Fence with { Generation = 8 };
        using var fixture = new RuntimeFixture(request => JsonResponse(request.Path switch
        {
            "/v1/file-executions/state" => State(),
            "/v1/file-executions/reset" => Proof(current),
            "/v1/file-executions/move" => JsonSerializer.Serialize(new ExecFileMoveResult(current, Execution, outcome, error), JsonSerializerOptions.Web),
            _ => throw new Xunit.Sdk.XunitException("Unexpected runtime route")
        }));
        await fixture.Client.RecoverFileExecutionsAsync(default);
        var move = MoveOf(current);
        Assert.Equal(new(current, Execution, outcome, error), await fixture.Client.MoveToBackgroundAsync(move, default));
        var sent = Assert.Single(fixture.Handler.Requests, request => request.Path == "/v1/file-executions/move");
        Assert.Equal((HttpMethod.Post, "8/1"), (sent.Method, sent.Number));
        Assert.Equal(move, JsonSerializer.Deserialize<ExecFileMoveRequest>(sent.Body!, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task ARuntimeOfThePreviousReleaseHasNoMoveAndIsAskedOnce()
    {
        using var fixture = new RuntimeFixture(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Null(await fixture.Client.MoveToBackgroundAsync(MoveOf(Fence), default));
        Assert.Single(fixture.Handler.Requests);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("execution")]
    [InlineData("outcome")]
    [InlineData("empty")]
    public async Task AMoveAcceptsOnlyAnAnswerAboutItsOwnExecution(string wrong)
    {
        var reply = wrong == "empty" ? "{}" : JsonSerializer.Serialize(new ExecFileMoveResult(
            wrong == "generation" ? Fence with { Generation = 8 } : Fence, wrong == "execution" ? Guid.NewGuid() : Execution,
            wrong == "outcome" ? "done" : ExecFileMoveResult.Moved), JsonSerializerOptions.Web);
        using var fixture = new RuntimeFixture(_ => JsonResponse(reply));
        await Assert.ThrowsAsync<JsonException>(() => fixture.Client.MoveToBackgroundAsync(MoveOf(Fence), default));
    }

    [Fact]
    public async Task TheRegistryFillIsReadWithoutTouchingTheGeneration()
    {
        var state = State();
        using var fixture = new RuntimeFixture(_ => JsonResponse(state));
        Assert.Equal(new ExecFileRuntimeState(Fence, false, 0, 0, 65_536), await fixture.Client.GetFileExecutionStateAsync(default));
        state = InvalidState("negative_generation");
        await Assert.ThrowsAsync<JsonException>(() => fixture.Client.GetFileExecutionStateAsync(default));
        Assert.All(fixture.Handler.Requests, request => Assert.Equal((HttpMethod.Get, "/v1/file-executions/state"), (request.Method, request.Path)));
        Assert.Null(fixture.Client.FileExecutionFence);
    }

    private static string State(bool resetting = false, long generation = 7) => JsonSerializer.Serialize(
        new ExecFileRuntimeState(new(Instance, generation), resetting, 0, 0, 65_536), JsonSerializerOptions.Web);

    private static string Proof(ExecFileFence fence, bool confirmed = true, Guid? executionId = null) => JsonSerializer.Serialize(
        new ExecFileControlResult(fence, confirmed, executionId), JsonSerializerOptions.Web);

    private static string ExecutionResult(string status, int? exitCode, bool settled, bool drained) => JsonSerializer.Serialize(
        new ExecFileResult(status, exitCode, null, 11, 2, settled, Fence, Execution, drained), JsonSerializerOptions.Web);

    private static string InvalidState(string failure)
    {
        if (failure == "null") return "null";
        if (failure == "malformed_json") return "{";
        var state = (JsonObject)JsonNode.Parse(State())!;
        var fence = (JsonObject)state["fence"]!;
        switch (failure)
        {
            case "null_fence": state["fence"] = null; break;
            case "empty_instance": fence["runtimeInstanceId"] = Guid.Empty.ToString(); break;
            case "negative_generation": fence["generation"] = -1; break;
            case "exhausted_generation": fence["generation"] = long.MaxValue; break;
            case "fractional_generation": fence["generation"] = 7.1; break;
            case "string_generation": fence["generation"] = "7"; break;
            case "missing_occupied": state.Remove("occupied"); break;
            case "missing_resetting": state.Remove("resetting"); break;
            case "negative_occupied": state["occupied"] = -1; break;
            case "too_many_occupied":
                state["occupied"] = TrackedFileExecutionRegistry.MaximumOccupied + 1;
                state["retained"] = TrackedFileExecutionRegistry.MaximumOccupied + 1; break;
            case "occupied_above_retained": state["occupied"] = 1; break;
            case "negative_retained": state["retained"] = -1; break;
            case "retained_above_capacity": state["retained"] = 65_537; break;
            case "zero_capacity": state["capacity"] = 0; break;
            case "oversized_capacity": state["capacity"] = 65_537; break;
            case "duplicate_state": return State().TrimEnd('}') + ",\"occupied\":0}";
            case "duplicate_fence": return State().Replace("\"generation\":7", "\"generation\":7,\"Generation\":7", StringComparison.Ordinal);
            default: throw new ArgumentOutOfRangeException(nameof(failure));
        }
        return state.ToJsonString();
    }

    private static string InvalidProof(string failure, bool cancellation)
    {
        if (failure == "null") return "null";
        var value = Proof(Fence with { Generation = cancellation ? 7 : 8 }, executionId: cancellation ? Execution : null);
        var proof = (JsonObject)JsonNode.Parse(value)!;
        var fence = (JsonObject)proof["fence"]!;
        switch (failure)
        {
            case "null_fence": proof["fence"] = null; break;
            case "wrong_instance": fence["runtimeInstanceId"] = Guid.NewGuid().ToString(); break;
            case "same_generation": fence["generation"] = 7; break;
            case "skipped_generation": fence["generation"] = 9; break;
            case "wrong_generation": fence["generation"] = 8; break;
            case "negative_generation": fence["generation"] = -1; break;
            case "missing_confirmation": proof.Remove("settlementConfirmed"); break;
            case "null_confirmation": proof["settlementConfirmed"] = null; break;
            case "unexpected_execution": proof["executionId"] = Execution.ToString(); break;
            case "wrong_execution": proof["executionId"] = Guid.NewGuid().ToString(); break;
            case "missing_execution": proof.Remove("executionId"); break;
            case "duplicate_confirmation": return value.TrimEnd('}') + ",\"settlementConfirmed\":true}";
            case "duplicate_fence":
                return value.Replace("\"generation\":" + (cancellation ? "7" : "8"),
                "\"generation\":" + (cancellation ? "7" : "8") + ",\"Generation\":7", StringComparison.Ordinal);
            default: throw new ArgumentOutOfRangeException(nameof(failure));
        }
        return proof.ToJsonString();
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class RuntimeFixture : IDisposable
    {
        private readonly string _tokenPath;
        internal readonly RecordingHandler Handler;
        internal readonly ExecRuntimeClient Client;

        internal RuntimeFixture(Func<RecordedRequest, HttpResponseMessage> send)
            : this((request, _) => Task.FromResult(send(request))) { }

        internal RuntimeFixture(Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> send,
            TimeProvider? clock = null, int responseBufferSize = ExecRuntimeClient.MaximumRuntimeResponseBytes)
        {
            _tokenPath = Path.GetTempFileName();
            File.WriteAllText(_tokenPath, new string('t', 32)); // Owned non-secret fixture token only.
            Handler = new(send);
            Client = new(new HttpClient(Handler)
            {
                BaseAddress = new Uri("http://fixture-runtime.invalid/"),
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = responseBufferSize
            }, _tokenPath, clock);
        }

        public void Dispose()
        {
            Client.Dispose();
            File.Delete(_tokenPath);
        }
    }

    private sealed record RecordedRequest(HttpMethod Method, string Path, string? Body, string? Number = null);

    private sealed class RecordingHandler(Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal readonly List<RecordedRequest> Requests = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(new string('t', 32), request.Headers.Authorization?.Parameter);
            var recorded = new RecordedRequest(request.Method, request.RequestUri!.AbsolutePath,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(token),
                request.Headers.TryGetValues(ExecRequestNumber.Header, out var numbers) ? Assert.Single(numbers) : null);
            Requests.Add(recorded);
            return await send(recorded, token);
        }
    }

    private sealed class ObservedReadStream(byte[] bytes) : Stream
    {
        private int _offset;
        internal byte[] Bytes => bytes;
        internal int BytesRead { get; private set; }
        internal bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, bytes.Length - _offset);
            bytes.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            BytesRead += count;
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

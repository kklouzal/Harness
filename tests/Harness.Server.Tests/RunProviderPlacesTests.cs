using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Each model server has its own places for runs (RunProviderPlaces): a full one never holds up another, and one that reports
/// how many requests it serves at once gets that many runs.
/// </summary>
public sealed class RunProviderPlacesTests
{
    private const string TensorFoldUrl = "http://tensorfold.invalid/";
    private const string LlamaUrl = "http://llama.invalid/";
    private const string VllmUrl = "http://vllm.invalid/";

    [Fact]
    public async Task AServerThatReportsItsLanesGetsThatManyRunsAndHoldsUpNoOther()
    {
        var server = new Servers { Lanes = 6 };
        var (places, wake) = server.Places();
        var big = Provider(ProviderTypes.TensorFold, TensorFoldUrl + "v1/");
        var held = Take(places, big, 4);
        // The number is read only once it matters, and never waited for.
        Assert.Empty(server.Http.Paths);
        Assert.Equal(RunRoom.None, places.RoomFor(big, Token));
        Assert.True(await wake.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(RunRoom.Any, places.RoomFor(big, Token));
        held.AddRange(Take(places, big, 2));
        Assert.Equal(RunRoom.None, places.RoomFor(big, Token));
        // Another provider entry for the same server shares its places; another server has its own.
        Assert.Equal(RunRoom.None, places.RoomFor(Provider(ProviderTypes.TensorFold, TensorFoldUrl), Token));
        Assert.Equal(RunRoom.Any, places.RoomFor(Provider(ProviderTypes.LlamaCpp, LlamaUrl), Token));
        Assert.Equal(RunRoom.Any, places.RoomFor(Provider(ProviderTypes.Codex, null), Token));
        held[0].Dispose();
        held[0].Dispose(); // A place is given back once.
        Assert.Equal(RunRoom.Any, places.RoomFor(big, Token));
        held.AddRange(Take(places, big, 1));
        Assert.Equal(RunRoom.None, places.RoomFor(big, Token));
        Assert.Single(server.Http.Paths);
    }

    [Fact]
    public async Task AServerThatReportsFewerOrNothingKeepsTheDefaultNumber()
    {
        var server = new Servers { Slots = 1 };
        var (places, _) = server.Places();
        foreach (var provider in new[] { Provider(ProviderTypes.LlamaCpp, LlamaUrl), Provider(ProviderTypes.Vllm, VllmUrl),
                     Provider(ProviderTypes.Codex, null) })
        {
            Take(places, provider, RunProviderPlaces.DefaultPerProvider - 1);
            Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
            Take(places, provider, 1);
            Assert.Equal(RunRoom.None, places.RoomFor(provider, Token));
            await places.SettleAsync();
            Assert.Equal(RunRoom.None, places.RoomFor(provider, Token));
        }
        Assert.Equal(["/props", "/metrics"], server.Http.Paths);
    }

    [Fact]
    public async Task LlamaCppSlotsCountAsTensorFoldLanesDo()
    {
        var (places, _) = new Servers { Slots = 5 }.Places();
        var provider = Provider(ProviderTypes.LlamaCpp, LlamaUrl);
        Take(places, provider, 4);
        places.RoomFor(provider, Token);
        await places.SettleAsync();
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
        Take(places, provider, 1);
        Assert.Equal(RunRoom.None, places.RoomFor(provider, Token));
    }

    [Fact]
    public async Task SubagentsFillAServerButOtherRunsStillStart()
    {
        var (places, _) = new Servers { Lanes = 6 }.Places();
        var provider = Provider(ProviderTypes.TensorFold, TensorFoldUrl);
        Take(places, provider, 4, subagent: true);
        places.RoomFor(provider, Token);
        await places.SettleAsync();
        Take(places, provider, 2, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));
        Take(places, provider, 3);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));
        Take(places, provider, 1);
        Assert.Equal(RunRoom.None, places.RoomFor(provider, Token));
    }

    [Fact]
    public async Task AFullMemoryHoldsSubagentsBackAndASilentServerKeepsItsNumber()
    {
        var server = new Servers { Lanes = 8, HeldForMemory = true };
        var (places, _) = server.Places();
        var provider = Provider(ProviderTypes.TensorFold, TensorFoldUrl);
        Take(places, provider, 4, subagent: true);
        places.RoomFor(provider, Token);
        await places.SettleAsync();
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));

        server.HeldForMemory = false;
        await RereadAsync();
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));

        server.Lanes = null; // It no longer answers.
        await RereadAsync();
        Take(places, provider, 3, subagent: true);
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
        Take(places, provider, 1, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));

        async Task RereadAsync()
        {
            server.Clock.Advance(RunProviderPlaces.ReadingLifetime);
            places.RoomFor(provider, Token);
            await places.SettleAsync();
        }
    }

    [Fact]
    public async Task OneServerNeverTakesTheInstallationsLastPlaces()
    {
        var (places, _) = new Servers { Lanes = 64 }.Places(("RunWorker:MaxConcurrency", "16"));
        var provider = Provider(ProviderTypes.TensorFold, TensorFoldUrl);
        Take(places, provider, 4);
        places.RoomFor(provider, Token);
        await places.SettleAsync();
        // Subagents stop two places earlier, so a lead whose team fills the server still goes on.
        Take(places, provider, 7, subagent: true);
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
        Take(places, provider, 1, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));
        Take(places, provider, 2);
        Assert.Equal(RunRoom.None, places.RoomFor(provider, Token));
        Assert.Equal(RunRoom.Any, places.RoomFor(Provider(ProviderTypes.LlamaCpp, LlamaUrl), Token));
    }

    [Fact]
    public void AStatedNumberReplacesTheReportedOneAndNeedsNoReading()
    {
        var server = new Servers { Slots = 32 };
        var (places, _) = server.Places();
        var provider = Provider(ProviderTypes.LlamaCpp, LlamaUrl);
        Take(places, provider, 10, subagent: true);
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token, stated: 11));
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token, stated: 10));
        // As many other runs as ever start beside a full team, or as many as the server takes when that is fewer.
        Take(places, provider, 3);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token, stated: 10));
        Take(places, provider, 1);
        Assert.Equal(RunRoom.None, places.RoomFor(provider, Token, stated: 10));
        var small = Provider(ProviderTypes.Codex, null);
        Take(places, small, 2, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(small, Token, stated: 2));
        Take(places, small, 2);
        Assert.Equal(RunRoom.None, places.RoomFor(small, Token, stated: 2));
        Assert.Empty(server.Http.Paths);
    }

    [Fact]
    public void ANativeAccountsProvidersShareItsPlacesAndClaudeCodeStaysWithinItsMemory()
    {
        var (places, _) = new Servers().Places();
        var (owner, other) = (Guid.NewGuid(), Guid.NewGuid());
        Take(places, Provider(ProviderTypes.ClaudeCode, null, owner), 4, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(Provider(ProviderTypes.ClaudeCode, null, owner), Token));
        Assert.Equal(RunRoom.Any, places.RoomFor(Provider(ProviderTypes.Codex, null, owner), Token));
        Assert.Equal(RunRoom.Any, places.RoomFor(Provider(ProviderTypes.ClaudeCode, null, other), Token));
        // A larger number cannot be saved; one that is there all the same does not count.
        var claude = Provider(ProviderTypes.ClaudeCode, null, owner);
        Take(places, claude, ClaudeCodeSettings.MaximumRequestsAtOnce - 4, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(claude, Token, stated: 64));
        Take(places, claude, ClaudeCodeSettings.MaximumSessions - ClaudeCodeSettings.MaximumRequestsAtOnce);
        Assert.Equal(RunRoom.None, places.RoomFor(claude, Token, stated: 64));
    }

    [Fact]
    public async Task VllmGetsMoreRunsOnlyWhileNothingWaitsForIt()
    {
        var server = new Servers { Vllm = (4, 0) };
        var (places, wake) = server.Places();
        var provider = Provider(ProviderTypes.Vllm, VllmUrl);
        Take(places, provider, 4, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));
        Assert.True(await wake.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
        Take(places, provider, 4, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));

        server.Vllm = (6, 2); // Two of the eight wait: it has enough.
        await RereadAsync();
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));
        server.Vllm = (8, 0);
        await RereadAsync();
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
        Take(places, provider, 4, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));

        async Task RereadAsync()
        {
            server.Clock.Advance(RunProviderPlaces.ReadingLifetime);
            places.RoomFor(provider, Token);
            await places.SettleAsync();
        }
    }

    [Fact]
    public async Task VllmsGaugesAreSummedOverItsEngines()
    {
        var text = """
            # HELP vllm:num_requests_running Number of requests in model execution batches.
            # TYPE vllm:num_requests_running gauge
            vllm:num_requests_running{engine="0",model_name="a} b"} 3.0
            vllm:num_requests_running{engine="1",model_name="a} b"} 2.0
            vllm:num_requests_waiting{engine="0",model_name="a} b"} 1.0 1700000000000
            vllm:num_requests_waiting{engine="1",model_name="a} b"} 0.0
            vllm:num_requests_waiting_by_reason{engine="0",reason="capacity"} 7.0
            """;
        var status = System.Net.HttpStatusCode.OK;
        var reader = new VllmLoadReader(new TensorFoldServerStatsTests.Handler(_ => new(status) { Content = new StringContent(text) }));
        var provider = Provider(ProviderTypes.Vllm, VllmUrl);
        Assert.Equal(new VllmLoad(5, 1), await reader.ReadAsync(provider, Token));
        text = "vllm:num_requests_running 3\n"; // Half an answer is none.
        Assert.Null(await reader.ReadAsync(provider, Token));
        status = System.Net.HttpStatusCode.NotFound;
        Assert.Null(await reader.ReadAsync(provider, Token));
        status = System.Net.HttpStatusCode.InternalServerError;
        await Assert.ThrowsAsync<HttpRequestException>(() => reader.ReadAsync(provider, Token));
    }

    [Fact]
    public async Task ARateLimitLetsRunsTakeTurnsAndGrowsByOneForEachAnswer()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var (places, _) = new Servers().Places(clock);
        var provider = Provider(ProviderTypes.Vllm, VllmUrl);
        var team = Take(places, provider, 8, subagent: true);
        var calls = new List<RunProviderPlaces.Place.Call>();
        foreach (var member in team) calls.Add(await EnterAsync(member));
        // The server keeps three of eight and refuses the others.
        for (var index = 7; index >= 3; index--) await RefuseAsync(calls[index], TimeSpan.FromSeconds(10));
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token, stated: 16));

        // Nothing is sent before the Retry-After has passed, and then only as many as the server let through.
        var waiting = team.Skip(3).Select(member => member.EnterAsync(Token).AsTask()).ToArray();
        var lead = places.Take(provider, subagent: false).EnterAsync(Token).AsTask();
        await AcceptAsync(calls[0]);
        await Task.Delay(50, Token);
        Assert.DoesNotContain(waiting.Append(lead), call => call.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(10));
        var leadCall = await lead.WaitAsync(TimeSpan.FromSeconds(10), Token); // The lead goes first.
        await Task.Delay(50, Token);
        Assert.DoesNotContain(waiting, call => call.IsCompleted); // Three requests again.

        // One place for each that ends, in turn; no more than the limit let through until a minute is over.
        await AcceptAsync(leadCall);
        await AcceptAsync(await NextAsync(0));
        await AcceptAsync(await NextAsync(1));
        await Task.Delay(50, Token);
        Assert.Equal(3, waiting.Count(call => call.IsCompleted));
        clock.Advance(RunProviderPlaces.CeilingLifetime);
        await AcceptAsync(await NextAsync(2)); // Its place and one more.
        await NextAsync(3);
        await NextAsync(4);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token, stated: 16));

        async Task<RunProviderPlaces.Place.Call> NextAsync(int index) => await waiting[index].WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    // A request above the account's limit is refused each time. While others are served that looks like waiting for a turn,
    // which must end all the same.
    [Fact]
    public async Task ARequestThatIsRefusedAgainAndAgainStopsWaitingForItsTurn()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var (places, _) = new Servers().Places(clock);
        var provider = Provider(ProviderTypes.Vllm, VllmUrl);
        var (large, small) = (places.Take(provider, subagent: false), places.Take(provider, subagent: false));
        async Task<bool> RefusedAsync()
        {
            var call = await EnterAsync(large);
            await RefuseAsync(call, retryAfter: null);
            clock.Advance(ProviderTransientRetry.MaxBackoff);
            await AcceptAsync(await EnterAsync(small));
            return call.Contended;
        }
        Assert.False(await RefusedAsync());
        for (var refusal = 0; refusal < RunProviderPlaces.MaximumContendedRefusals; refusal++) Assert.True(await RefusedAsync());
        Assert.False(await RefusedAsync());
        Assert.False(await RefusedAsync());
        await AcceptAsync(await EnterAsync(large)); // An answer begins the count again.
        Assert.False(await RefusedAsync());
        Assert.True(await RefusedAsync());
    }

    [Fact]
    public async Task OnePersonsRequestGoesBeforeATeamsAndAnOldLimitIsForgotten()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var (places, _) = new Servers().Places(clock);
        var provider = Provider(ProviderTypes.LlamaCpp, LlamaUrl);
        var team = Take(places, provider, 2, subagent: true);
        var people = Take(places, provider, 2);
        await RefuseAsync(await EnterAsync(people[0]), retryAfter: null);
        clock.Advance(ProviderTransientRetry.BaseDelay);
        var first = await EnterAsync(people[0]);
        var member = team[0].EnterAsync(Token).AsTask();
        var person = people[1].EnterAsync(Token).AsTask();
        await Task.Delay(50, Token);
        Assert.False(member.IsCompleted || person.IsCompleted);
        first.Dispose();
        var second = await person.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.False(member.IsCompleted);
        second.Dispose();
        (await member.WaitAsync(TimeSpan.FromSeconds(10), Token)).Dispose();
        foreach (var place in team.Concat(people)) place.Dispose();
        Take(places, provider, 3, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));
        clock.Advance(RunProviderPlaces.LimitLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
    }

    // llama.cpp serves what waits for a slot in the order it came, so a team's requests there would all go before a person's.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(4, 4)]
    [InlineData(null, 6)]
    public async Task ATeamSendsASmallServerNoMoreThanItsFreeSlotsTake(int? slots, int sent)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var (places, _) = new Servers { Slots = slots }.Places(clock);
        var provider = Provider(ProviderTypes.LlamaCpp, LlamaUrl);
        var team = Take(places, provider, 6, subagent: true).Select(member => member.EnterAsync(Token).AsTask()).ToArray();
        await EventuallyAsync(sent);
        var person = await EnterAsync(places.Take(provider, subagent: false)); // Never held back.
        if (slots is null) return;
        // One answer: the next slot is the person's, except of two, where the team keeps its own.
        await AcceptAsync(await team.First(call => call.IsCompleted));
        await EventuallyAsync(slots == 2 ? 2 : sent);
        await AcceptAsync(person);
        await EventuallyAsync(slots == 2 ? 2 : sent + 1);

        async Task EventuallyAsync(int count)
        {
            for (var tries = 0; tries < 500 && team.Count(call => call.IsCompleted) < count; tries++) await Task.Delay(10, Token);
            await Task.Delay(50, Token);
            Assert.Equal(count, team.Count(call => call.IsCompletedSuccessfully));
        }
    }

    // The fault: a memory, skill or feedback job went to llama.cpp whatever ran there, so a person's next request stood behind it.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(4, 4)]
    [InlineData(null, 6)]
    public async Task ABackgroundJobTakesOnlyAFreeSlotOfASmallServer(int? slots, int requests)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var (places, _) = new Servers { Slots = slots }.Places(clock);
        var gate = Gate(clock, null, places);
        var provider = Provider(ProviderTypes.LlamaCpp, LlamaUrl);
        var team = new List<RunProviderPlaces.Place.Call>();
        foreach (var member in Take(places, provider, requests, subagent: true))
        {
            Assert.True(await AdmitAsync(BackgroundProviderWorkload.MemoryCuration));
            team.Add(await EnterAsync(member));
        }
        Assert.Equal(slots is null, await AdmitAsync(BackgroundProviderWorkload.MemoryCuration));
        if (slots is null) return;
        // One job goes after ten minutes all the same.
        var waited = TimeSpan.Zero;
        for (; !await AdmitAsync(BackgroundProviderWorkload.MemoryCuration); waited += BackgroundProviderLoadGate.RecheckDelay)
            clock.Advance(BackgroundProviderLoadGate.RecheckDelay);
        Assert.Equal(BackgroundProviderLoadGate.MaximumDeferral, waited);

        // A free slot, which the job's request then holds against another job and the team, but not against a person.
        await AcceptAsync(team[0]);
        Assert.True(await AdmitAsync(BackgroundProviderWorkload.SkillLearning));
        var request = gate.BeginRequest(provider)!;
        Assert.False(await AdmitAsync(BackgroundProviderWorkload.FeedbackCuration));
        var next = places.Take(provider, subagent: true).EnterAsync(Token).AsTask();
        await AcceptAsync(await EnterAsync(places.Take(provider, subagent: false)));
        Assert.False(next.IsCompleted);
        request.Dispose();
        request.Dispose();
        var answered = await next.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.False(await AdmitAsync(BackgroundProviderWorkload.FeedbackCuration));
        await AcceptAsync(answered);
        Assert.True(await AdmitAsync(BackgroundProviderWorkload.FeedbackCuration));

        // A person's request leaves a job no slot only where people and jobs share them.
        for (var call = 1; call < team.Count; call++) await AcceptAsync(team[call]);
        foreach (var person in Take(places, provider, requests)) await EnterAsync(person);
        Assert.Equal(slots == 2, await AdmitAsync(BackgroundProviderWorkload.FeedbackCuration));

        Task<bool> AdmitAsync(BackgroundProviderWorkload workload) => gate.TryAdmitAsync(provider, workload, Token);
    }

    [Fact]
    public async Task AProviderThatIsDownStartsNoSubagentAndGetsNoRequest()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var outages = new ProviderOutageTracker(new ProviderOutageTests.ScriptedProbe(), new ProviderOutageTests.RecordingOutageStore(),
            NullLogger<ProviderOutageTracker>.Instance, clock);
        var (places, _) = new Servers().Places(clock, outages);
        var provider = Provider(ProviderTypes.Vllm, VllmUrl);
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
        var place = places.Take(provider, subagent: true);
        await outages.ReportAsync(provider, Guid.NewGuid(), new(ProviderTransientRetry.FailureKind.Connection, null, null), Token);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));
        Assert.Equal(provider.Id, (await Assert.ThrowsAsync<ProviderHeldException>(() => place.EnterAsync(Token).AsTask())).Outage!.ProviderId);
        // Another entry for the same server has an outage of its own, and a longer wait than a run stays active for pauses it.
        var second = Provider(ProviderTypes.Vllm, VllmUrl);
        var other = places.Take(second, subagent: false);
        await RefuseAsync(await EnterAsync(other), ProviderTransientRetry.MaxRetryAfter + TimeSpan.FromSeconds(1));
        Assert.Equal(ProviderTransientRetry.MaxRetryAfter + TimeSpan.FromSeconds(1),
            (await Assert.ThrowsAsync<ProviderHeldException>(() => other.EnterAsync(Token).AsTask())).Failure!.RetryAfter);
    }

    // The fault: a memory or skill job that was refused for the rate opened an outage, so every conversation on a server that
    // served them stopped for half a minute, over and over.
    [Fact]
    public async Task ABackgroundRequestRefusedForTheRateHoldsBackOnlyBackgroundWork()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var outages = new ProviderOutageTracker(new ProviderOutageTests.ScriptedProbe(), new ProviderOutageTests.RecordingOutageStore(),
            NullLogger<ProviderOutageTracker>.Instance, clock);
        var (places, _) = new Servers().Places(clock, outages);
        var gate = Gate(clock, outages, places);
        var provider = Provider(ProviderTypes.Vllm, VllmUrl);
        var person = places.Take(provider, subagent: false);
        Assert.True(await AdmitAsync());
        Assert.True(await RefusedAsync(null));
        Assert.False(outages.IsDown(provider.Id));
        await AcceptAsync(await EnterAsync(person));
        // A minute, then two for a refusal soon after, side by side counted once; else for as long as the server says.
        await HeldForAsync(RunProviderPlaces.NativeLimitDelay);
        Assert.True(await RefusedAsync(null));
        Assert.True(await RefusedAsync(null));
        await HeldForAsync(2 * RunProviderPlaces.NativeLimitDelay);
        Assert.True(await RefusedAsync(TimeSpan.FromMinutes(20)));
        await AcceptAsync(await EnterAsync(person));
        await HeldForAsync(TimeSpan.FromMinutes(20));
        // Long after the last one it starts over.
        clock.Advance(ProviderOutageSchedule.RecoveryGrace + TimeSpan.FromSeconds(1));
        Assert.True(await RefusedAsync(null));
        await HeldForAsync(RunProviderPlaces.NativeLimitDelay);
        // What a person's request learned holds for background work too, and a server that fails is still down for all.
        await RefuseAsync(await EnterAsync(person), TimeSpan.FromSeconds(50));
        await HeldForAsync(TimeSpan.FromSeconds(50), admitted: false);
        Assert.True(await gate.DeferForOutageAsync(provider, Guid.NewGuid(), new ProviderTransientCompletionException(503), Token));
        Assert.True(outages.IsDown(provider.Id));

        Task<bool> AdmitAsync() => gate.TryAdmitAsync(provider, BackgroundProviderWorkload.MemoryCuration, Token);
        // A full TensorFold queue answers 503 and says when to come back.
        Task<bool> RefusedAsync(TimeSpan? retryAfter) => gate.DeferForOutageAsync(provider, Guid.NewGuid(),
            new ProviderTransientCompletionException(retryAfter is null ? 429 : 503, retryAfter), Token);
        async Task HeldForAsync(TimeSpan wait, bool admitted = true)
        {
            Assert.False(await AdmitAsync());
            clock.Advance(wait - TimeSpan.FromSeconds(1));
            Assert.False(await AdmitAsync());
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(admitted, await AdmitAsync()); // After a person's refusal the runs take turns first.
        }
    }

    // As with TensorFold's own load: background work waits, and one job goes after ten minutes.
    [Fact]
    public async Task BackgroundWorkLeavesAFullOrRateLimitedServerToItsRuns()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var (places, _) = new Servers().Places(clock);
        var gate = Gate(clock, null, places);
        var provider = Provider(ProviderTypes.Vllm, VllmUrl);
        var runs = Take(places, provider, 2);
        places.RoomFor(provider, Token, stated: 2);
        var (first, second) = (await EnterAsync(runs[0]), await EnterAsync(runs[1]));
        Assert.False(await AdmitAsync());
        first.Dispose();
        Assert.True(await AdmitAsync());
        await RefuseAsync(second, ProviderTransientRetry.BaseDelay);
        clock.Advance(ProviderTransientRetry.BaseDelay);
        second = await EnterAsync(runs[1]);
        var waited = TimeSpan.Zero;
        for (; !await AdmitAsync(); waited += BackgroundProviderLoadGate.RecheckDelay) clock.Advance(BackgroundProviderLoadGate.RecheckDelay);
        Assert.Equal(BackgroundProviderLoadGate.MaximumDeferral, waited);
        Assert.False(await AdmitAsync());
        second.Dispose();
        foreach (var run in runs) run.Dispose();
        clock.Advance(RunProviderPlaces.LimitLifetime + TimeSpan.FromSeconds(1));
        Assert.True(await AdmitAsync());

        Task<bool> AdmitAsync() => gate.TryAdmitAsync(provider, BackgroundProviderWorkload.SkillLearning, Token);
    }

    internal static BackgroundProviderLoadGate Gate(TimeProvider clock, ProviderOutageTracker? outages, RunProviderPlaces places) =>
        new(new TensorFoldServerStatsReader(new Servers().Http, NullLogger<TensorFoldServerStatsReader>.Instance, clock),
            NullLogger<BackgroundProviderLoadGate>.Instance, clock, outages, places);

    // A native turn is one request to Harness and is not repeated, so it is never held back; its account's subagents are.
    [Fact]
    public async Task ANativeAccountsLimitStopsNewSubagentsUntilItResets()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var (places, _) = new Servers().Places(clock);
        var provider = Provider(ProviderTypes.Codex, null, Guid.NewGuid());
        var team = Take(places, provider, 4, subagent: true);
        var turn = await EnterAsync(team[0]);
        var failure = new CodexAppServerProtocolException("Limit reached.", new NativeRateLimitException("Limit reached.", TimeSpan.FromMinutes(5)));
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => RunProviderPlaces.Place.Call.ObserveAsync(turn, Task.FromException<int>(failure)));
        turn.Dispose();
        foreach (var place in team) place.Dispose();
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
        var one = places.Take(provider, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token)); // One at a time until it answers.
        var call = await EnterAsync(one);
        await AcceptAsync(call);
        clock.Advance(RunProviderPlaces.CeilingLifetime);
        await AcceptAsync(await EnterAsync(one));
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
    }

    private static async Task<RunProviderPlaces.Place.Call> EnterAsync(RunProviderPlaces.Place place) =>
        await place.EnterAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token);

    private static async Task RefuseAsync(RunProviderPlaces.Place.Call call, TimeSpan? retryAfter)
    {
        await Assert.ThrowsAsync<ProviderHttpStatusException>(() => RunProviderPlaces.Place.Call.ObserveAsync(call,
            Task.FromException<int>(new ProviderHttpStatusException("Too many requests.", 429, retryAfter))));
        call.Dispose();
    }

    private static async Task AcceptAsync(RunProviderPlaces.Place.Call call)
    {
        Assert.Equal(1, await RunProviderPlaces.Place.Call.ObserveAsync(call, Task.FromResult(1)));
        call.Dispose();
    }

    [Theory]
    [InlineData(null, 64, 4)]
    [InlineData("12", 12, 12)]
    public void TheLimitsAreConfigurable(string? value, int maximum, int perProvider)
    {
        var configuration = Configuration(("RunWorker:MaxConcurrency", value), ("RunWorker:ConcurrencyPerProvider", value));
        Assert.Equal(maximum, RunWorker.ReadMaxConcurrency(configuration));
        Assert.Equal(perProvider, RunProviderPlaces.ReadPerProvider(configuration));
        foreach (var invalid in new[] { "0", "65", "many", "" })
            Assert.Contains("RunWorker:ConcurrencyPerProvider", Assert.Throws<InvalidOperationException>(() =>
                RunProviderPlaces.ReadPerProvider(Configuration(("RunWorker:ConcurrencyPerProvider", invalid)))).Message, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task ARunIsClaimedOnlyWhileItsOwnProviderHasRoom()
    {
        await using var scene = await Scene.CreateAsync();
        var (places, _) = new Servers { Lanes = 4 }.Places();
        var settlement = new RunExecutionSettlement();
        var big = new List<Guid>();
        for (var i = 0; i < 5; i++) big.Add(await scene.QueueAsync(scene.TensorFold, subagent: i > 0));
        var small = await scene.QueueAsync(scene.LlamaCpp);

        var claims = new List<(RunExecutionSettlement.Execution Execution, IDisposable Place)>();
        // The full provider's oldest queued run is older than the other provider's, which starts all the same.
        for (var i = 0; i < 5; i++) await ClaimAsync();
        Assert.Equal([.. big.Take(4), small], claims.Select(claim => claim.Execution.Claim.Id));
        Assert.Null(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
        // The team's lead does not wait for its subagents' queue.
        var lead = await scene.QueueAsync(scene.TensorFold);
        Assert.Equal(lead, (await ClaimAsync()).Id);
        Assert.Null(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
        claims[1].Place.Dispose();
        Assert.Null(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places)); // Four still run: the lead took one.
        claims[^1].Place.Dispose();
        Assert.Equal(big[4], (await ClaimAsync()).Id);
        foreach (var (execution, _) in claims) execution.Dispose();

        async Task<RunWorker.RunClaim> ClaimAsync()
        {
            var execution = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
            claims.Add((execution, places.Take(execution.Claim.Provider, execution.Claim.IsSubagent)));
            return execution.Claim;
        }
    }

    // Read where a run is claimed, so a change needs no restart and reaches runs that were queued before it.
    [PostgreSqlFact]
    public async Task EntriesOfOneServerUseTheSmallestStatedNumber()
    {
        await using var scene = await Scene.CreateAsync();
        var (places, _) = new Servers { Lanes = 32 }.Places();
        var settlement = new RunExecutionSettlement();
        for (var i = 0; i < 9; i++) await scene.QueueAsync(scene.TensorFold, subagent: i > 0);
        Assert.Equal(4, await ClaimAllAsync());
        await scene.StateRequestsAsync(scene.TensorFold, 6);
        Assert.Equal(2, await ClaimAllAsync());
        // The same server under another address form, and another server.
        await scene.AddProviderAsync("tensorfold", TensorFoldUrl + "v1/", requestsAtOnce: 7);
        await scene.StateRequestsAsync(scene.LlamaCpp, 1);
        await scene.StateRequestsAsync(scene.TensorFold, 8);
        Assert.Equal(1, await ClaimAllAsync());

        async Task<int> ClaimAllAsync()
        {
            var claimed = 0;
            while (await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places) is { } execution)
            {
                places.Take(execution.Claim.Provider, execution.Claim.IsSubagent);
                claimed++;
            }
            return claimed;
        }
    }

    [PostgreSqlFact]
    public async Task AResumedRunWaitsForAPlaceAndAChangedAddressIsAnotherServer()
    {
        await using var scene = await Scene.CreateAsync();
        var (places, _) = new Servers().Places();
        var settlement = new RunExecutionSettlement();
        var held = Take(places, Provider(ProviderTypes.TensorFold, TensorFoldUrl), RunProviderPlaces.DefaultPerProvider);
        var resumed = await scene.QueueAsync(scene.TensorFold);
        await scene.ResumeAsync(resumed);
        Assert.Null(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
        // Runs keep the address they were admitted with, so one provider can have runs for two servers.
        await scene.MoveTensorFoldAsync("http://moved.invalid/");
        var moved = await scene.QueueAsync(scene.TensorFold);
        Assert.Equal(moved, await ClaimAsync());
        Assert.Null(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
        held[0].Dispose();
        // Nothing else waits: the resumed run alone makes its provider one to ask for.
        Assert.Equal(resumed, await ClaimAsync());

        async Task<Guid> ClaimAsync()
        {
            using var execution = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
            places.Take(execution.Claim.Provider, execution.Claim.IsSubagent);
            return execution.Claim.Id;
        }
    }

    // The reported fault: with one limit for every provider, four runs on one kept its other lanes idle and every other provider waiting.
    [PostgreSqlFact]
    public async Task TheWorkerFillsEveryProviderAtOnce()
    {
        await using var scene = await Scene.CreateAsync();
        var model = new ConcurrentQueue<string>();
        using var release = new SemaphoreSlim(0);
        var plugins = new[] { new BlockingChat(ProviderTypes.TensorFold, model, release), new BlockingChat(ProviderTypes.LlamaCpp, model, release) };
        var servers = new Servers { Lanes = 7 };
        await using var factory = new DatabaseApplicationFactory(scene.Cs, scene.Owner, scene.Workspace, services =>
        {
            services.RemoveAll<ProviderAdapterCatalog>();
            services.AddSingleton(new ProviderAdapterCatalog(plugins));
            services.RemoveAll<TensorFoldServerStatsReader>();
            services.AddSingleton(new TensorFoldServerStatsReader(servers.Http, NullLogger<TensorFoldServerStatsReader>.Instance));
            services.AddHostedService<RunWorker>();
        });
        for (var i = 0; i < 9; i++) await scene.QueueAsync(scene.TensorFold);
        await scene.QueueAsync(scene.LlamaCpp);
        _ = factory.Services;
        factory.Services.GetRequiredService<DatabaseInitializationReadiness>().MarkReady();
        factory.Services.GetRequiredService<ServerRecoveryReadiness>().MarkJobsRecovered();
        try
        {
            await StartedAsync(ProviderTypes.TensorFold, 7);
            await StartedAsync(ProviderTypes.LlamaCpp, 1);
            Assert.Equal(2, await scene.CountAsync("queued"));
            // A run that ends gives its place to the next one.
            release.Release(8);
            await StartedAsync(ProviderTypes.TensorFold, 9);
        }
        finally { release.Release(100); }
        var end = DateTime.UtcNow.AddSeconds(30);
        while (await scene.CountAsync("queued") + await scene.CountAsync("running") > 0)
        {
            Assert.True(DateTime.UtcNow < end, await scene.ErrorsAsync());
            await Task.Delay(50, Token);
        }

        async Task StartedAsync(string type, int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (model.Count(item => item == type) < count)
            {
                Assert.True(DateTime.UtcNow < deadline, $"Only {model.Count(item => item == type)} of {count} runs started on {type}; " +
                    await scene.ErrorsAsync());
                await Task.Delay(20, Token);
            }
            Assert.Equal(count, model.Count(item => item == type));
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static List<RunProviderPlaces.Place> Take(RunProviderPlaces places, ProviderConfig provider, int count, bool subagent = false) =>
        [.. Enumerable.Range(0, count).Select(_ => places.Take(provider, subagent))];

    private static ProviderConfig Provider(string type, string? url, Guid? owner = null) => new(Guid.NewGuid(), owner, type, type,
        url is null ? null : new Uri(url), "test-model", TimeSpan.FromSeconds(30), true, 0);

    private static IConfiguration Configuration(params (string Key, string? Value)[] values) => new ConfigurationBuilder()
        .AddInMemoryCollection(values.Where(item => item.Value is not null).ToDictionary(item => item.Key, item => item.Value)).Build();

    internal sealed class Servers
    {
        internal int? Lanes { get; set; }
        internal int? Slots { get; set; }
        internal bool HeldForMemory { get; set; }
        internal (int Running, int Waiting)? Vllm { get; set; }
        internal TensorFoldServerStatsTests.ManualClock Clock { get; } = new();
        internal TensorFoldServerStatsTests.Handler Http { get; }

        internal Servers() => Http = new(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1/stats" when Lanes is { } lanes => TensorFoldServerStatsTests.Json(
                $$$"""{"object":"tensorfold.stats","schema_version":1,"limits":{"lanes":{{{lanes}}}},"load":{"held_for_memory":{{{(HeldForMemory ? "true" : "false")}}}}}"""),
            "/props" when Slots is { } slots => TensorFoldServerStatsTests.Json($$"""{"total_slots":{{slots}}}"""),
            "/metrics" when Vllm is { } load => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent($"vllm:num_requests_running{{engine=\"0\"}} {load.Running}\nvllm:num_requests_waiting{{engine=\"0\"}} {load.Waiting}\n")
            },
            _ => new(System.Net.HttpStatusCode.ServiceUnavailable)
        });

        internal (RunProviderPlaces Places, RunWorkerWakeSignal Wake) Places(params (string Key, string? Value)[] settings) =>
            Places(Clock, null, settings);

        internal (RunProviderPlaces Places, RunWorkerWakeSignal Wake) Places(TimeProvider clock, ProviderOutageTracker? outages = null,
            params (string Key, string? Value)[] settings)
        {
            var wake = new RunWorkerWakeSignal();
            return (new(Configuration(settings), new(Http, NullLogger<TensorFoldServerStatsReader>.Instance, clock),
                new(new OpenAiCompatibleContextService(Http), clock), new(Http), wake, NullLogger<RunProviderPlaces>.Instance, outages, clock), wake);
        }
    }

    internal sealed class Scene : IAsyncDisposable
    {
        private readonly PrivatePostgresSchema _schema = new();
        private readonly Guid _agent = Guid.NewGuid();
        private Guid _root;
        private int _members;
        internal string Cs => _schema.ConnectionString;
        internal CurrentUser Owner { get; private set; } = null!;
        internal string Workspace { get; } = Directory.CreateTempSubdirectory("harness-provider-places-").FullName;
        internal Guid TensorFold { get; } = Guid.NewGuid();
        internal Guid LlamaCpp { get; } = Guid.NewGuid();

        internal static async Task<Scene> CreateAsync()
        {
            var scene = new Scene();
            await scene._schema.InitializeAsync();
            scene.Owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(scene.Cs, $"places-{Guid.NewGuid():N}", "Places"), Token);
            await scene.ExecuteAsync("""
                INSERT INTO providers(id,owner_user_id,name,type,base_url,model,request_timeout_seconds,enabled,display_order,configuration) VALUES
                    (@tensorfold,NULL,'Large','tensorfold',@tensorfold_url,'test-model',30,TRUE,80,jsonb_build_object('baseUrl',@tensorfold_url)),
                    (@llama,NULL,'Small','llama.cpp',@llama_url,'test-model',30,TRUE,81,jsonb_build_object('baseUrl',@llama_url,'useFor',jsonb_build_array('conversations')));
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Places','Prompt');
                """, ("tensorfold", scene.TensorFold), ("tensorfold_url", TensorFoldUrl), ("llama", scene.LlamaCpp), ("llama_url", LlamaUrl));
            return scene;
        }

        // A queued run in a conversation of its own; a subagent's conversation belongs to the first queued run's.
        internal async Task<Guid> QueueAsync(Guid provider, bool subagent = false)
        {
            var (run, conversation) = (Guid.NewGuid(), Guid.NewGuid());
            if (_root == Guid.Empty) _root = conversation;
            await ExecuteAsync("""
                INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                    VALUES(@conversation,@owner,@agent,'Places',@provider,'test-model');
                INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued');
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Hello');
                """ + (subagent ? """
                INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title)
                    VALUES(gen_random_uuid(),@owner,@root,@root,@conversation,@handle,'Member');
                """ : ""), ("run", run), ("conversation", conversation), ("provider", provider), ("root", _root), ("handle", $"part-{++_members}"));
            return run;
        }

        // The run paused for its provider, which has answered again.
        internal Task ResumeAsync(Guid run) => ExecuteAsync("""
            UPDATE runs SET status='running',started_at=clock_timestamp(),provider_wait_since=clock_timestamp(),provider_wait_state='{}',
                provider_wait_resume_at=clock_timestamp() WHERE id=@run
            """, ("run", run));

        internal Task MoveTensorFoldAsync(string url) => ExecuteAsync(
            "UPDATE providers SET base_url=@url,configuration=jsonb_build_object('baseUrl',@url) WHERE id=@provider",
            ("url", url), ("provider", TensorFold));

        internal Task StateRequestsAsync(Guid provider, int requests) => ExecuteAsync(
            "UPDATE providers SET configuration=configuration || jsonb_build_object('requestsAtOnce',@requests) WHERE id=@provider",
            ("provider", provider), ("requests", requests));

        internal Task AddProviderAsync(string type, string url, int requestsAtOnce) => ExecuteAsync("""
            INSERT INTO providers(id,owner_user_id,name,type,base_url,model,request_timeout_seconds,enabled,display_order,configuration)
            VALUES(gen_random_uuid(),NULL,'Another',@type,@url,'test-model',30,TRUE,82,jsonb_build_object('baseUrl',@url,'requestsAtOnce',@requests))
            """, ("type", type), ("url", url), ("requests", requestsAtOnce));

        internal async Task<long> CountAsync(string status) => (long)(await ScalarAsync("SELECT count(*) FROM runs WHERE status=@status", ("status", status)))!;

        internal async Task<string> ErrorsAsync() =>
            await ScalarAsync("SELECT string_agg(status || ' ' || COALESCE(error,''), '; ') FROM runs") as string ?? "no runs";

        private async Task ExecuteAsync(string sql, params (string Name, object Value)[] values)
        {
            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync(Token);
            await using var command = Command(connection, sql, values);
            await command.ExecuteNonQueryAsync(Token);
        }

        private async Task<object?> ScalarAsync(string sql, params (string Name, object Value)[] values)
        {
            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync(Token);
            await using var command = Command(connection, sql, values);
            return await command.ExecuteScalarAsync(Token);
        }

        private NpgsqlCommand Command(NpgsqlConnection connection, string sql, (string Name, object Value)[] values)
        {
            var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", Owner.Id);
            command.Parameters.AddWithValue("agent", _agent);
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
            return command;
        }

        public async ValueTask DisposeAsync()
        {
            await PostgresTestSupport.DeleteUsers(Cs, Owner.Id);
            await _schema.DisposeAsync();
            Directory.Delete(Workspace, recursive: true);
        }
    }

    /// <summary>A chat provider whose every answer waits for the test.</summary>
    private sealed class BlockingChat(string type, ConcurrentQueue<string> started, SemaphoreSlim release) : IProviderPlugin, IProviderChatCapability,
        IProviderTurnExecutor, IProviderPromptMetricsCapability, IProviderModelCatalogCapability, IProviderDeferredToolExecutionCapability
    {
        public string ProviderType => type;
        public IProviderTurnExecutor TurnExecutor => this;
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Blocking chat",
            ProviderCapabilities.Chat | ProviderCapabilities.Tools | ProviderCapabilities.ModelCatalog
            | ProviderCapabilities.PromptMetrics | ProviderCapabilities.DeferredToolExecution, []);

        public async Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken)
        {
            started.Enqueue(type);
            await release.WaitAsync(cancellationToken);
            return new(null, null, "Done.", null, [], new HarnessTurnUsage(10, 1, null), HarnessFinishReason.Completed);
        }

        private static readonly ProviderMetadata Metadata = new(new(ProviderContextState.Available, 100_000), new(ProviderCompatibilityState.Compatible, null));
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => Task.FromResult(Metadata);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => Task.FromResult(Metadata);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice,
            CancellationToken cancellationToken) => Task.FromResult(10);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => Task.FromResult(10);
        public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderModel>>([new("test-model")]);
    }
}

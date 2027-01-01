using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

// A tool call while the provider writes it (docs/providers.md#streamed-tool-calls), from the provider's pieces to what
// each viewer is told.
public sealed class StreamedToolCallTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Conversation = Guid.NewGuid();
    private static readonly Guid Run = Guid.NewGuid();

    private static List<LiveToolCalls.Piece> Read(LiveToolCalls.Viewer viewer)
    {
        var pieces = new List<LiveToolCalls.Piece>();
        while (viewer.TryRead(out var piece)) pieces.Add(piece);
        return pieces;
    }

    [Fact]
    public void AViewerGetsWhatItHasNotSeenHoweverLateOrSlowItIs()
    {
        var calls = new LiveToolCalls(Conversation);
        var early = calls.Watch();
        calls.Write(Run, new(0, null, null, ""));
        Assert.Empty(Read(early));
        calls.Write(Run, new(0, null, "exec", "{\"command"));
        Assert.Equal([new(Conversation, Run, 1, null, "exec", 0, "{\"command")], Read(early));
        calls.Write(Run, new(0, "call-a", null, "\":"));
        calls.Write(Run, new(1, "call-b", "file_read", "{"));
        calls.Write(Run, new(0, null, null, "\"ls\"}"));

        // Two pieces of one call come as one, and a late viewer gets the call from its beginning.
        Assert.Equal([new(Conversation, Run, 1, "call-a", "exec", 9, "\":\"ls\"}"), new(Conversation, Run, 2, "call-b", "file_read", 0, "{")], Read(early));
        var late = calls.Watch();
        Assert.Equal(["{\"command\":\"ls\"}", "{"], Read(late).Select(piece => piece.Text));

        calls.End("call-a");
        calls.EndAll(kept: false);
        foreach (var viewer in new[] { early, late })
            Assert.Equal([(1L, "kept", ""), (2L, "dropped", "")], Read(viewer).Select(piece => (piece.Number, piece.Ended!, piece.Text)).Order());
        Assert.Empty(Read(calls.Watch()));

        // The next response starts its indexes again; its calls are others.
        calls.Write(Run, new(0, "call-c", "exec", ""));
        Assert.Equal(3, Assert.Single(Read(early)).Number);
    }

    [Fact]
    public async Task AWaitEndsForSomethingToReadAndNotBefore()
    {
        var calls = new LiveToolCalls(Conversation);
        var viewer = calls.Watch();
        var wait = viewer.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(wait.IsCompleted);
        calls.Write(Run, new(0, "call-a", "exec", "{"));
        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(viewer.TryRead(out _));
        // Reading one of several leaves the rest announced; the read that finds nothing takes the announcement back.
        Assert.True(viewer.WaitAsync(TestContext.Current.CancellationToken).IsCompleted);
        Assert.False(viewer.TryRead(out _));
        wait = viewer.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(wait.IsCompleted);
        calls.Leave(viewer);
        Assert.False(await wait.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void LongArgumentsAreWholeForWhoFollowsAndHaveAToldGapForWhoComesLate()
    {
        var calls = new LiveToolCalls(Conversation);
        var early = calls.Watch();
        // Escapes and a character of two halves, so that a careless cut would break one of them.
        string[] parts = ["a", "\\\\", "\\\"", "\\" + "u00e9", "\\n", "😀", "zz"];
        var written = new StringBuilder();
        var starts = new HashSet<long>();
        var followed = new StringBuilder();
        for (var index = 0; written.Length < 6 * LiveToolCalls.TailCharacters; index++)
        {
            starts.Add(written.Length);
            var part = parts[index * 5 % 7 == 0 ? index % 3 : index % parts.Length];
            written.Append(part);
            calls.Write(Run, new(0, "call-a", "file_create", part));
            foreach (var piece in Read(early))
            {
                Assert.Equal(followed.Length, piece.Offset);
                followed.Append(piece.Text);
            }
            if (index % 997 != 0) continue;
            var late = calls.Watch();
            var seen = Read(late);
            calls.Leave(late);
            Assert.Equal(written.ToString(0, seen[0].Text.Length), seen[0].Text);
            Assert.InRange(seen.Sum(piece => piece.Text.Length), Math.Min(written.Length, LiveToolCalls.HeadCharacters + LiveToolCalls.TailCharacters - 8),
                LiveToolCalls.HeadCharacters + 2 * LiveToolCalls.TailCharacters);
            var end = seen[^1];
            Assert.Equal(written.ToString((int)end.Offset, written.Length - (int)end.Offset), end.Text);
            Assert.Contains(end.Offset, starts);
        }
        Assert.Equal(written.ToString(), followed.ToString());
    }

    [Fact]
    public void ACallIsKeptOnceItIsRecordedAndDroppedWhenItsTurnCameToNothing()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        Assert.True(broadcaster.Start(Owner, Conversation, Run));
        using var subscription = broadcaster.Subscribe(Owner, Conversation)!;
        var viewer = subscription.LiveToolCalls;
        void Write(int index, string id) => broadcaster.PublishToolCallDelta(Owner, Conversation, Run, new(index, id, "exec", "{"));
        string?[] Ends() => [.. Read(viewer).Select(piece => piece.Ended)];

        Write(0, "accepted");
        Write(1, "next");
        Assert.Equal([null, null], Ends());
        broadcaster.AcknowledgeToolCallStarted(Owner, Conversation, Run, "accepted");
        // A native turn records one call while the next is still written.
        broadcaster.ResetProviderTurn(Owner, Conversation, Run, kept: true, callsGoOn: true);
        Assert.Equal(["kept"], Ends());
        Write(1, "next");
        Assert.Equal([null], Ends());
        broadcaster.ResetProviderTurn(Owner, Conversation, Run);
        Assert.Equal(["dropped"], Ends());
        Write(0, "cut");
        Assert.Equal([null], Ends());
        broadcaster.ResetProviderTurn(Owner, Conversation, Run, kept: true);
        Assert.Equal(["kept"], Ends());
        Write(0, "stopped");
        Assert.Equal([null], Ends());
        broadcaster.Complete(Owner, Conversation, Run);
        Assert.Equal(["dropped"], Ends());
        // Another run's late piece is not this conversation's.
        broadcaster.PublishToolCallDelta(Owner, Conversation, Guid.NewGuid(), new(0, "foreign", "exec", "{"));
        Assert.Empty(Ends());
    }

    private static string Chunk(string delta, string? finish = null) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":" + delta + ",\"finish_reason\":" + (finish is null ? "null" : "\"" + finish + "\"") + "}]}\n\n";

    [Fact]
    public async Task EveryPieceIsReportedWithWhatIsKnownOfItsCallAndTheCallIsUnchanged()
    {
        var pieces = new List<HarnessToolCallDelta>();
        var stream = Chunk("{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\"}}]}")
            + ": keepalive\n\n"
            + Chunk("{\"tool_calls\":[{\"index\":0,\"type\":\"function\",\"function\":{\"name\":\"exec\"}}]}")
            + Chunk("{}")
            + Chunk("{\"tool_calls\":[{\"index\":1,\"id\":\"b\",\"type\":\"function\",\"function\":{\"name\":\"file_read\",\"arguments\":\"{}\"}},"
                + "{\"index\":0,\"id\":\"a\",\"function\":{\"arguments\":\"}\"}}]}", "tool_calls")
            + "data: [DONE]\n\n";

        var turn = await OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(stream)),
            cancellationToken: TestContext.Current.CancellationToken,
            onToolCallDelta: (piece, _) => { pieces.Add(piece); return ValueTask.CompletedTask; });

        Assert.Equal([new(0, null, null, "{"), new(0, null, "exec", ""), new(1, "b", "file_read", "{}"), new(0, "a", "exec", "}")], pieces);
        Assert.Equal([("a", "exec", "{}"), ("b", "file_read", "{}")], turn.ToolCalls.Select(call => (call.Id, call.Name, call.ArgumentsJson)));
    }

    // A server that is gone without closing the connection is found by the kernel's probes, not by the provider's timeout.
    [Fact]
    public async Task ASilentProviderConnectionIsProbed()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("Reads the kernel's table of connections.");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IProviderCredentialSource>(NoProviderCredentials.Instance);
        services.AddProviderHttpClients();
        await using var clients = services.BuildServiceProvider();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var request = ProviderHttp.Request(Guid.NewGuid(), HttpMethod.Get, new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"));
        using var client = clients.GetRequiredService<IHttpClientFactory>().CreateClient(OpenAiChatTransport.HttpClientName);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var answer = client.SendAsync(request, stop.Token);
        using var server = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
        var port = ":" + ((IPEndPoint)server.Client.RemoteEndPoint!).Port.ToString("X4", System.Globalization.CultureInfo.InvariantCulture);
        // The sixth column of the table is the socket's timer; kind 02 is the keepalive one.
        bool Probed() => new[] { "/proc/net/tcp", "/proc/net/tcp6" }.Where(File.Exists).SelectMany(File.ReadLines)
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Any(columns => columns.Length > 5 && columns[1].EndsWith(port, StringComparison.Ordinal) && columns[5].StartsWith("02:", StringComparison.Ordinal));
        for (var attempt = 0; attempt < 50 && !Probed(); attempt++) await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.True(Probed());
        Assert.False(answer.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer);
    }
}

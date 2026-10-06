using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

// Controlled integrated parser replay. Run this class alone when comparing
// allocation/timing evidence; ordinary suite runs assert semantics only.
public sealed class OpenAiSseFrameScalingTests(ITestOutputHelper output)
{
    [Fact]
    public async Task MultilineFrameReplayPreservesOutputAcrossBoundedScalingCases()
    {
        output.WriteLine($"runtime={RuntimeInformation.FrameworkDescription}; arch={RuntimeInformation.ProcessArchitecture}; samples=7; warmups=2; synchronous-memory-stream; no provider/network requests");
        foreach (var lines in new[] { 512, 2048, 8192 })
        {
            var data = Encoding.UTF8.GetBytes("data: {\n" + string.Concat(Enumerable.Repeat("data: \t\n", lines))
                + "data: \"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok🌄\"},\"finish_reason\":\"stop\"}]\n"
                + "data: }\n\ndata: [DONE]\n\n");
            for (var warmup = 0; warmup < 2; warmup++) await Replay(data);
            var timings = new List<double>();
            var allocations = new List<long>();
            for (var sample = 0; sample < 7; sample++)
            {
                var thread = Environment.CurrentManagedThreadId;
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var started = Stopwatch.GetTimestamp();
                await Replay(data);
                timings.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                // MemoryStream plus synchronous callbacks are the replay policy;
                // never attribute another thread's allocation delta to this parse.
                Assert.Equal(thread, Environment.CurrentManagedThreadId);
                allocations.Add(GC.GetAllocatedBytesForCurrentThread() - allocated);
            }
            timings.Sort();
            allocations.Sort();
            output.WriteLine($"lines={lines}; input_bytes={data.Length}; median_ms={timings[3]:F4}; min_ms={timings[0]:F4}; max_ms={timings[^1]:F4}; median_thread_alloc_bytes={allocations[3]}; min_alloc_bytes={allocations[0]}; max_alloc_bytes={allocations[^1]}");
        }
    }

    private static async Task Replay(byte[] data)
    {
        using var stream = new MemoryStream(data, writable: false);
        var content = new StringBuilder();
        var bytes = 0;
        var result = await OpenAiChatStreamParser.ParseAsync(stream,
            (delta, _) => { content.Append(delta); return ValueTask.CompletedTask; },
            onResponseBytes: amount => bytes += amount, maxStreamBytes: data.Length);
        Assert.Equal("ok🌄", result.Content);
        Assert.Equal("ok🌄", content.ToString());
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
        Assert.Empty(result.ToolCalls);
        Assert.Equal(data.Length, bytes);
    }
}

using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Harness.Server.Tests;

/// <summary>
/// The video routes of the customized A1111 server on a loopback port, with the answers of its video service: the same fields, states
/// and refusals. Nothing is made; a test says how each job goes on, before each answer to a job list.
/// </summary>
internal sealed class VideoStandIn : IHttpClientFactory, IAsyncDisposable
{
    internal sealed class Job(string id, JsonObject settings)
    {
        internal string Id { get; } = id;
        internal JsonObject Settings { get; } = settings;
        internal string State { get; set; } = "waiting";
        internal string Phase { get; set; } = "Waiting";
        internal int Step { get; set; }
        internal int Steps { get; set; }
        internal string? Error { get; set; }
        internal bool CancelRequested { get; private set; }

        internal void To(string state, string phase, int step = 0, int steps = 0) => (State, Phase, Step, Steps) = (state, phase, step, steps);

        internal void Cancel()
        {
            if (State == "waiting") To("cancelled", "Cancelled");
            else if (State == "running") (CancelRequested, Phase) = (true, "Stopping");
        }

        internal JsonObject Describe() => new()
        {
            ["id"] = Id, ["state"] = State, ["phase"] = Phase, ["step"] = Step, ["steps"] = Steps, ["skipped"] = 0, ["error"] = Error,
            ["file"] = State == "done" ? $"2026-01-02/00001-{Settings["model"]}.mp4" : null, ["created"] = 1767312000.5, ["seconds"] = 1.5,
            ["settings"] = Settings.DeepClone(), ["cancel_requested"] = CancelRequested
        };
    }

    /// <summary>The boxes of an MP4 file, with the request in its metadata as the service writes it, or as Harness stores the file.</summary>
    internal static byte[] Mp4(int length = 4096, bool stored = false)
    {
        var bytes = new byte[length];
        Box(0, 24, "ftyp");
        Box(24, 200, "moov");
        Box(32, 100, "trak");
        Box(40, 92, "mdia");
        Box(132, 92, stored ? "free" : "udta");
        if (!stored) "The boat leaves the harbour."u8.CopyTo(bytes.AsSpan(148));
        Box(224, length - 224, "mdat");
        bytes.AsSpan(232).Fill(7);
        return bytes;

        void Box(int offset, int size, string type)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), size);
            System.Text.Encoding.ASCII.GetBytes(type, bytes.AsSpan(offset + 4));
        }
    }

    private readonly WebApplication _app;
    private readonly SocketsHttpHandler _handler = new();
    private readonly object _lock = new();

    private VideoStandIn(WebApplication app) => _app = app;

    internal Uri BaseAddress { get; private init; } = null!;
    internal ConcurrentQueue<string> Requests { get; } = new();
    internal List<JsonObject> Bodies { get; } = [];
    internal List<Job> Jobs { get; } = [];
    internal bool HasVideoRoutes { get; init; } = true;
    internal JsonNode Models { get; init; } = Catalog();
    internal byte[] Video { get; set; } = Mp4();
    internal string VideoType { get; set; } = "video/mp4";
    /// <summary>Runs before each answer to a job list, with the jobs that are not over yet.</summary>
    internal Action<IReadOnlyList<Job>> Next { get; set; } = jobs => jobs[0].To("done", "Finished");
    /// <summary>May answer a request itself, or break its connection; true when it did.</summary>
    internal Func<HttpContext, Task<bool>> Intercept { get; set; } = _ => Task.FromResult(false);

    internal static async Task<VideoStandIn> StartAsync(bool hasVideoRoutes = true, JsonNode? models = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        VideoStandIn? server = null;
        app.Run(context => server!.AnswerAsync(context));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return server = new(app) { BaseAddress = new(address + "/"), HasVideoRoutes = hasVideoRoutes, Models = models ?? Catalog() };
    }

    /// <summary>Two models as the service lists them, the first one slower and not installed.</summary>
    internal static JsonNode Catalog(bool firstAvailable = false) => new JsonObject
    {
        ["models"] = new JsonArray(
            Model("slow-one", "Slow One · best motion", firstAvailable, ["fast", "fastest", "best"], [("Draft", 0.4), ("Medium", 0.65), ("Full", 1.05)], 32, 1.7, 4, 15),
            Model("quick-two", "Quick Two · fast", true, ["standard"], [("Draft", 0.4), ("Medium", 0.65), ("Full", 1.05), ("Large", 1.64)], 64, 2.1, 2, 20)),
        ["max_seed"] = uint.MaxValue
    };

    private static JsonObject Model(string id, string label, bool available, string[] modes, (string Label, double Megapixels)[] sizes, int step, double most,
        double shortest, double longest) => new()
    {
        ["id"] = id, ["label"] = label, ["summary"] = "Makes videos.", ["prompt_tip"] = "Say what moves.", ["available"] = available,
        ["missing"] = available ? new JsonArray() : new JsonArray("weights.safetensors"), ["notice"] = null,
        ["modes"] = new JsonArray([.. modes.Select(mode => new JsonObject { ["id"] = mode, ["label"] = mode, ["steps"] = 8 })]),
        ["sizes"] = new JsonArray([.. sizes.Select(size => new JsonObject { ["label"] = size.Label, ["megapixels"] = size.Megapixels })]),
        ["default_size"] = 1, ["size_step"] = step, ["max_megapixels"] = most,
        ["seconds"] = new JsonObject { ["min"] = shortest, ["max"] = longest, ["default"] = 5 }, ["fps"] = new JsonArray(24)
    };

    private async Task AnswerAsync(HttpContext context)
    {
        var path = context.Request.Path.Value!;
        Requests.Enqueue($"{context.Request.Method} {path}");
        if (await Intercept(context)) return;
        const string root = "/sdapi/v1/video/";
        if (!HasVideoRoutes || !path.StartsWith(root, StringComparison.Ordinal))
        {
            await JsonAsync(context, 404, new() { ["detail"] = "Not Found" });
            return;
        }
        var parts = path[root.Length..].Split('/');
        var post = HttpMethods.IsPost(context.Request.Method);
        switch (parts)
        {
            case ["models"] when !post: await JsonAsync(context, 200, Models.DeepClone().AsObject()); return;
            case ["jobs"] when !post:
                JsonObject list;
                lock (_lock)
                {
                    if (Jobs.Where(job => job.State is "waiting" or "running").ToArray() is { Length: > 0 } active) Next(active);
                    list = new() { ["jobs"] = new JsonArray([.. Jobs.AsEnumerable().Reverse().Select(job => job.Describe())]), ["engine_running"] = true, ["engine_error"] = null };
                }
                await JsonAsync(context, 200, list);
                return;
            case ["jobs"]: await JsonAsync(context, 200, new() { ["job"] = await AcceptAsync(context.Request) }); return;
        }
        Job? named;
        lock (_lock) named = Jobs.Find(job => job.Id == parts[1]);
        if (named is null) await JsonAsync(context, 404, new() { ["detail"] = "This video job is not known any more" });
        else if (parts is [_, _, "cancel"] && post)
        {
            JsonObject answer;
            lock (_lock) { named.Cancel(); answer = new() { ["job"] = named.Describe() }; }
            await JsonAsync(context, 200, answer);
        }
        else if (named.State != "done") await JsonAsync(context, 404, new() { ["detail"] = "This job has no finished video" });
        else
        {
            context.Response.ContentType = VideoType;
            context.Response.ContentLength = Video.Length;
            await context.Response.Body.WriteAsync(Video);
        }
    }

    /// <summary>What the service does with a wanted video: it is one of its jobs from here on.</summary>
    internal async Task<JsonObject> AcceptAsync(HttpRequest request)
    {
        var body = (await JsonNode.ParseAsync(request.Body))!.AsObject();
        var settings = new JsonObject
        {
            ["model"] = body["model"]!.DeepClone(), ["mode"] = body["mode"]!.DeepClone(), ["prompt"] = body["prompt"]!.DeepClone(), ["sound"] = body["sound"]?.DeepClone() ?? "",
            ["width"] = body["width"]!.DeepClone(), ["height"] = body["height"]!.DeepClone(), ["seconds"] = body["seconds"]!.DeepClone(), ["fps"] = 24, ["steps"] = 8,
            ["seed"] = body["seed"]!.DeepClone(), ["frames"] = (int)(body["seconds"]!.GetValue<double>() * 24) + 1
        };
        lock (_lock)
        {
            Bodies.Add(body);
            var job = new Job(Guid.NewGuid().ToString("N")[..12], settings);
            Jobs.Add(job);
            return job.Describe();
        }
    }

    internal static async Task JsonAsync(HttpContext context, int status, JsonObject body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(body.ToJsonString());
    }

    /// <summary>A client for the server, as the provider's transport asks for one.</summary>
    public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    public ValueTask DisposeAsync()
    {
        _handler.Dispose();
        return _app.DisposeAsync();
    }
}

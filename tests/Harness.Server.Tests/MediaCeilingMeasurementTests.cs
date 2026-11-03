using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

// The milestone E gate (specification 16.3, A68): what one file at the deployment ceiling costs through
// upload, bytea, a viewed read and a provider request, against the server's 4 GiB memory limit. Explicit
// opt-in: it allocates gigabytes and writes 256 MiB to the test database. Results go to the file named by
// HARNESS_MEDIA_CEILING_REPORT, and review/companion-20261102/media-ceiling.md holds the recorded run.
public sealed class MediaCeilingMeasurementTests
{
    private static long ReadStatus(string key)
    {
        foreach (var line in File.ReadLines("/proc/self/status"))
            if (line.StartsWith(key + ":", StringComparison.Ordinal))
                return long.Parse(line[(key.Length + 1)..].Replace("kB", "").Trim(), CultureInfo.InvariantCulture);
        throw new InvalidOperationException(key);
    }

    private static void ResetPeak()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        File.WriteAllText("/proc/self/clear_refs", "5");
    }

    [PostgreSqlFact]
    public async Task OneFileAtTheCeilingThroughEveryStep()
    {
        var report = Environment.GetEnvironmentVariable("HARNESS_MEDIA_CEILING_REPORT");
        Assert.SkipWhen(string.IsNullOrEmpty(report), "Set HARNESS_MEDIA_CEILING_REPORT for this opt-in measurement.");
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"ceiling-{Guid.NewGuid():N}", "Ceiling"));
        var workspace = Directory.CreateTempSubdirectory("harness-ceiling-").FullName;
        var lines = new StringBuilder();
        void Row(string step, long peakKilobytes, double seconds, string note = "") =>
            lines.Append(CultureInfo.InvariantCulture, $"| {step} | {peakKilobytes / 1024} | {seconds:0.0} | {note} |\n");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, workspace);
            using var client = factory.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(10);
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var token = TestContext.Current.CancellationToken;

            // Incompressible content in a PNG's clothing: bytea compression has nothing to gain, the worst case.
            var bytes = new byte[AttachmentLimits.MediaCeilingBytes];
            Random.Shared.NextBytes(bytes);
            byte[] png = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82];
            png.CopyTo(bytes, 0);
            lines.Append(CultureInfo.InvariantCulture, $"Baseline RSS {ReadStatus("VmRSS") / 1024} MiB, holding the test's own 256 MiB copy.\n\n");
            lines.Append("| Step | Peak RSS (MiB) | Seconds | Note |\n|---|---|---|---|\n");

            ResetPeak();
            var clock = Stopwatch.StartNew();
            using var content = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            content.Add(file, "file", "ceiling.png");
            using var upload = await client.PostAsync($"/api/conversations/{conversation.Id}/attachments", content, token);
            Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
            Row("Upload through Kestrel, into `bytea` and the workspace", ReadStatus("VmHWM"), clock.Elapsed.TotalSeconds, "In-process client: its own buffers are in this figure too.");

            ResetPeak();
            clock.Restart();
            var path = Directory.EnumerateFiles(workspace, "ceiling.png", SearchOption.AllDirectories).Single();
            var stored = await File.ReadAllBytesAsync(path, token);
            Assert.Equal(bytes.Length, stored.Length);
            Row("Reading the file back, as `media_view` does", ReadStatus("VmHWM"), clock.Elapsed.TotalSeconds);

            ResetPeak();
            clock.Restart();
            // The largest file a request can carry: above this the JSON writer refuses the string.
            var modelFile = bytes.AsSpan(0, (int)MediaLimits.ModelCeilingBytes);
            var dataUrl = "data:image/png;base64," + Convert.ToBase64String(modelFile);
            Row("Base64 data URL of a 119 MiB file", ReadStatus("VmHWM"), clock.Elapsed.TotalSeconds, $"{dataUrl.Length / (1024 * 1024)} MiB of characters at 2 bytes each.");

            ResetPeak();
            clock.Restart();
            var messages = new List<HarnessMessage>
            {
                HarnessMessage.User("Inspect."),
                HarnessMessage.Assistant(null, [new("view", "media_view", "{\"path\":\"ceiling.png\"}")]),
                HarnessMessage.ToolResult("view", "receipt", new HarnessImageInput(dataUrl))
            };
            var request = OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", messages, true, 64, mediaBudget: MediaLimits.EncodedBudget(MediaLimits.ModelCeilingBytes));
            Row("Provider request of that file, serialized", ReadStatus("VmHWM"), clock.Elapsed.TotalSeconds, $"{request.Length / (1024 * 1024)} MiB of UTF-8.");

            GC.KeepAlive(request);
            ResetPeak();
            clock.Restart();
            var attachment = await client.GetAsync($"/api/conversations/{conversation.Id}/attachments", token);
            Row("Listing a staged file at the ceiling", ReadStatus("VmHWM"), clock.Elapsed.TotalSeconds);
            attachment.Dispose();
            lines.Append(CultureInfo.InvariantCulture, $"\nEnvironment: {Environment.ProcessorCount} cores, Server GC {System.Runtime.GCSettings.IsServerGC}.\n");
        }
        finally
        {
            await File.WriteAllTextAsync(report!, lines.ToString(), CancellationToken.None);
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            Directory.Delete(workspace, recursive: true);
        }
    }
}

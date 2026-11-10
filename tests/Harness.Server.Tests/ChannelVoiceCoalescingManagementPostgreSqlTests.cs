using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The voice binding option "Combine rapid voice messages" (docs/channels.md#voice-turn-coalescing).
public sealed partial class ChannelManagementPostgreSqlTests
{

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceCoalescingManagementPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task VoiceCoalescingIsOnForVoiceBindingsPreservedWhenOmittedAndVoiceOnly()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                var body = fixture.Binding("coalescing-default");
                using var create = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                var binding = await Json(create);
                Assert.True(binding.GetProperty("voiceCoalescing").GetBoolean());
                var bindingId = binding.GetProperty("id").GetGuid();
                foreach (var value in new bool?[] { true, false, null })
                {
                    var other = fixture.Binding($"coalescing-create-{value?.ToString() ?? "null"}");
                    other["voiceCoalescing"] = value;
                    using var response = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", other);
                    Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                    Assert.Equal(value ?? true, (await Json(response)).GetProperty("voiceCoalescing").GetBoolean());
                }

                body["voiceCoalescing"] = false;
                binding = await fixture.SaveAsync(binding, body);
                Assert.False(binding.GetProperty("voiceCoalescing").GetBoolean());
                // Omitted and explicit-null values keep the owner's choice.
                body.Remove("voiceCoalescing");
                binding = await fixture.SaveAsync(binding, body);
                Assert.False(binding.GetProperty("voiceCoalescing").GetBoolean());
                body["voiceCoalescing"] = null;
                binding = await fixture.SaveAsync(binding, body);
                Assert.False(binding.GetProperty("voiceCoalescing").GetBoolean());
                var listed = (await fixture.Client.GetFromJsonAsync<JsonElement[]>("/api/channel-bindings"))!
                    .Single(row => row.GetProperty("id").GetGuid() == bindingId);
                Assert.False(listed.GetProperty("voiceCoalescing").GetBoolean());
                body["voiceCoalescing"] = true;
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(binding.GetProperty("voiceCoalescing").GetBoolean());

                // A text binding never has it; becoming voice again turns it on unless said otherwise.
                body["channelMode"] = "text";
                body.Remove("voiceCoalescing");
                binding = await fixture.SaveAsync(binding, body);
                Assert.False(binding.GetProperty("voiceCoalescing").GetBoolean());
                body["voiceCoalescing"] = true;
                body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                using var textEnable = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body);
                Assert.Equal(HttpStatusCode.BadRequest, textEnable.StatusCode);
                Assert.Contains("only for voice", await textEnable.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                var text = fixture.Binding("coalescing-text");
                text["channelMode"] = "text";
                using (var textDefault = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", text))
                {
                    Assert.Equal(HttpStatusCode.Created, textDefault.StatusCode);
                    Assert.False((await Json(textDefault)).GetProperty("voiceCoalescing").GetBoolean());
                }
                text = fixture.Binding("coalescing-text-on");
                text["channelMode"] = "text";
                text["voiceCoalescing"] = true;
                using (var textCreate = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", text))
                    Assert.Equal(HttpStatusCode.BadRequest, textCreate.StatusCode);
                body["voiceCoalescing"] = "true";
                using (var malformed = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body))
                    Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
                body["channelMode"] = "voice";
                body.Remove("voiceCoalescing");
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(binding.GetProperty("voiceCoalescing").GetBoolean());
            });
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The binding's Audience threshold through the binding API (ChannelAudienceAdmission, docs/api.md).
public sealed partial class ChannelManagementPostgreSqlTests
{
    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelAudienceThresholdManagementPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task ThresholdIsOffByDefaultKeptWhenOmittedValidatedAndClearedWithMultiUser()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                async Task<string> RefusedAsync(HttpResponseMessage response)
                {
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                    return await response.Content.ReadAsStringAsync();
                }
                double? Threshold(JsonElement binding) => binding.GetProperty("audienceThreshold") is { ValueKind: JsonValueKind.Number } value
                    ? value.GetDouble() : null;

                var body = fixture.Binding("audience-main");
                body["multiUser"] = true;
                body["requireAgentName"] = true;
                using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var binding = await Json(created);
                Assert.Equal(JsonValueKind.Null, binding.GetProperty("audienceThreshold").ValueKind);
                var id = binding.GetProperty("id").GetGuid();

                body["audienceThreshold"] = 0.98;
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal(0.98, Threshold(binding));
                // Omitted keeps it; 1 is allowed; null turns it off.
                body.Remove("audienceThreshold");
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal(0.98, Threshold(binding));
                body["audienceThreshold"] = 1;
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal(1, Threshold(binding));
                using (var listed = await fixture.Client.GetAsync("/api/channel-bindings"))
                    Assert.Equal(1, (await Json(listed)).EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == id)
                        .GetProperty("audienceThreshold").GetDouble());
                body["audienceThreshold"] = null;
                binding = await fixture.SaveAsync(binding, body);
                Assert.Null(Threshold(binding));

                // Out of range or not a number: refused with the reason.
                foreach (var invalid in new object[] { 0, -0.1, 1.5, "0.9", true })
                {
                    body["audienceThreshold"] = invalid;
                    body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                    using var refused = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}", body);
                    Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                    if (invalid is not string and not bool)
                        Assert.Contains("greater than 0 and at most 1", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                }

                // Only a multi-user binding has one: asking otherwise is refused, and a binding that stops being multi-user loses it.
                body["audienceThreshold"] = 0.9;
                binding = await fixture.SaveAsync(binding, body);
                body["multiUser"] = false;
                body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                using (var refused = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}", body))
                    Assert.Contains("only on a multi-user binding", await RefusedAsync(refused), StringComparison.Ordinal);
                body.Remove("audienceThreshold");
                binding = await fixture.SaveAsync(binding, body);
                Assert.False(binding.GetProperty("multiUser").GetBoolean());
                Assert.Null(Threshold(binding));
                body["multiUser"] = true;
                binding = await fixture.SaveAsync(binding, body);
                Assert.Null(Threshold(binding));

                // A new binding that is not multi-user (stated or by default) cannot ask for one.
                var plain = fixture.Binding("audience-plain");
                plain["audienceThreshold"] = 0.9;
                using (var refused = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", plain))
                    Assert.Contains("only on a multi-user binding", await RefusedAsync(refused), StringComparison.Ordinal);
                plain["multiUser"] = false;
                using (var refused = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", plain))
                    Assert.Contains("only on a multi-user binding", await RefusedAsync(refused), StringComparison.Ordinal);
                plain["multiUser"] = true;
                using var multi = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", plain);
                Assert.Equal(HttpStatusCode.Created, multi.StatusCode);
                Assert.Equal(0.9, Threshold(await Json(multi)));
            });
        }
    }
}

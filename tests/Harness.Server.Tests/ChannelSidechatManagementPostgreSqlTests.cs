using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The binding's Sidechat setting through the channel management API.
public sealed partial class ChannelManagementPostgreSqlTests
{
    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelSidechatManagementPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task SidechatIsOffByDefaultKeptWhenOmittedAndClearedWithMultiUser()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                async Task<string> RefusedAsync(HttpResponseMessage response)
                {
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                    return await response.Content.ReadAsStringAsync();
                }
                bool SidechatEnabled(JsonElement binding) => binding.GetProperty("sidechatEnabled").GetBoolean();

                var body = fixture.Binding("sidechat-main");
                body["multiUser"] = true;
                body["requireAgentName"] = true;
                using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var binding = await Json(created);
                Assert.False(SidechatEnabled(binding));
                var id = binding.GetProperty("id").GetGuid();

                body["sidechatEnabled"] = true;
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(SidechatEnabled(binding));
                body.Remove("sidechatEnabled");
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(SidechatEnabled(binding));
                using (var listed = await fixture.Client.GetAsync("/api/channel-bindings"))
                    Assert.True(SidechatEnabled((await Json(listed)).EnumerateArray()
                        .Single(item => item.GetProperty("id").GetGuid() == id)));
                body["sidechatEnabled"] = false;
                binding = await fixture.SaveAsync(binding, body);
                Assert.False(SidechatEnabled(binding));

                foreach (var invalid in new object[] { 0, 1.5, "true" })
                {
                    body["sidechatEnabled"] = invalid;
                    body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                    using var refused = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}", body);
                    Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                }

                // Turning multi-user off clears Sidechat.
                body["sidechatEnabled"] = true;
                binding = await fixture.SaveAsync(binding, body);
                body["multiUser"] = false;
                body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                using (var refused = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}", body))
                    Assert.Contains("only on a multi-user binding", await RefusedAsync(refused), StringComparison.Ordinal);
                body.Remove("sidechatEnabled");
                binding = await fixture.SaveAsync(binding, body);
                Assert.False(binding.GetProperty("multiUser").GetBoolean());
                Assert.False(SidechatEnabled(binding));
                body["multiUser"] = true;
                binding = await fixture.SaveAsync(binding, body);
                Assert.False(SidechatEnabled(binding));

                // A new binding that is not multi-user (stated or by default) cannot ask for one.
                var plain = fixture.Binding("sidechat-plain");
                plain["sidechatEnabled"] = true;
                using (var refused = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", plain))
                    Assert.Contains("only on a multi-user binding", await RefusedAsync(refused), StringComparison.Ordinal);
                plain["multiUser"] = false;
                using (var refused = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", plain))
                    Assert.Contains("only on a multi-user binding", await RefusedAsync(refused), StringComparison.Ordinal);
                plain["multiUser"] = true;
                using var multi = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", plain);
                Assert.Equal(HttpStatusCode.Created, multi.StatusCode);
                Assert.True(SidechatEnabled(await Json(multi)));
            });
        }
    }
}

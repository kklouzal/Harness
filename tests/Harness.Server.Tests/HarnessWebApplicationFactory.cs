using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Harness.Server.Tests;

// The in-process host for endpoint tests. The server refuses to start without its web proxy
// key and rejects API requests that lack it (ApiProxyKeyGate), so every test host is given
// one and its clients send it the way the NGINX proxy does. WithWebHostBuilder copies
// inherit both. ApiProxyKeyGateTests covers the gate itself.
public abstract class HarnessWebApplicationFactory : WebApplicationFactory<Program>
{
    internal const string ProxyKey = "test-proxy-key-0123456789abcdefghijklmnopqrstuvwxyz";
    internal const string CompanionProxyKey = "test-companion-key-0123456789abcdefghijklmnopqrstuvwxyz";

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(
            [
                new KeyValuePair<string, string?>(ApiProxyKeyGate.ConfigurationKey, ProxyKey),
                new KeyValuePair<string, string?>(ApiProxyKeyGate.CompanionConfigurationKey, CompanionProxyKey)
            ]));
        return base.CreateHost(builder);
    }

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.DefaultRequestHeaders.Add(ApiProxyKeyGate.HeaderName, ProxyKey);
    }
}

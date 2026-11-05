using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Harness.Server.Tests;

// The in-process host for endpoint tests. The server refuses to start without its web proxy
// key and rejects API requests that lack it (ApiProxyKeyGate), so every test host is given
// one and its clients send it the way the NGINX proxy does. WithWebHostBuilder copies
// inherit both. ApiProxyKeyGateTests covers the gate itself. Login stands aside the same way: requests
// are the factory's test account, and AccountSessionPostgreSqlTests covers real sessions.
public abstract class HarnessWebApplicationFactory : WebApplicationFactory<Program>
{
    internal const string ProxyKey = "test-proxy-key-0123456789abcdefghijklmnopqrstuvwxyz";
    internal const string CompanionProxyKey = "test-companion-key-0123456789abcdefghijklmnopqrstuvwxyz";
    /// <summary>For hosts whose fixtures replace every store they reach: resolving the others stays possible, and using one fails at once.</summary>
    internal const string NoDatabase = "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Timeout=1";

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(
            [
                new KeyValuePair<string, string?>(ApiProxyKeyGate.ConfigurationKey, ProxyKey),
                new KeyValuePair<string, string?>(ApiProxyKeyGate.CompanionConfigurationKey, CompanionProxyKey)
            ]));
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IAntiforgery>();
            services.AddSingleton<IAntiforgery, NoAntiforgery>();
            services.AddAuthentication(options =>
            {
                options.DefaultScheme = TestAuthenticationHandler.SchemeName;
                options.DefaultAuthenticateScheme = TestAuthenticationHandler.SchemeName;
                options.DefaultChallengeScheme = AccountAuthentication.Scheme;
                options.DefaultForbidScheme = AccountAuthentication.Scheme;
            }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.SchemeName, null);
        });
        return base.CreateHost(builder);
    }

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.DefaultRequestHeaders.Add(ApiProxyKeyGate.HeaderName, ProxyKey);
        client.DefaultRequestHeaders.Add(OwnerOriginGate.ForwardedProtoHeader, "https");
        client.DefaultRequestHeaders.Add(AccountAuthentication.SessionContextHeaderName, TestAuthenticationHandler.SessionContext.ToString("D"));
    }
}

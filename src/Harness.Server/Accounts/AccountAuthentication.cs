using System.Security.Claims;
using System.Xml.Linq;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MediaTypeHeaderValue = Microsoft.Net.Http.Headers.MediaTypeHeaderValue;
using Npgsql;

/// <summary>Marks a route whose caller may not yet hold the browser's session context (the bootstrap itself).</summary>
internal sealed class NoSessionContextAttribute : Attribute;

/// <summary>Marks a route that requires the account password to have been verified in the last five minutes.</summary>
internal sealed class RequireFreshAuthenticationAttribute : Attribute;

internal static class AccountAuthentication
{
    internal const string Scheme = "HarnessSession";
    internal const string CookieName = "__Host-Harness";
    internal const string AntiforgeryCookieName = "__Host-Harness-Antiforgery";
    internal const string AntiforgeryHeaderName = "X-Harness-Antiforgery";
    internal const string SessionContextHeaderName = "X-Harness-Session-Context";
    internal const string SessionContextQueryName = "sessionContext";
    internal const string PublicOriginSetting = "Accounts:PublicOrigin";

    internal static IServiceCollection AddHarnessAccounts(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton<IXmlRepository, PostgresKeyRepository>();
        services.AddDataProtection().SetApplicationName("Harness");
        services.AddSingleton<IConfigureOptions<KeyManagementOptions>, ConfigureKeyManagement>();

        services.TryAddScoped<IPasswordValidator<HarnessAccount>, HarnessPasswordValidator>();
        services.AddSingleton<IPasswordHasher<HarnessAccount>, PasswordHasher<HarnessAccount>>();
        services.AddSingleton<ILookupNormalizer, HarnessLookupNormalizer>();
        services.AddScoped<IUserClaimsPrincipalFactory<HarnessAccount>, HarnessClaimsFactory>();
        services.AddSingleton<IUserStore<HarnessAccount>, HarnessUserStore>();
        services.AddIdentityCore<HarnessAccount>(options =>
            {
                // HarnessPasswordValidator is the whole policy; the default validator is not registered.
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.Password.RequiredLength = 0;
                options.Password.RequiredUniqueChars = 0;
                options.Lockout.MaxFailedAccessAttempts = 10;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                options.Lockout.AllowedForNewUsers = true;
                options.User.RequireUniqueEmail = false;
                options.User.AllowedUserNameCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-";
                options.Tokens.PasswordResetTokenProvider = TokenOptions.DefaultProvider;
            })
            .AddSignInManager()
            .AddTokenProvider<DataProtectorTokenProvider<HarnessAccount>>(TokenOptions.DefaultProvider);
        services.Configure<DataProtectionTokenProviderOptions>(options => options.TokenLifespan = AccountStore.PasswordResetLifetime);

        services.AddSingleton<AccountAuthorityRegistry>();
        services.AddHostedService<AccountAuthorityMonitor>();
        services.AddSingleton<AccountStore>();
        services.AddSingleton<AccountRateLimits>();
        services.AddSingleton<SessionTicketStore>();
        services.AddSingleton<IPostConfigureOptions<CookieAuthenticationOptions>, ConfigureSessionCookie>();
        services.AddAuthentication(Scheme).AddCookie(Scheme, options =>
        {
            options.Cookie.Name = CookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.Path = "/";
            options.SlidingExpiration = false;
            options.ExpireTimeSpan = AccountSessionLimits.AbsoluteLifetime;
            options.Events = new CookieAuthenticationEvents
            {
                // A request that still carries the session cookie had a session; one without never signed in from this browser.
                OnRedirectToLogin = context => WriteRefusalAsync(context.HttpContext,
                    context.Request.Cookies.ContainsKey(CookieName) ? SessionRefusal.SessionEnded : SessionRefusal.NotSignedIn),
                OnRedirectToAccessDenied = context => WriteRefusalAsync(context.HttpContext, SessionRefusal.AdministratorRequired),
                OnRedirectToLogout = _ => Task.CompletedTask,
                OnRedirectToReturnUrl = _ => Task.CompletedTask
            };
        });
        services.AddAuthorization(options =>
        {
            options.AddPolicy(AccountPolicies.ActiveAccount, policy => policy.RequireAuthenticatedUser());
            options.AddPolicy(AccountPolicies.Administrator, policy => policy.RequireAuthenticatedUser().RequireRole(AccountRoles.Administrator));
            options.FallbackPolicy = options.GetPolicy(AccountPolicies.ActiveAccount);
        });
        services.AddAntiforgery(options =>
        {
            options.Cookie.Name = AntiforgeryCookieName;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Path = "/";
            options.HeaderName = AntiforgeryHeaderName;
        });
        // Antiforgery answers a request without TLS with an exception when its cookie must be secure. The only origin without TLS is
        // the computer itself (OwnerOriginGate.ReadPublicOrigin), where browsers keep secure cookies all the same, as the session's.
        services.AddOptions<AntiforgeryOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            if (OwnerOriginGate.ReadPublicOrigin(configuration)?.Scheme == Uri.UriSchemeHttp)
                options.Cookie = new LoopbackCookie { Name = options.Cookie.Name, SameSite = options.Cookie.SameSite, Path = options.Cookie.Path, HttpOnly = true, IsEssential = true };
        });
        return services;
    }

    /// <summary>A cookie that is always secure, without the policy that would refuse the loopback origin's plain connection.</summary>
    private sealed class LoopbackCookie : CookieBuilder
    {
        internal LoopbackCookie() => SecurePolicy = CookieSecurePolicy.None;

        public override CookieOptions Build(HttpContext context, DateTimeOffset expiresFrom)
        {
            var options = base.Build(context, expiresFrom);
            options.Secure = true;
            return options;
        }
    }

    /// <summary>Authentication, the request's identity, antiforgery and session-context checks, then authorization.</summary>
    internal static WebApplication UseHarnessAccounts(this WebApplication app)
    {
        app.UseAuthentication();
        app.Use(AccountRequestGate.InvokeAsync);
        app.UseAuthorization();
        return app;
    }

    internal static RouteHandlerBuilder RequireAdministrator(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(AccountPolicies.Administrator);

    internal static Task WriteRefusalAsync(HttpResponse response, int status, string code, string message)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        return response.WriteAsJsonAsync(new { error = message, code });
    }

    /// <summary>
    /// A session refusal as its caller can read it: the API's JSON for a client's request, and for a person's browser
    /// navigation (a download or capability link, the address bar, a redirect back from another site) a page with the
    /// same status. The page is constant text: it repeats nothing from the request.
    /// </summary>
    internal static Task WriteRefusalAsync(HttpContext context, SessionRefusal refusal)
    {
        var response = context.Response;
        if (!IsNavigation(context.Request)) return WriteRefusalAsync(response, refusal.Status, refusal.Code, refusal.Message);
        response.StatusCode = refusal.Status;
        response.ContentType = "text/html; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        // The address may carry a capability, and the page needs nothing: no script, style or other resource, so it
        // also satisfies the web proxy's policy (deploy/nginx-security-headers.conf), which every response carries too.
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; base-uri 'none'; form-action 'none'";
        return response.WriteAsync($"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="color-scheme" content="light dark"><title>{refusal.PageTitle} · Harness</title></head>
            <body><main><h1>{refusal.PageTitle}</h1><p>{refusal.PageText}</p><p><a href="/">{(refusal.Status == StatusCodes.Status401Unauthorized ? "Sign in to Harness" : "Open Harness")}</a></p></main></body></html>
            """);
    }

    // Browsers say so themselves (Sec-Fetch-Mode); one that sends no fetch metadata is judged by a GET that prefers HTML.
    private static bool IsNavigation(HttpRequest request)
    {
        var mode = request.Headers["Sec-Fetch-Mode"];
        if (mode.Count > 0) return mode.Count == 1 && mode[0] == "navigate";
        if (!HttpMethods.IsGet(request.Method) || !MediaTypeHeaderValue.TryParseList(request.Headers.Accept, out var accepted)) return false;
        MediaTypeHeaderValue? preferred = null;
        foreach (var type in accepted)
            if (preferred is null || (type.Quality ?? 1) > (preferred.Quality ?? 1)) preferred = type;
        return preferred is not null && preferred.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// One refusal of a browser session's request. The page title and text are trusted HTML text written here, never
/// request data: keep them free of markup characters.
/// </summary>
internal sealed record SessionRefusal(int Status, string Code, string Message, string PageTitle, string PageText)
{
    internal static readonly SessionRefusal NotSignedIn = new(StatusCodes.Status401Unauthorized, "authentication_required", "Sign in to continue.",
        "Not signed in to Harness", "This browser is not signed in to Harness. Sign in to continue.");
    internal static readonly SessionRefusal SessionEnded = NotSignedIn with
    {
        PageTitle = "Your Harness session ended",
        PageText = "Your Harness session ended. Sign in again to continue."
    };
    internal static readonly SessionRefusal AdministratorRequired = new(StatusCodes.Status403Forbidden, "administrator_required", "This requires an Administrator.",
        "Administrator required", "This requires an Administrator, and this browser is signed in to Harness with an account that is not one.");
    internal static readonly SessionRefusal ContextMismatch = new(StatusCodes.Status409Conflict, "session_context_mismatch",
        "This page belongs to an earlier session. Reload to continue.",
        "This link is out of date", "This link belongs to an earlier Harness session. Open Harness and follow the link again from there.");
    internal static readonly SessionRefusal FreshAuthenticationRequired = new(StatusCodes.Status403Forbidden, "fresh_authentication_required",
        "Confirm your password to continue.",
        "Confirm your password", "This needs your password confirmed in the last five minutes. Open Harness, confirm your password there and try again.");
    internal static readonly SessionRefusal AntiforgeryFailed = new(StatusCodes.Status400BadRequest, "antiforgery_failed",
        "This page's security token is out of date. Reload and try again.",
        "This page is out of date", "This page’s security token is out of date. Open Harness and try again.");
}

/// <summary>
/// The per-request boundary between authentication and authorization. Publishes the immutable request
/// identity, links the request to live authority, and refuses a browser request that lacks the session
/// context it started with or an antiforgery token. Machine routes carry their own proofs and never pass
/// through here with browser authority.
/// </summary>
internal static class AccountRequestGate
{
    internal static async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (!OwnerOriginGate.IsCovered(context.Request.Path))
        {
            await next(context);
            return;
        }

        var endpoint = context.GetEndpoint();
        var user = context.User;
        var authenticated = user.Identity?.IsAuthenticated == true;
        var authority = context.Items.TryGetValue(SessionTicketStore.AuthorityItem, out var item) ? item as SessionAuthority : null;
        if (authenticated)
        {
            if (authority is null)
            {
                // A valid cookie always comes with authority read from PostgreSQL. Anything else is a defect.
                await AccountAuthentication.WriteRefusalAsync(context, SessionRefusal.SessionEnded);
                return;
            }
            context.RequestServices.GetRequiredService<CurrentIdentity>().Set(new CurrentUser(authority.UserId, authority.DisplayName, authority.Role));

            if (endpoint?.Metadata.GetMetadata<NoSessionContextAttribute>() is null && !HasSessionContext(context, authority))
            {
                await AccountAuthentication.WriteRefusalAsync(context, SessionRefusal.ContextMismatch);
                return;
            }
            // A User on an Administrator's route is refused by authorization, not asked for a password first.
            if (endpoint?.Metadata.GetMetadata<RequireFreshAuthenticationAttribute>() is not null
                && (authority.Role == AccountRoles.Administrator
                    || !endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(data => data.Policy == AccountPolicies.Administrator))
                && context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow() - authority.LastAuthenticatedAt > AccountSessionLimits.FreshAuthenticationWindow)
            {
                await AccountAuthentication.WriteRefusalAsync(context, SessionRefusal.FreshAuthenticationRequired);
                return;
            }
        }

        if (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method)
            || HttpMethods.IsPatch(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method))
        {
            var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
            try { await antiforgery.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException)
            {
                await AccountAuthentication.WriteRefusalAsync(context, SessionRefusal.AntiforgeryFailed);
                return;
            }
        }

        if (authority is null)
        {
            await next(context);
            return;
        }

        // Every in-flight authenticated request, including a stream, ends with its session's authority.
        var registry = context.RequestServices.GetRequiredService<AccountAuthorityRegistry>();
        var handle = registry.Register(authority.SessionId, authority.UserId);
        context.Items[AccountAuthorityRegistry.HandleItem] = handle;
        var originalAbort = context.RequestAborted;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(originalAbort, handle.Cancellation.Token);
        context.RequestAborted = linked.Token;
        try
        {
            // A revoke between the authentication read and this registration found no handle to cancel. Only then is
            // durable authority read again; the ordinary request costs a comparison.
            if (registry.InvalidationSequence != authority.InvalidationSequence && await EndedSinceAuthenticationAsync(context, authority))
            {
                await AccountAuthentication.WriteRefusalAsync(context, SessionRefusal.SessionEnded);
                return;
            }
            await next(context);
        }
        catch (OperationCanceledException) when (handle.Cancellation.IsCancellationRequested && !originalAbort.IsCancellationRequested
            && !context.Response.HasStarted)
        {
            // Its session's authority stopped it, not the browser. A recheck that could not reach the database stops requests
            // too, so only a session that durably ended is answered as ended, which signs the page out.
            context.RequestAborted = originalAbort;
            var ended = false;
            try { ended = await EndedSinceAuthenticationAsync(context, authority); }
            catch (Exception failure) when (failure is NpgsqlException or TimeoutException) { /* Still unreachable: still unconfirmed. */ }
            context.Response.Clear();
            if (ended) await AccountAuthentication.WriteRefusalAsync(context, SessionRefusal.SessionEnded);
            else await ApiErrors.WriteAsync(context.Response, StatusCodes.Status503ServiceUnavailable,
                "Harness could not confirm your session and stopped this request. Check what was saved before trying again.");
        }
        finally
        {
            context.RequestAborted = originalAbort;
            registry.Unregister(handle);
        }
    }

    private static async Task<bool> EndedSinceAuthenticationAsync(HttpContext context, SessionAuthority authority)
    {
        var connectionString = ConfigurationValue.Required(
            context.RequestServices.GetRequiredService<IConfiguration>().GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        return (await SessionAuthorityCheck.ReadEndedAsync(connectionString, [authority.SessionId], now, context.RequestAborted)).Count > 0;
    }

    private static bool HasSessionContext(HttpContext context, SessionAuthority authority)
    {
        var request = context.Request;
        var supplied = request.Headers[AccountAuthentication.SessionContextHeaderName];
        if (supplied.Count == 0 && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
            supplied = request.Query[AccountAuthentication.SessionContextQueryName];
        return supplied.Count == 1 && Guid.TryParse(supplied[0], out var value) && value == authority.SessionId;
    }
}

/// <summary>Data Protection keys live with the database they protect, and are encrypted by the operator key when one is set.</summary>
internal sealed class PostgresKeyRepository(IConfiguration configuration) : IXmlRepository
{
    private string _connectionString => ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var connection = new NpgsqlConnection(OwnerDb.Resolve(_connectionString));
        connection.Open();
        using var command = new NpgsqlCommand("SELECT xml FROM data_protection_keys ORDER BY created_at", connection);
        using var reader = command.ExecuteReader();
        var elements = new List<XElement>();
        while (reader.Read()) elements.Add(XElement.Parse(reader.GetString(0)));
        return elements;
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        using var connection = new NpgsqlConnection(OwnerDb.Resolve(_connectionString));
        connection.Open();
        using var command = new NpgsqlCommand("INSERT INTO data_protection_keys (friendly_name, xml) VALUES (@name, @xml)", connection);
        command.Parameters.AddWithValue("name", friendlyName);
        command.Parameters.AddWithValue("xml", element.ToString(SaveOptions.DisableFormatting));
        command.ExecuteNonQuery();
    }
}

internal sealed class ConfigureKeyManagement(IXmlRepository repository, CredentialProtector protector) : IConfigureOptions<KeyManagementOptions>
{
    public void Configure(KeyManagementOptions options)
    {
        options.XmlRepository = repository;
        if (protector.Configured) options.XmlEncryptor = new CredentialProtectorXmlEncryptor(protector);
    }
}

internal sealed class CredentialProtectorXmlEncryptor(CredentialProtector protector) : IXmlEncryptor
{
    internal const string AssociatedData = "harness:data-protection-key:v1";

    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        var element = new XElement("encryptedKey", Convert.ToBase64String(protector.Protect(bytes, AssociatedData)));
        return new EncryptedXmlInfo(element, typeof(CredentialProtectorXmlDecryptor));
    }
}

internal sealed class CredentialProtectorXmlDecryptor(IServiceProvider services) : IXmlDecryptor
{
    private const int MaximumKeyBytes = 64 * 1024;

    public XElement Decrypt(XElement encryptedElement)
    {
        var protector = services.GetRequiredService<CredentialProtector>();
        var bytes = protector.Unprotect(Convert.FromBase64String(encryptedElement.Value), CredentialProtectorXmlEncryptor.AssociatedData, MaximumKeyBytes);
        return XElement.Parse(System.Text.Encoding.UTF8.GetString(bytes));
    }
}

/// <summary>
/// Limits before expensive work: per client address and per normalized username, independently of account
/// lockout, so unknown names and invitation guessing cannot exhaust hashing or enumerate accounts.
/// </summary>
internal sealed class AccountRateLimits : IDisposable
{
    private readonly System.Threading.RateLimiting.PartitionedRateLimiter<string> _limiter =
        System.Threading.RateLimiting.PartitionedRateLimiter.Create<string, string>(key =>
            System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(key, static partition => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = partition.StartsWith("name:", StringComparison.Ordinal) ? 20 : 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));

    internal bool TryAcquire(HttpContext context, string purpose, string? normalizedUsername)
    {
        using var address = _limiter.AttemptAcquire($"addr:{purpose}:{ClientAddress(context)}");
        if (!address.IsAcquired) return false;
        if (normalizedUsername is null) return true;
        using var name = _limiter.AttemptAcquire($"name:{purpose}:{normalizedUsername}");
        return name.IsAcquired;
    }

    // X-Real-IP is replaced by NGINX; only a request that passed the proxy-key gate reaches here.
    internal static string ClientAddress(HttpContext context)
    {
        var forwarded = context.Request.Headers["X-Real-IP"];
        return forwarded.Count == 1 && !string.IsNullOrEmpty(forwarded[0])
            ? forwarded[0]!
            : context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    public void Dispose() => _limiter.Dispose();
}

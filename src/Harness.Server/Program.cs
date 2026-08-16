using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<CurrentIdentity>();
builder.Services.AddHostedService<DatabaseInitializer>();
builder.Services.AddSingleton(sp => LlamaCppSettings.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(sp => WorkspaceSettings.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(sp => CompactionSettings.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddHttpClient("llama.cpp", client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddHttpClient("compaction.llama.cpp", client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddSingleton<ProviderStatusProbe>();
builder.Services.AddSingleton<LlamaCppContextService>();
builder.Services.AddSingleton<LlamaCppCompactionService>();
builder.Services.AddSingleton<ConversationContextService>();
builder.Services.AddSingleton<AssistantDeltaBroadcaster>();
builder.Services.AddSingleton<RunCancellationCoordinator>();
builder.Services.AddHostedService<RunWorker>();

var app = builder.Build();

app.MapGet("/api/health/live", () => Results.Ok(new { status = "live" }));

app.MapGet("/api/health/ready", async (IConfiguration configuration, ILogger<Program> logger, CancellationToken cancellationToken) =>
{
    var connectionString = configuration.GetConnectionString("Postgres");

    if (string.IsNullOrWhiteSpace(connectionString))
    {
        logger.LogWarning("PostgreSQL connection string is not configured");
        return Results.Json(
            new { status = "not_ready", database = "unavailable" },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    try
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT 1", connection);
        await command.ExecuteScalarAsync(cancellationToken);

        return Results.Ok(new { status = "ready", database = "ready" });
    }
    catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
    {
        logger.LogWarning(exception, "PostgreSQL readiness check failed");
        return Results.Json(
            new { status = "not_ready", database = "unavailable" },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

app.MapGet("/api/provider/status", async (
    ProviderStatusProbe probe,
    LlamaCppContextService contextService,
    LlamaCppSettings settings,
    CancellationToken cancellationToken) =>
{
    var statusTask = probe.GetStatusAsync(cancellationToken);
    var metadataTask = contextService.GetMetadataAsync(cancellationToken);
    await Task.WhenAll(statusTask, metadataTask);
    var metadata = await metadataTask;
    var capability = metadata.Capability;
    var compatibility = metadata.Compatibility;
    return Results.Ok(new
    {
        provider = "llama.cpp",
        model = settings.Model,
        status = await statusTask,
        contextMaximum = capability.ContextMaximum,
        contextCapabilityStatus = capability.Status,
        compatibilityStatus = compatibility.Status,
        reservedCompletionTokens = settings.ReservedCompletionTokens,
        exactPromptCountingStatus = "not_probed"
    });
});

app.MapGet("/api/me", (CurrentIdentity currentIdentity) => Results.Ok(currentIdentity.User));

app.MapHarnessFeatures();

app.Run();

public partial class Program;

using System.Security.Cryptography;

/// <summary>A private, owner-managed voice binding on the Devices surface.</summary>
internal static class EsphomeVoiceEndpoints
{
    internal sealed record SaveEsphomeVoiceDeviceRequest(
        string? Name, string? Host, int? Port, Guid AgentId, Guid ConversationId, bool? Enabled,
        string[]? DisabledTools, bool? ActiveMemory, string? ActiveMemorySummarize,
        string[]? StopPhrases, string? EncryptionKey, Guid? ExpectedRevision = null,
        bool? ContinuousListening = null, bool? RequireAgentName = null, int? EndSilenceMs = null);

    private static readonly (string Name, string Group, string Label)[] VoiceTools =
        ChannelToolSwitches.Catalog.Where(tool => tool.Group != "Cloak").ToArray();

    internal static void MapEsphomeVoiceDevices(this WebApplication app)
    {
        app.MapGet("/api/devices/voice", ListAsync);
        app.MapGet("/api/devices/voice/tools", static (CurrentIdentity identity) =>
        {
            _ = identity.User;
            return Results.Ok(new { tools = VoiceTools.Select(tool => new { tool.Name, tool.Group, tool.Label }) });
        });
        app.MapGet("/api/devices/voice/conversations", static async (Guid agentId, Guid? deviceId, CurrentIdentity identity,
            EsphomeVoiceStore store, CancellationToken token) =>
            Results.Ok(await store.ListConversationsAsync(identity.User.Id, agentId, deviceId, token)));
        app.MapPost("/api/devices/voice", CreateAsync);
        app.MapPut("/api/devices/voice/{id:guid}", UpdateAsync);
        app.MapDelete("/api/devices/voice/{id:guid}", DeleteAsync);
    }

    private static object View(EsphomeVoiceRegistration item, EsphomeVoicePresence presence)
    {
        var state = item.Enabled ? presence.Read(item.Id, item.Revision) : ("disabled",
            item.NeedsPrivateConversation ? "Choose a private Chat conversation before enabling this satellite." : null);
        return new
        {
            item.Id,
            item.Name,
            item.Host,
            item.Port,
            item.AgentId,
            item.ConversationId,
            item.Enabled,
            item.DisabledTools,
            item.ActiveMemory,
            item.ActiveMemorySummarize,
            item.StopPhrases,
            item.Revision,
            item.ContinuousListening,
            item.RequireAgentName,
            item.EndSilenceMs,
            hasEncryptionKey = true,
            status = state.Item1,
            lastError = state.Item2
        };
    }

    private static async Task<IResult> ListAsync(CurrentIdentity identity, EsphomeVoiceStore store, EsphomeVoicePresence presence,
        CancellationToken token) =>
        Results.Ok(new { devices = (await store.ListAsync(identity.User.Id, token)).Select(item => View(item, presence)) });

    private static Task<IResult> CreateAsync(SaveEsphomeVoiceDeviceRequest request, CurrentIdentity identity,
        EsphomeVoiceStore store, EsphomeVoicePresence presence, CancellationToken token) =>
        SaveAsync(Guid.NewGuid(), request, identity.User.Id, create: true, store, presence, token);

    private static Task<IResult> UpdateAsync(Guid id, SaveEsphomeVoiceDeviceRequest request, CurrentIdentity identity,
        EsphomeVoiceStore store, EsphomeVoicePresence presence, CancellationToken token) =>
        SaveAsync(id, request, identity.User.Id, create: false, store, presence, token);

    private static async Task<IResult> SaveAsync(Guid id, SaveEsphomeVoiceDeviceRequest request, Guid owner, bool create,
        EsphomeVoiceStore store, EsphomeVoicePresence presence, CancellationToken token)
    {
        byte[]? plaintext = null;
        try
        {
            if (!create && (request.ExpectedRevision is null || request.ExpectedRevision == Guid.Empty))
                throw new EsphomeVoiceSaveException(StatusCodes.Status400BadRequest, "An expected revision is required.");
            var input = Normalize(request);
            if (create || request.EncryptionKey is not null)
                plaintext = EsphomeVoiceStore.ParseKey(request.EncryptionKey);
            var row = await store.SaveAsync(owner, id, input, plaintext, create, request.ExpectedRevision, token);
            if (row is null) return ApiErrors.NotFound("voice device");
            return create
                ? Results.Json(View(row, presence), statusCode: StatusCodes.Status201Created)
                : Results.Ok(View(row, presence));
        }
        catch (EsphomeVoiceSaveException error)
        {
            return Results.Json(new { error = error.Message }, statusCode: error.StatusCode);
        }
        catch (ChannelManagementValidationException error)
        {
            return Results.BadRequest(new { error = error.Message });
        }
        catch (CredentialProtectionException)
        {
            return Results.Json(new { error = "Voice device credential storage is unavailable. An Administrator must configure the credential key." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        finally
        {
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal static EsphomeVoiceInput Normalize(SaveEsphomeVoiceDeviceRequest request)
    {
        static EsphomeVoiceSaveException Invalid(string message) => new(StatusCodes.Status400BadRequest, message);
        var name = request.Name?.Trim() ?? "";
        if (name.Length is < 1 or > 80 || name.Any(char.IsControl))
            throw Invalid("Give the voice device a name of 1 to 80 characters.");
        var host = request.Host?.Trim() ?? "";
        if (EsphomeVoiceStore.ParsePrivateAddress(host) is null ||
            request.Port is { } port && port != EsphomeVoiceStore.StandardPort)
            throw Invalid("Enter the device's private IPv4 address. ESPHome uses port 6053.");
        if (request.AgentId == Guid.Empty || request.ConversationId == Guid.Empty)
            throw Invalid("Choose an agent and one of its private conversations.");
        if (request.DisabledTools is { } requested &&
            (requested.Length > ChannelToolSwitches.MaximumDisabled ||
             requested.Any(name => !VoiceTools.Any(tool => tool.Name == name))))
            throw Invalid("One or more tool restrictions do not apply to this voice device.");
        var disabled = request.DisabledTools is null
            ? VoiceTools.Select(tool => tool.Name).ToArray()
            : ChannelToolSwitches.Normalize(request.DisabledTools, out _);
        var memory = request.ActiveMemory == true;
        if (memory && disabled.Contains(MemoryTools.SearchName, StringComparer.Ordinal))
            throw Invalid("Active memory requires the Search memory tool to be enabled on this binding.");
        if (!ActiveMemorySettings.TryParseApiSummarize(request.ActiveMemorySummarize, out var summarize))
            throw Invalid("Summarize with model must be agent, on, or off.");
        var stop = request.StopPhrases is null ? ChannelVoiceStopWord.DefaultPhrases
            : ChannelVoiceStopWord.NormalizePhrases(request.StopPhrases) ?? ChannelVoiceStopWord.DefaultPhrases;
        return new(name, host, EsphomeVoiceStore.StandardPort, request.AgentId, request.ConversationId,
            request.Enabled ?? true, disabled, memory, ActiveMemorySettings.ApiSummarize(summarize), stop,
            request.ContinuousListening, request.RequireAgentName, request.EndSilenceMs);
    }

    private static async Task<IResult> DeleteAsync(Guid id, Guid? expectedRevision, CurrentIdentity identity, EsphomeVoiceStore store,
        EsphomeVoicePresence presence, CancellationToken token)
    {
        var owner = identity.User.Id;
        try
        {
            if (!await store.DeleteAsync(owner, id, expectedRevision, token)) return ApiErrors.NotFound("voice device");
        }
        catch (EsphomeVoiceSaveException error)
        {
            return Results.Json(new { error = error.Message }, statusCode: error.StatusCode);
        }
        presence.Remove(id);
        return Results.NoContent();
    }
}

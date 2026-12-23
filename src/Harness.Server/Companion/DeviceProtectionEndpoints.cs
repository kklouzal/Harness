// Device protections' owner routes (docs/companion.md#device-protections): a device's approved folders and the answer to a pending
// confirmation. Each acts on the signed-in account's own devices and conversations; another account's look like ones that
// do not exist.
internal static class DeviceProtectionEndpoints
{
    internal sealed record ApprovedFoldersRequest(long? ExpectedRevision, IReadOnlyList<string?>? Folders);

    internal sealed record ConfirmationAnswer(string? Decision, string? Folder);

    internal static void MapDeviceProtections(this WebApplication app)
    {
        app.MapGet("/api/devices/{id:guid}/approved-folders", async (Guid id, CurrentIdentity identity, DeviceConfirmationService confirmations,
            CancellationToken token) => await HandleAsync(async () =>
                await DeviceApprovedFolders.ReadAsync(confirmations.ConnectionString, identity.User.Id, id, token) is { } folders
                    ? Results.Ok(View(folders)) : DeviceNotFound()));
        app.MapPut("/api/devices/{id:guid}/approved-folders", async (Guid id, ApprovedFoldersRequest request, CurrentIdentity identity,
            DeviceConfirmationService confirmations, CancellationToken token) => await HandleAsync(async () =>
            {
                if (request.ExpectedRevision is not ({ } expected and >= 0))
                    throw DeviceConfirmationException.Invalid("expectedRevision", "expectedRevision must be the revision the folders were read at.");
                if (request.Folders is not { } folders) throw DeviceConfirmationException.Invalid("folders", "folders must be a list of paths.");
                return await DeviceApprovedFolders.ReplaceAsync(confirmations.ConnectionString, identity.User.Id, id, expected, folders, token) is { } replaced
                    ? Results.Ok(View(replaced)) : DeviceNotFound();
            }));
        app.MapGet("/api/conversations/{id:guid}/device-confirmations/{confirmationId:guid}", async (Guid id, Guid confirmationId,
            CurrentIdentity identity, DeviceConfirmationService confirmations, CancellationToken token) =>
            await HandleAsync(async () => Results.Ok(new
            {
                id = confirmationId,
                status = await confirmations.ReadStatusAsync(identity.User.Id, id, confirmationId, token)
            })));
        app.MapPost("/api/conversations/{id:guid}/device-confirmations/{confirmationId:guid}", async (Guid id, Guid confirmationId,
            ConfirmationAnswer answer, CurrentIdentity identity, DeviceConfirmationService confirmations, CancellationToken token) =>
            await HandleAsync(async () => Results.Ok(new
            {
                id = confirmationId,
                status = await confirmations.AnswerAsync(identity.User.Id, id, confirmationId, answer.Decision, answer.Folder, "web", null, token)
            })));
    }

    internal static object View(DeviceApprovedFolders.DeviceFolders folders) => new
    {
        deviceId = folders.DeviceId,
        os = folders.Os,
        home = folders.Home,
        folders = folders.Folders.Select(folder => new { path = folder.Path, createdBy = folder.CreatedBy, createdAt = folder.CreatedAt }).ToArray(),
        defaults = folders.Defaults,
        maxFolders = DeviceApprovedFolders.MaxFolders,
        revision = folders.Revision
    };

    private static IResult DeviceNotFound() => Results.NotFound(new { error = "This device does not exist.", code = "not_found" });

    private static async Task<IResult> HandleAsync(Func<Task<IResult>> operation)
    {
        try { return await operation(); }
        catch (DeviceConfirmationException failure)
        {
            // 400 names the field at fault; the others carry a stable code.
            return failure.HttpStatus == StatusCodes.Status400BadRequest
                ? Results.Json(new { error = failure.Message, field = failure.Field }, statusCode: StatusCodes.Status400BadRequest)
                : Results.Json(new { error = failure.Message, code = failure.Code }, statusCode: failure.HttpStatus);
        }
    }
}

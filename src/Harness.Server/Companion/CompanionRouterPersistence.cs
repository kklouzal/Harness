internal sealed class CompanionRouterPersistence(
    IConfiguration configuration, CompanionInstanceStore instances, CompanionDeviceStore devices, CompanionTrustView trust, CompanionPayloadStore payloads)
    : ICompanionRouterPersistence
{
    public async Task<CompanionWelcomeContext> GetWelcomeContextAsync(string os, string architecture, string version, CancellationToken cancellationToken)
    {
        var instance = await instances.GetInstanceAsync(cancellationToken);
        var document = trust.Document;
        return new CompanionWelcomeContext(
            instance.CompanionUrl,
            instance.HarnessUrl,
            document?.Generations.Max(item => item.Generation) ?? instance.TrustGeneration,
            document?.Phase ?? instance.TransitionPhase,
            UpdateOffer(os, architecture, version));
    }

    // Exactly one version per platform and architecture: the one this image carries. A lower
    // version is offered too; the parent's version is authoritative after a rollback (section 18.1).
    private CompanionUpdateOffer? UpdateOffer(string platform, string architecture, string version)
    {
        var manifest = payloads.Manifest;
        if (manifest is null || string.Equals(manifest.Version, version, StringComparison.Ordinal)) return null;
        var entry = payloads.Find(platform, architecture);
        return entry is null ? null : new CompanionUpdateOffer(manifest.Version, entry.Sha256, entry.Size, entry.Format);
    }

    public Task<bool> ApplyHelloAsync(Guid ownerUserId, Guid deviceId, DeviceHelloUpdate update, DateTimeOffset now, CancellationToken cancellationToken) =>
        devices.ApplyHelloAsync(ownerUserId, deviceId, update, now, cancellationToken);

    public Task ApplyDeviceStateAsync(Guid ownerUserId, Guid deviceId, DeviceStateUpdate update, DateTimeOffset now, CancellationToken cancellationToken) =>
        devices.ApplyDeviceStateAsync(ownerUserId, deviceId, update, now, cancellationToken);

    public Task TouchLastSeenAsync(Guid ownerUserId, Guid deviceId, DateTimeOffset now, CancellationToken cancellationToken) =>
        devices.TouchLastSeenAsync(ownerUserId, deviceId, now, cancellationToken);

    public Task<MissedNotifications> ReadMissedNotificationsAsync(Guid ownerUserId, long? lastEventId, CancellationToken cancellationToken) =>
        UserNotificationReader.ReadMissedAsync(ConnectionString, ownerUserId, lastEventId, cancellationToken);

    public async Task<UserNotification?> ReadNotificationAsync(Guid ownerUserId, long eventId, CancellationToken cancellationToken) =>
        (await UserNotificationReader.ReadAsync(ConnectionString, ownerUserId, [eventId], cancellationToken)).SingleOrDefault();

    private string ConnectionString => ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
}

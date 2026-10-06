// The provider and template controls are read together from the immutable run
// request or current owned conversation; an exact budget must use both.
internal sealed record GoalLedgerMainRequest(ProviderConfig Provider,
    HarnessPromptMeasurementOptions MeasurementOptions);

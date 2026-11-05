
internal interface IClaudeCodeRuntime
{
    Task<ClaudeCodeCatalog> ReadCatalogAsync(ProviderConfig provider, CancellationToken cancellationToken);
    Task<ProviderAuthenticationStatus> ReadAuthenticationAsync(ProviderConfig provider, CancellationToken cancellationToken);
    Task<HarnessTurnResult> ExecuteAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken);
    Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken cancellationToken);
}

// The native worker's side (Execution/NativeWorkerHost.cs): this launches the CLI, so it runs only in an owner's
// Pod. The server speaks to it through ClaudeCodeWorkerProviderAdapter, which declares the descriptor below.
internal sealed class ClaudeCodeProviderAdapter(IClaudeCodeRuntime runtime, IClaudeCodeAccountService accounts) :
    IProviderTurnExecutor, IProviderNativeContinuationCapability, IProviderModelCatalogCapability,
    IProviderHealthCapability, IProviderAuthenticationCapability, INativeAccountOperations
{
    internal const string ProviderTypeName = ProviderTypes.ClaudeCode;
    internal static readonly ProviderPluginDescriptor PluginDescriptor = new(ProviderTypeName, "Claude Code",
        ProviderCapabilities.Chat | ProviderCapabilities.Streaming | ProviderCapabilities.Tools
        | ProviderCapabilities.InlineToolExecution | ProviderCapabilities.NativeContinuation
        | ProviderCapabilities.ModelCatalog | ProviderCapabilities.ReasoningEffortSelection
        | ProviderCapabilities.Health | ProviderCapabilities.Authentication | ProviderCapabilities.InteractiveAuthentication, []);
    public string ProviderType => ProviderTypeName;
    public bool SupportsImageToolResults => true;

    public async Task<HarnessProviderModelSupport> GetModelSupportAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        var model = ClaudeCodeProtocol.Selected(await runtime.ReadCatalogAsync(provider, cancellationToken), provider.Model);
        // Native custom rows do not establish media support. The selected native
        // Claude catalog supplies recognized models; native owns image admission.
        return new(model?.Qualified == true, false);
    }

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        (await runtime.ReadCatalogAsync(provider, cancellationToken)).Models.Select(model => new ProviderModel(
            model.Id, Name: model.ResolvedModel, DisplayName: model.DisplayName,
            Description: model.Description, SupportedReasoningEfforts: model.Efforts,
            IsDefault: model.Id == "default")).ToArray();

    public Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        runtime.ReadAuthenticationAsync(provider, cancellationToken);

    public Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(CancellationToken cancellationToken) =>
        accounts.ReadAuthenticationAsync(cancellationToken);
    public Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(CancellationToken cancellationToken) =>
        accounts.StartAuthenticationAsync(cancellationToken);
    public Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(string loginId, TimeSpan wait, CancellationToken cancellationToken) =>
        accounts.PollAuthenticationAsync(loginId, wait, cancellationToken);
    public Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(string loginId, CancellationToken cancellationToken) =>
        accounts.CancelAuthenticationAsync(loginId, cancellationToken);
    public Task<ProviderAuthenticationCompletion> SubmitAuthenticationCodeAsync(string loginId, string authorizationCode, CancellationToken cancellationToken) =>
        accounts.SubmitAuthenticationCodeAsync(loginId, authorizationCode, cancellationToken);

    public Task EraseAccountAsync(CancellationToken cancellationToken) => accounts.EraseAccountAsync(cancellationToken);
    internal Task<long?> FenceExternalSignInAsync(CancellationToken cancellationToken) => accounts.FenceExternalSignInAsync(cancellationToken);
    internal void ReleaseExternalSignInFence(long generation) => accounts.ReleaseExternalSignInFence(generation);

    public async Task<ProviderHealthStatus> GetHealthAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        new((await runtime.ReadAuthenticationAsync(provider, cancellationToken)).Authenticated
            ? ProviderHealthState.Reachable : ProviderHealthState.Unavailable);

    public async Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        var auth = await runtime.ReadAuthenticationAsync(provider, cancellationToken);
        if (!auth.Authenticated) throw new ProviderUnavailableException("Claude native authentication is required.");
        // Native auth status does not prove a unique account plus organization
        // identity. Until that contract exists, even an email remains runtime-
        // scoped; a restart cannot inherit an ambiguously authenticated session.
        return await runtime.GetContinuationScopeAsync(provider, cancellationToken);
    }

    public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken) =>
        runtime.ExecuteAsync(provider, request, cancellationToken);
}

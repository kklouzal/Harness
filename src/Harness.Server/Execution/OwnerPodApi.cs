using System.Text.Json;

/// <summary>What the coordinator observed of a Pod. `Terminated` means every container has a terminated state.</summary>
internal sealed record OwnerPodObservation(string Name, string Uid, Guid Owner, Guid Generation, string Phase, bool Terminated, bool AllRunning, string? WaitingReason, string Role = OwnerPodTemplate.RoleOwner, bool AnyTerminated = false);

/// <summary>The narrow Kubernetes surface of owner Pods. Deletion always names the exact UID.</summary>
internal interface IOwnerPodApi
{
    Task<string> CreatePodAsync(Guid owner, Guid generation, CancellationToken cancellationToken);
    /// <summary>The Claude sign-in Pod (spec 13.1). No durable row claims it: a restarted server finds it unclaimed and deletes it.</summary>
    Task<string> CreateSignInPodAsync(Guid owner, Guid signIn, CancellationToken cancellationToken);
    Task<OwnerPodObservation?> GetPodAsync(string name, CancellationToken cancellationToken);
    Task<IReadOnlyList<OwnerPodObservation>> ListPodsAsync(CancellationToken cancellationToken);
    Task DeletePodAsync(string name, string uid, CancellationToken cancellationToken);
    Task ApplyNetworkAllowlistAsync(Guid owner, IReadOnlyList<string> ranges, CancellationToken cancellationToken);
    /// <summary>The owner's policy object goes with the account. Absent already is fine.</summary>
    Task DeleteNetworkAllowlistAsync(Guid owner, CancellationToken cancellationToken);
}

internal sealed class KubernetesOwnerPodApi(OwnerRuntimeSettings settings, KubernetesApiClient kubernetes) : IOwnerPodApi
{
    internal const string NamespacePolicyName = "harness-owner-pods";
    internal static readonly TimeSpan PolicyVerdictWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PolicyPollInterval = TimeSpan.FromMilliseconds(200);

    private string Pods => $"/api/v1/namespaces/{settings.Namespace}/pods";
    private string Policies => $"/apis/cilium.io/v2/namespaces/{settings.Namespace}/ciliumnetworkpolicies";

    public async Task<string> CreatePodAsync(Guid owner, Guid generation, CancellationToken cancellationToken)
    {
        var name = OwnerRuntimeSettings.PodName(owner, generation);
        // A create that timed out may still have happened: the deterministic name finds it, so no second Pod exists.
        await kubernetes.CreateAsync(Pods, OwnerPodTemplate.Build(settings, owner, generation), cancellationToken);
        var created = await GetPodAsync(name, cancellationToken)
            ?? throw new InvalidOperationException("The owner Pod disappeared right after creation.");
        return created.Uid;
    }

    public async Task<string> CreateSignInPodAsync(Guid owner, Guid signIn, CancellationToken cancellationToken)
    {
        var name = OwnerRuntimeSettings.SignInPodName(owner, signIn);
        await kubernetes.CreateAsync(Pods, OwnerPodTemplate.BuildSignIn(settings, owner, signIn), cancellationToken);
        var created = await GetPodAsync(name, cancellationToken)
            ?? throw new InvalidOperationException("The sign-in Pod disappeared right after creation.");
        return created.Uid;
    }

    public async Task<OwnerPodObservation?> GetPodAsync(string name, CancellationToken cancellationToken)
    {
        using var document = await kubernetes.GetAsync($"{Pods}/{name}", cancellationToken);
        return document is null ? null : Observe(document.RootElement);
    }

    public async Task<IReadOnlyList<OwnerPodObservation>> ListPodsAsync(CancellationToken cancellationToken)
    {
        var selector = Uri.EscapeDataString($"{OwnerPodTemplate.ManagedByLabel}={OwnerPodTemplate.ManagedByValue}");
        using var document = await kubernetes.GetAsync($"{Pods}?labelSelector={selector}", cancellationToken)
            ?? throw new InvalidOperationException("The execution namespace does not exist.");
        var observed = new List<OwnerPodObservation>();
        foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
            if (Observe(item) is { } pod) observed.Add(pod);
        return observed;
    }

    public Task DeletePodAsync(string name, string uid, CancellationToken cancellationToken) =>
        kubernetes.DeleteWithUidAsync($"{Pods}/{name}", uid, cancellationToken);

    // Before any owner Pod is admitted (spec 14.5): the namespace's rules must really be in force, since a Pod is default-allow
    // without them. An empty list has no object: Cilium refuses a rule with no egress, and the namespace's rule already says all of it.
    public async Task ApplyNetworkAllowlistAsync(Guid owner, IReadOnlyList<string> ranges, CancellationToken cancellationToken)
    {
        await RequireValidPolicyAsync(NamespacePolicyName, cancellationToken);
        var name = $"harness-owner-{owner:N}";
        if (ranges.Count == 0)
        {
            await kubernetes.DeleteAsync($"{Policies}/{name}", cancellationToken);
            return;
        }
        await kubernetes.ApplyAsync($"{Policies}/{name}", new Dictionary<string, object?>
        {
            ["apiVersion"] = "cilium.io/v2",
            ["kind"] = "CiliumNetworkPolicy",
            ["metadata"] = new
            {
                name,
                @namespace = settings.Namespace,
                labels = new Dictionary<string, string> { [OwnerPodTemplate.ManagedByLabel] = OwnerPodTemplate.ManagedByValue }
            },
            ["spec"] = new
            {
                // The owner's Pod only: a sign-in Pod reaches what the namespace's rules allow, and an account's private ranges are nothing it needs.
                endpointSelector = new { matchLabels = new Dictionary<string, string> { [OwnerPodTemplate.OwnerLabel] = owner.ToString("D"), [OwnerPodTemplate.RoleLabel] = OwnerPodTemplate.RoleOwner } },
                // The namespace's deny rules outrank this, so a broad range cannot reopen protected destinations.
                egress = new object[] { new { toCIDR = ranges } }
            }
        }, cancellationToken);
        await RequireValidPolicyAsync(name, cancellationToken);
    }

    // Cilium's operator reports its verdict as a status condition, moments after a write. Anything but a positive verdict blocks admission.
    private async Task RequireValidPolicyAsync(string name, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(PolicyVerdictWait);
        try
        {
            while (true)
            {
                using var document = await kubernetes.GetAsync($"{Policies}/{name}", deadline.Token);
                if (document is null) throw PolicyRefused($"Network policy {name} does not exist.");
                if (PolicyVerdict(document.RootElement) is { } valid)
                {
                    if (!valid) throw PolicyRefused($"Cilium refused network policy {name}.");
                    return;
                }
                await Task.Delay(PolicyPollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw PolicyRefused($"Cilium has not reported on network policy {name}.");
        }
    }

    private static bool? PolicyVerdict(JsonElement policy)
    {
        if (!policy.TryGetProperty("status", out var status) || !status.TryGetProperty("conditions", out var conditions)) return null;
        foreach (var condition in conditions.EnumerateArray())
            if (condition.TryGetProperty("type", out var type) && type.GetString() == "Valid")
                return condition.TryGetProperty("status", out var value) && value.GetString() == "True";
        return null;
    }

    private static OwnerRuntimeUnavailableException PolicyRefused(string message) => new(OwnerRuntimeUnavailableException.NetworkPolicy, message);

    public Task DeleteNetworkAllowlistAsync(Guid owner, CancellationToken cancellationToken) =>
        kubernetes.DeleteAsync($"{Policies}/harness-owner-{owner:N}", cancellationToken);

    private static OwnerPodObservation? Observe(JsonElement pod)
    {
        var metadata = pod.GetProperty("metadata");
        if (!metadata.TryGetProperty("labels", out var labels)
            || !labels.TryGetProperty(OwnerPodTemplate.OwnerLabel, out var ownerLabel) || !Guid.TryParse(ownerLabel.GetString(), out var owner)
            || !labels.TryGetProperty(OwnerPodTemplate.GenerationLabel, out var generationLabel) || !Guid.TryParse(generationLabel.GetString(), out var generation))
            return null;
        var status = pod.TryGetProperty("status", out var value) ? value : default;
        var phase = status.ValueKind == JsonValueKind.Object && status.TryGetProperty("phase", out var phaseValue) ? phaseValue.GetString() ?? "Unknown" : "Unknown";
        var total = 0;
        var terminated = 0;
        var running = 0;
        string? waiting = null;
        if (status.ValueKind == JsonValueKind.Object && status.TryGetProperty("containerStatuses", out var containers))
            foreach (var container in containers.EnumerateArray())
            {
                total++;
                var state = container.GetProperty("state");
                if (state.TryGetProperty("terminated", out _)) terminated++;
                // Started, not merely running: a container counts once its startup probe saw its socket answer.
                if (state.TryGetProperty("running", out _) && container.TryGetProperty("started", out var started) && started.ValueKind == JsonValueKind.True) running++;
                if (state.TryGetProperty("waiting", out var wait) && wait.TryGetProperty("reason", out var reason)) waiting = reason.GetString();
            }
        return new OwnerPodObservation(metadata.GetProperty("name").GetString()!, metadata.GetProperty("uid").GetString()!, owner, generation, phase,
            total > 0 && terminated == total, total > 0 && running == total, waiting,
            labels.TryGetProperty(OwnerPodTemplate.RoleLabel, out var role) ? role.GetString() ?? OwnerPodTemplate.RoleOwner : OwnerPodTemplate.RoleOwner, terminated > 0);
    }
}

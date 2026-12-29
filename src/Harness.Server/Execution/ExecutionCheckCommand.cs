/// <summary>
/// Whether this server's accounts can run commands (`harness doctor`), in the server image with the server's own authority:
/// an account's Pod that is up answers it and is left alone; with none up, the real Pod is started for an account ID nobody
/// has, seen running and deleted. The caller makes that ID and removes its directories, which only root can.
/// </summary>
internal static class ExecutionCheckCommand
{
    internal const string Check = "--check-execution";
    internal const int NotConfigured = 78;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    internal static bool Handles(string[] args) => args.Length > 0 && args[0] == Check;

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2 || !Guid.TryParseExact(args[1], "D", out var probe) || probe == Guid.Empty)
        {
            await Console.Error.WriteLineAsync($"Usage: {Check} <an account ID (a UUID) that no account has>");
            return 64;
        }
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        try
        {
            if (OwnerRuntimeSettings.FromConfiguration(configuration) is not { } settings)
            {
                Console.WriteLine("this server has no execution settings");
                return NotConfigured;
            }
            using var kubernetes = HttpsAutomationSettings.FromConfiguration(configuration).CreateApiClient();
            Console.WriteLine(await RunAsync(settings, new OwnerRuntimeFiles(settings), new KubernetesOwnerPodApi(settings, kubernetes),
                TimeProvider.System, probe, CancellationToken.None));
            return 0;
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Console.WriteLine(failure.Message);
            return 1;
        }
    }

    /// <summary>What was seen, for one line of the report; an exception says why no account's Pod can start.</summary>
    internal static async Task<string> RunAsync(OwnerRuntimeSettings settings, OwnerRuntimeFiles files, IOwnerPodApi pods, TimeProvider time,
        Guid probe, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + settings.StartupDeadline;
        // One that is starting decides it too: a second would only compete with it for the machine's memory.
        while ((await pods.ListPodsAsync(cancellationToken)).Where(pod => pod is { Role: OwnerPodTemplate.RoleOwner, AnyTerminated: false, Phase: "Pending" or "Running" })
               .ToArray() is { Length: > 0 } live)
        {
            if (live.Any(pod => pod.AllRunning)) return "an account's execution container is running";
            if (time.GetUtcNow() >= deadline) throw NotInTime(live[0]);
            await Task.Delay(PollInterval, time, cancellationToken);
        }

        files.PrepareOwner(probe);
        await pods.ApplyNetworkAllowlistAsync(probe, [], cancellationToken);
        for (var attempt = 1; ; attempt++)
            if (await StartsAsync(settings, files, pods, time, probe, lastAttempt: attempt == 2, cancellationToken))
                return "an account's execution container starts";
    }

    // False when the server's own sweep took the control files of this Pod, which it knows nothing about, while it started. The sweep
    // runs every 30 seconds (OwnerRuntimeCoordinator), so a second start right after it has the time it needs.
    private static async Task<bool> StartsAsync(OwnerRuntimeSettings settings, OwnerRuntimeFiles files, IOwnerPodApi pods, TimeProvider time,
        Guid probe, bool lastAttempt, CancellationToken cancellationToken)
    {
        var generation = Guid.NewGuid();
        var name = OwnerRuntimeSettings.PodName(probe, generation);
        files.PrepareGeneration(probe, generation);
        try
        {
            await pods.CreatePodAsync(probe, generation, cancellationToken);
            for (var deadline = time.GetUtcNow() + settings.StartupDeadline; ; await Task.Delay(PollInterval, time, cancellationToken))
            {
                var pod = await pods.GetPodAsync(name, cancellationToken);
                if (pod is { AllRunning: true }) return true;
                if (!lastAttempt && !files.ControlLeafGenerations(probe).Contains(generation)) return false;
                if (pod is null or { AnyTerminated: true } or { Phase: "Failed" or "Succeeded" })
                    throw new InvalidOperationException("an account's execution container exits when it starts");
                if (time.GetUtcNow() >= deadline) throw NotInTime(pod);
            }
        }
        finally
        {
            // Also after a create whose answer was lost: the name finds it.
            if (await pods.GetPodAsync(name, CancellationToken.None) is { } created)
            {
                await pods.DeletePodAsync(name, created.Uid, CancellationToken.None);
                for (var deadline = time.GetUtcNow() + settings.TerminationGrace; time.GetUtcNow() < deadline && await pods.GetPodAsync(name, CancellationToken.None) is not null;)
                    await Task.Delay(PollInterval, time, CancellationToken.None);
            }
            files.RetireGeneration(probe, generation);
        }
    }

    private static InvalidOperationException NotInTime(OwnerPodObservation pod) =>
        new($"an account's execution container does not start ({pod.WaitingReason ?? (pod.Phase == "Pending" ? "no room on this machine, or its image or folders are missing" : "it does not answer")})");
}

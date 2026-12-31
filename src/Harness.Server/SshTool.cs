using System.Net;
using System.Text;
using System.Text.Json;

/// <summary>
/// The agent's view of the account's SSH hosts (docs/design/ssh-implementation.md section 5): list them, or run one
/// command on named hosts, tags or all. The agent never handles keys or SSH options.
/// </summary>
internal static class SshTool
{
    internal const string Name = "ssh";
    internal const string ListAction = "list";
    internal const string RunAction = "run";
    internal const int MaximumArgumentsBytes = 32_768;
    internal const int MaximumCommandLength = 16_384;
    internal const int MaximumTargets = 64;
    internal const int MaximumParallel = 8;
    internal const int DefaultTimeoutSeconds = 60;
    internal const int MaximumTimeoutSeconds = 900;
    internal const int MaximumResultBytes = 65_536;
    internal const int MinimumHostBytes = 2_048;
    internal const int MaximumListed = 100;
    internal const int ListedNotesCharacters = 500;
    internal const int FrameHosts = 40;

    internal static readonly HarnessToolDefinition ToolDefinition = new(Name,
        "Run a command on the user's registered SSH hosts (Devices → SSH), or list them. Harness holds the keys and " +
        "confirmed host keys: use this tool for these hosts, not exec with ssh. list: hosts with address, user, platform, " +
        "tags and notes; optional match is a name, tag:<tag>, hostname or IP. run: targets are host names, tag:<tag>, " +
        "all, or an exact registered address; command goes unchanged to each host's login shell (RouterOS: its CLI). " +
        "Hosts run in parallel; each result has its own status, exit_code and output. Nothing is retried: executed " +
        "false means it did not run there.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = new[] { ListAction, RunAction } },
                match = new { type = "string", minLength = 1, maxLength = 253, description = "list only." },
                targets = new
                {
                    type = "array",
                    minItems = 1,
                    maxItems = MaximumTargets,
                    items = new { type = "string", minLength = 1, maxLength = 253 },
                    description = "run only: host names, tag:<tag>, all, or a registered address."
                },
                command = new { type = "string", minLength = 1, maxLength = MaximumCommandLength, description = "run only." },
                timeout_seconds = new
                {
                    type = "integer",
                    minimum = 1,
                    maximum = MaximumTimeoutSeconds,
                    description = $"run only: per host, default {DefaultTimeoutSeconds}. A host that runs longer is reported timed_out."
                },
                background = BackgroundStart.BackgroundSchema,
                yield = BackgroundStart.YieldSchema
            },
            required = new[] { "action" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal sealed record Arguments(string Action, string? Match, IReadOnlyList<string> Targets, string? Command, int TimeoutSeconds,
        BackgroundStart Start = default);

    private static readonly string[] ListFields = ["action", "match"];
    private static readonly string[] RunFields = ["action", "targets", "command", "timeout_seconds", .. BackgroundStart.Properties];

    internal static bool TryParseArguments(string json, out Arguments? arguments, out string? error)
    {
        arguments = null;
        error = null;
        try
        {
            if (Encoding.UTF8.GetByteCount(json) > MaximumArgumentsBytes) return Fail("arguments exceed 32 KiB", out error);
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("arguments must be a JSON object", out error);
            if (!root.TryGetProperty("action", out var actionValue) || actionValue.ValueKind != JsonValueKind.String
                || actionValue.GetString() is not (ListAction or RunAction))
                return Fail("requires action \"list\" or \"run\"", out error);
            var action = actionValue.GetString()!;
            var fields = action == ListAction ? ListFields : RunFields;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                // A list answers at once, so the default it may carry changes nothing.
                if (!fields.Contains(property.Name, StringComparer.Ordinal)
                    && !(BackgroundStart.Properties.Contains(property.Name) && property.Value.ValueKind == JsonValueKind.False))
                    return Fail($"{action} does not accept {DescribeField(property.Name)}; its fields are {string.Join(", ", fields)}", out error);
                if (!seen.Add(property.Name)) return Fail($"arguments repeat '{property.Name}'", out error);
            }
            if (action == ListAction)
            {
                string? match = null;
                if (root.TryGetProperty("match", out var matchValue))
                {
                    if (matchValue.ValueKind != JsonValueKind.String || matchValue.GetString()!.Trim() is not { Length: > 0 and <= 253 } trimmed)
                        return Fail("match must be a non-empty string of at most 253 characters", out error);
                    match = trimmed;
                }
                arguments = new(action, match, [], null, 0);
                return true;
            }
            if (!root.TryGetProperty("targets", out var targetsValue) || targetsValue.ValueKind != JsonValueKind.Array
                || targetsValue.GetArrayLength() is < 1 or > MaximumTargets)
                return Fail($"run requires targets: an array of 1–{MaximumTargets} host names, tag:<tag>, all, or addresses", out error);
            var targets = new List<string>();
            foreach (var item in targetsValue.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString()!.Trim() is not { Length: > 0 and <= 253 } target)
                    return Fail("each target must be a non-empty string of at most 253 characters", out error);
                targets.Add(target);
            }
            if (!root.TryGetProperty("command", out var commandValue) || commandValue.ValueKind != JsonValueKind.String
                || commandValue.GetString() is not { Length: > 0 and <= MaximumCommandLength } command || string.IsNullOrWhiteSpace(command)
                || command.Contains('\0'))
                return Fail($"run requires command: 1–{MaximumCommandLength} characters without NUL", out error);
            var timeout = DefaultTimeoutSeconds;
            if (root.TryGetProperty("timeout_seconds", out var timeoutValue)
                && (timeoutValue.ValueKind != JsonValueKind.Number || !timeoutValue.TryGetInt32(out timeout) || timeout is < 1 or > MaximumTimeoutSeconds))
                return Fail($"timeout_seconds must be an integer from 1 to {MaximumTimeoutSeconds} (a JSON number, not a string)", out error);
            if (!BackgroundStart.TryRead(root, Name, out var start, out error))
            {
                error += " Nothing was run.";
                return false;
            }
            arguments = new(action, null, targets, command, timeout, start);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return Fail("arguments must be valid JSON", out error);
        }
    }

    private static bool Fail(string detail, out string? error)
    {
        error = $"ssh {detail}. Nothing was run.";
        return false;
    }

    private static string DescribeField(string name) =>
        name.Length is > 0 and <= 32 && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')
            ? $"'{name}'" : "an unrecognized field";

    internal sealed record Resolution(IReadOnlyList<SshHostRecord> Hosts, IReadOnlyList<string> Notes, string? Error);

    /// <summary>
    /// Every target must resolve before anything connects. An address resolves only when exactly one host has it.
    /// Disabled and unpinned hosts are kept, and reported per host.
    /// </summary>
    internal static Resolution ResolveTargets(IReadOnlyList<string> targets, IReadOnlyList<SshHostRecord> hosts)
    {
        var chosen = new List<SshHostRecord>();
        var notes = new List<string>();
        void Add(SshHostRecord host)
        {
            if (!chosen.Any(existing => existing.Id == host.Id)) chosen.Add(host);
        }
        foreach (var target in targets)
        {
            if (string.Equals(target, "all", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var host in hosts) Add(host);
                continue;
            }
            if (target.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
            {
                var tag = target[4..].Trim().ToLowerInvariant();
                var tagged = hosts.Where(host => host.Tags.Contains(tag, StringComparer.Ordinal)).ToArray();
                if (tagged.Length == 0)
                    return new([], [], $"No host has tag '{TextBounds.BoundDiagnostic(tag, 32)}'. Tags: {TagSummary(hosts)}.");
                foreach (var host in tagged) Add(host);
                continue;
            }
            var named = hosts.FirstOrDefault(host => string.Equals(host.Name, target, StringComparison.OrdinalIgnoreCase));
            if (named is not null)
            {
                Add(named);
                continue;
            }
            var byAddress = hosts.Where(host => SameAddress(host.Address, target)).ToArray();
            if (byAddress.Length == 1)
            {
                Add(byAddress[0]);
                notes.Add($"'{TextBounds.BoundDiagnostic(target, 64)}' is host {byAddress[0].Name}.");
                continue;
            }
            if (byAddress.Length > 1)
                return new([], [], $"'{TextBounds.BoundDiagnostic(target, 64)}' is the address of several hosts ({string.Join(", ", byAddress.Select(host => host.Name))}); name one.");
            var suggestions = hosts.Where(host => host.Name.Contains(target, StringComparison.OrdinalIgnoreCase)
                    || target.Contains(host.Name, StringComparison.OrdinalIgnoreCase)).Select(host => host.Name).Take(5).ToArray();
            return new([], [], $"No SSH host is named or addressed '{TextBounds.BoundDiagnostic(target, 64)}'." +
                (suggestions.Length > 0 ? $" Did you mean {string.Join(", ", suggestions)}?" : " Use action list to see the hosts."));
        }
        if (chosen.Count > MaximumTargets)
            return new([], [], $"The targets cover {chosen.Count} hosts; at most {MaximumTargets} run in one call.");
        return new(chosen, notes, null);
    }

    private static bool SameAddress(string registered, string target)
    {
        var trimmed = target.Trim().TrimStart('[').TrimEnd(']');
        return IPAddress.TryParse(registered, out var a) && IPAddress.TryParse(trimmed, out var b)
            ? a.Equals(b)
            : string.Equals(registered.TrimEnd('.'), trimmed.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
    }

    private static string TagSummary(IReadOnlyList<SshHostRecord> hosts)
    {
        var tags = hosts.SelectMany(host => host.Tags).GroupBy(tag => tag).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Key} ({group.Count()})").Take(32).ToArray();
        return tags.Length == 0 ? "none" : string.Join(", ", tags);
    }

    internal static string List(IReadOnlyList<SshHostRecord> hosts, string? match)
    {
        IEnumerable<SshHostRecord> selected = hosts;
        if (match is not null)
        {
            if (match.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
            {
                var tag = match[4..].Trim().ToLowerInvariant();
                selected = hosts.Where(host => host.Tags.Contains(tag, StringComparer.Ordinal));
            }
            else
                selected = hosts.Where(host => host.Name.Contains(match, StringComparison.OrdinalIgnoreCase) || SameAddress(host.Address, match)
                    || host.Address.Contains(match, StringComparison.OrdinalIgnoreCase));
        }
        var matched = selected.ToArray();
        return ModelInputJson.SerializeWithoutNulls(new
        {
            hosts = matched.Take(MaximumListed).Select(host => new
            {
                name = host.Name,
                target = host.Target,
                platform = host.Platform,
                tags = host.Tags,
                notes = host.Notes.Length <= ListedNotesCharacters ? host.Notes : TextBounds.Truncate(host.Notes, ListedNotesCharacters) + "…",
                state = host.State,
                last_status = host.LastStatus,
                last_checked_at = host.LastCheckedAt
            }),
            total = matched.Length,
            truncated = matched.Length > MaximumListed,
            tags = TagSummary(hosts),
            note = matched.Length == 0
                ? match is null ? "No SSH hosts are registered. The user adds them in Devices → SSH." : "No host matches; list without match to see all."
                : null
        });
    }

    /// <summary>Whether the call opens a session, which needs the account's execution environment.</summary>
    internal static bool Connects(Arguments arguments, IReadOnlyList<SshHostRecord> hosts) =>
        ResolveTargets(arguments.Targets, hosts) is { Error: null } resolution && resolution.Hosts.Any(host => host.State == SshHostStates.Ready);

    /// <summary>The longest a call takes: the time limit of a host, once for every group that runs at the same time.</summary>
    internal static TimeSpan Limit(Arguments arguments, IReadOnlyList<SshHostRecord> hosts) => TimeSpan.FromSeconds(arguments.TimeoutSeconds)
        * Math.Max(1, (ResolveTargets(arguments.Targets, hosts).Hosts.Count + MaximumParallel - 1) / MaximumParallel);

    /// <summary>The call as a background job lists it.</summary>
    internal static string JobCommand(Arguments arguments) =>
        TextBounds.Truncate($"ssh {string.Join(", ", arguments.Targets)}: {arguments.Command}", MaximumCommandLength);

    /// <summary>Runs the command on every resolved host, a few at a time, and reports each.</summary>
    internal static async Task<(string Content, bool Success)> RunAsync(SshService ssh, IExecRuntime runtime, Guid owner,
        IReadOnlyList<SshHostRecord> hosts, Arguments arguments, CancellationToken cancellationToken)
    {
        var resolution = ResolveTargets(arguments.Targets, hosts);
        if (resolution.Error is { } error)
            return (ModelInputJson.Serialize(new { status = "refused", executed = false, error = error + " Nothing was run." }), false);
        var perHost = Math.Max(MinimumHostBytes, (MaximumResultBytes - 1_024) / Math.Max(1, resolution.Hosts.Count) - 256);
        var stdoutBudget = perHost * 3 / 4;
        var stderrBudget = perHost - stdoutBudget;
        var outcomes = new SshHostOutcome[resolution.Hosts.Count];
        using var gate = new SemaphoreSlim(MaximumParallel, MaximumParallel);
        await Task.WhenAll(resolution.Hosts.Select(async (host, index) =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                outcomes[index] = await ssh.RunAsync(runtime, owner, host, arguments.Command!, TimeSpan.FromSeconds(arguments.TimeoutSeconds),
                    stdoutBudget, stderrBudget, cancellationToken);
            }
            finally { gate.Release(); }
        }));
        var ok = outcomes.Count(outcome => outcome.Status == SshStatuses.Ok);
        var content = ModelInputJson.SerializeWithoutNulls(new
        {
            summary = new { total = outcomes.Length, ok, failed = outcomes.Length - ok },
            notes = resolution.Notes.Count == 0 ? null : resolution.Notes,
            results = resolution.Hosts.Select((host, index) => Result(host, outcomes[index]))
        });
        return (content, ok == outcomes.Length);
    }

    private static object Result(SshHostRecord host, SshHostOutcome outcome) => new
    {
        host = host.Name,
        target = host.Target,
        status = outcome.Status,
        executed = outcome.Executed,
        exit_code = outcome.ExitCode,
        exit_signal = outcome.ExitSignal,
        retryable = outcome.Retryable ? true : (bool?)null,
        stdout = outcome.Stdout?.Text,
        stdout_bytes = outcome.Stdout is { Truncated: true } stdout ? stdout.TotalBytes : (long?)null,
        stderr = outcome.Stderr?.Text,
        stderr_bytes = outcome.Stderr is { Truncated: true } stderr ? stderr.TotalBytes : (long?)null,
        error = outcome.Error,
        duration_ms = outcome.DurationMs
    };

    /// <summary>The [Harness SSH hosts] frame text, or null when the owner has no enabled host.</summary>
    internal static string? FrameContent(IReadOnlyList<SshHostRecord> hosts)
    {
        var enabled = hosts.Where(host => host.Enabled).ToArray();
        if (enabled.Length == 0) return null;
        var builder = new StringBuilder(SshFrames.BlockOpen).Append('\n');
        builder.Append("The user's SSH hosts, reachable with the ssh tool (never exec with ssh; you hold no keys):\n");
        var listed = enabled.Length <= FrameHosts ? Listing(enabled) : null;
        // Each line is bounded, but forty of the longest would not fit the frame; then the summary is used.
        if (listed is not null && listed.Length <= FrameListingCharacters) builder.Append(listed).Append("Their notes: ssh action list.\n");
        else
            builder.Append(enabled.Length).Append(" hosts; tags: ").Append(TagSummary(enabled))
                .Append(". Use ssh action list (match tag:<tag>) to see them.\n");
        return builder.Append(SshFrames.BlockClose).ToString();
    }

    internal const int FrameListingCharacters = 6_000;

    private static string Listing(IEnumerable<SshHostRecord> hosts)
    {
        var builder = new StringBuilder();
        foreach (var host in hosts)
        {
            builder.Append("- ").Append(host.Name).Append(": ").Append(host.Target).Append(", ").Append(host.Platform);
            if (host.Tags.Count > 0) builder.Append(", tags ").Append(string.Join("/", host.Tags));
            if (host.Pin is null) builder.Append(" (host key not confirmed: the user must Test it in Devices → SSH)");
            builder.Append('\n');
        }
        return builder.ToString();
    }
}

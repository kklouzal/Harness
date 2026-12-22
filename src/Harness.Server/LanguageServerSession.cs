using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// One (execution root, pack) session: the pack's language server plus its linters, the open
/// documents they share, and the diagnostics each server published or returned. Document
/// state changes under <c>_documentGate</c> (one synchronization at a time) and is read under
/// <c>_gate</c>; waits for analysis are bounded by the caller's deadline. Any server process
/// ending is a session crash: every server restarts together after the backoff.
/// </summary>
internal sealed class LanguageSession
{
    private readonly LanguageRuntimeOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _documentGate = new(1, 1);
    private readonly Dictionary<string, Document> _documents = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _crashes = new();
    private List<LanguageServerInstance> _instances = [];
    private Task<bool>? _startup;
    private string _state = "starting";
    private string? _error;
    private DateTimeOffset _retryAt;
    private int _users;
    private int _restarts;
    private long? _resident;

    private sealed class Document(string uri, string languageId)
    {
        internal string Uri { get; } = uri;
        internal string Key { get; } = LanguageUri.Key(uri);
        internal string LanguageId { get; } = languageId;
        internal int Version { get; set; }
        internal string Text { get; set; } = "";
        internal DateTimeOffset LastUsed { get; set; }
    }

    private sealed record Synchronized(string Uri, int Version, string Text, IReadOnlyList<LanguageServerInstance> Instances);

    internal LanguageSession(string key, LanguageRoot root, InstalledLanguagePack pack, LanguageRuntimeOptions options,
        TimeProvider time, ILogger? logger)
    {
        Key = key;
        Root = root;
        Pack = pack;
        _options = options;
        _time = time;
        _logger = logger;
        StartedAt = LastUsed = time.GetUtcNow();
        Linters = ApplicableLinters(root, pack);
    }

    /// <summary>The linters this session runs: those without markers, and those whose marker the root holds.</summary>
    internal IReadOnlyList<LanguagePackServer> Linters { get; }

    internal string Key { get; }
    internal LanguageRoot Root { get; }
    internal InstalledLanguagePack Pack { get; }
    internal DateTimeOffset StartedAt { get; private set; }
    internal DateTimeOffset LastUsed { get; private set; }
    internal bool InUse { get { lock (_gate) return _users > 0; } }

    internal void Acquire() { lock (_gate) { _users++; LastUsed = _time.GetUtcNow(); } }

    internal void Release() { lock (_gate) { _users--; LastUsed = _time.GetUtcNow(); } }

    /// <summary>Records a use that needs no server (listing analysed files): it restarts the idle grace.</summary>
    internal LanguageSession Touch() { lock (_gate) LastUsed = _time.GetUtcNow(); return this; }

    /// <summary>No request holds the session and its last use is at least <paramref name="grace"/> before <paramref name="now"/>.</summary>
    internal bool IsIdleFor(TimeSpan grace, DateTimeOffset now) { lock (_gate) return _users == 0 && now - LastUsed >= grace; }

    /// <summary>Starts the servers when none run, or restarts crashed ones once their backoff elapsed.</summary>
    internal void EnsureRunning()
    {
        lock (_gate)
        {
            if (_state is "starting" or "ready" && _startup is not null) return;
            if (_state is "restarting" or "failed" && _time.GetUtcNow() < _retryAt) return;
            if (_state is "stopping" or "stopped") return;
            if (_startup is not null) _restarts++;
            _state = "starting";
            _error = null;
            StartedAt = _time.GetUtcNow();
            _startup = Task.Run(StartAsync);
        }
    }

    internal async Task<bool> WaitReadyAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        Task<bool>? startup;
        lock (_gate) startup = _state is "starting" or "ready" ? _startup : null;
        if (startup is null) return false;
        try { return await startup.WaitAsync(wait, cancellationToken) && Ready; }
        catch (TimeoutException) { return false; }
    }

    private bool Ready { get { lock (_gate) return _state == "ready"; } }

    internal string DescribeNotReady()
    {
        lock (_gate)
        {
            return _state switch
            {
                "starting" => $"The {Pack.Manifest.LanguageServer.Id} language server is still starting; analysis continues in the background, so retry the diagnostics tool shortly.",
                "restarting" => $"The {Pack.Manifest.LanguageServer.Id} language server stopped unexpectedly ({_error}); it restarts in {Math.Max(1, (int)Math.Ceiling((_retryAt - _time.GetUtcNow()).TotalSeconds))} s.",
                "failed" => $"The {Pack.Manifest.LanguageServer.Id} language server is disabled after repeated failures until {_retryAt:O}: {_error}",
                _ => $"The {Pack.Manifest.LanguageServer.Id} language server is unavailable: {_error ?? _state}."
            };
        }
    }

    private async Task<bool> StartAsync()
    {
        var started = new List<LanguageServerInstance>();
        var linterProblems = new List<string>();
        try
        {
            started.Add(await LanguageServerInstance.StartAsync(this, Pack.Manifest.LanguageServer, primary: true, _options));
            foreach (var linter in Linters)
            {
                try { started.Add(await LanguageServerInstance.StartAsync(this, linter, primary: false, _options)); }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // Linters are optional diagnostics sources; the language server keeps serving
                    // and the session status names the missing linter.
                    linterProblems.Add($"linter {linter.Id} did not start: {exception.Message}");
                    _logger?.LogWarning(exception, "Linter {Linter} of pack {Pack} did not start", linter.Id, Pack.Id);
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var cleanup = await StopInstancesAsync(started);
            RecordCrash("did not start: " + exception.Message + (cleanup is null ? "" : "; cleanup unconfirmed: " + cleanup));
            return false;
        }
        lock (_gate)
        {
            if (_state == "starting")
            {
                _instances = started;
                foreach (var document in _documents.Values) document.Version = 0;
                _state = "ready";
                _error = linterProblems.Count == 0 ? null : TextBounds.BoundDiagnostic(string.Join("; ", linterProblems), 500);
            }
        }
        if (!Ready)
        {
            // Stopped (or crashed) while starting: these processes are not the session's.
            if (await StopInstancesAsync(started) is { } cleanup) RecordCleanupFailure(cleanup);
            return false;
        }
        // A server that ended before it was published raised no crash yet.
        foreach (var instance in started.Where(instance => instance.Ended)) OnInstanceExited(instance);
        return Ready;
    }

    // A linter with marker files (for example an ESLint configuration) runs only in roots that have
    // one. The manager compares this set on every request, so a marker created or removed later
    // restarts the session with the right linters.
    internal static IReadOnlyList<LanguagePackServer> ApplicableLinters(LanguageRoot root, InstalledLanguagePack pack) =>
        pack.Manifest.Linters.Where(linter => linter.WhenFiles.Count == 0
            || LanguageProjectCheckRunner.HasMarker(LanguageProjectCheckRunner.RootEntryNames(root.Directory), linter.WhenFiles)).ToArray();

    /// <summary>A server process ended or broke the protocol while the session was live.</summary>
    internal void OnInstanceExited(LanguageServerInstance instance)
    {
        List<LanguageServerInstance> survivors;
        lock (_gate)
        {
            if (!_instances.Contains(instance)) return;
            survivors = _instances.Where(item => item != instance).ToList();
            _instances = [];
        }
        // Read first: the stop below replaces what ended the server with its own signal, and disposes the process.
        var description = instance.ExitDescription();
        // The ended instance is stopped too: a protocol violation leaves its process running
        // (and unread), and an exited one still owns its pipes and process group.
        var stops = Task.WhenAll(StopInstancesAsync(survivors), instance.ShutdownAsync(TimeSpan.Zero));
        RecordCrash($"{instance.Spec.Id} exited ({description})");
        _ = RecordStopOutcomeAsync(stops);
    }

    private async Task RecordStopOutcomeAsync(Task<string?[]> stops)
    {
        if (Join(await stops) is { } cleanup) RecordCleanupFailure(cleanup);
    }

    // An unconfirmed stop stays visible in the session's status error until the session restarts.
    private void RecordCleanupFailure(string cleanup)
    {
        lock (_gate) _error = TextBounds.BoundDiagnostic((_error is null ? "" : _error + "; ") + "cleanup unconfirmed: " + cleanup, 500);
        _logger?.LogWarning("Language server process of pack {Pack} could not be confirmed stopped: {Cleanup}", Pack.Id, cleanup);
    }

    private static string? Join(IEnumerable<string?> failures)
    {
        var unconfirmed = failures.OfType<string>().ToArray();
        return unconfirmed.Length == 0 ? null : string.Join("; ", unconfirmed);
    }

    private void RecordCrash(string error)
    {
        lock (_gate)
        {
            if (_state is "stopping" or "stopped") return;
            var now = _time.GetUtcNow();
            _crashes.Enqueue(now);
            while (_crashes.Count > 0 && now - _crashes.Peek() > _options.CrashWindow) _crashes.Dequeue();
            _error = TextBounds.BoundDiagnostic(error, 500);
            _instances = [];
            if (_crashes.Count >= _options.MaximumCrashes)
            {
                _state = "failed";
                _retryAt = now + _options.CrashWindow;
            }
            else
            {
                _state = "restarting";
                var seconds = Math.Min(_options.MaximumBackoff.TotalSeconds, Math.Pow(2, _crashes.Count - 1));
                _retryAt = now + TimeSpan.FromSeconds(seconds);
            }
        }
        _logger?.LogWarning("Language server of pack {Pack} for {Root}: {Error}", Pack.Id, Root.Key, error);
    }

    /// <summary>Memory-limit check for housekeeping; returns the failure description when a server exceeded its limit.</summary>
    internal string? MeasureMemory()
    {
        List<LanguageServerInstance> instances;
        lock (_gate) instances = _instances;
        long total = 0;
        var measured = false;
        foreach (var instance in instances)
        {
            var bytes = instance.ResidentBytes();
            if (bytes is null) continue;
            measured = true;
            total += bytes.Value;
            if (bytes.Value > (long)instance.Spec.MemoryLimitMiB << 20)
                return $"{instance.Spec.Id} used {bytes.Value >> 20} MiB, above its {instance.Spec.MemoryLimitMiB} MiB limit, and was stopped";
        }
        lock (_gate) _resident = measured ? total : null;
        return null;
    }

    /// <summary>Current resident memory of every server process, or null while none runs.</summary>
    internal long? MeasureResidentBytes()
    {
        List<LanguageServerInstance> instances;
        lock (_gate) instances = _instances;
        var sizes = instances.Select(instance => instance.ResidentBytes()).Where(size => size is not null).ToArray();
        return sizes.Length == 0 ? null : sizes.Sum(size => size!.Value);
    }

    internal async Task FailAsync(string reason)
    {
        List<LanguageServerInstance> instances;
        lock (_gate)
        {
            instances = _instances;
            _instances = [];
        }
        RecordCrash(reason);
        if (await StopInstancesAsync(instances) is { } cleanup) RecordCleanupFailure(cleanup);
    }

    /// <summary>Stops the session for good, including a start still in progress.</summary>
    internal async Task StopAsync(string reason)
    {
        List<LanguageServerInstance> instances;
        Task<bool>? startup;
        lock (_gate)
        {
            _state = "stopping";
            _error = reason;
            instances = _instances;
            _instances = [];
            startup = _startup;
        }
        var cleanup = await StopInstancesAsync(instances);
        // A start in progress sees the state and stops what it started before completing.
        if (startup is not null)
            try { await startup.WaitAsync(TimeSpan.FromSeconds(Pack.Manifest.LanguageServer.StartupTimeoutSeconds) + _options.ShutdownTimeout * 2); }
            catch (TimeoutException) { _logger?.LogWarning("Language server start of pack {Pack} did not settle while stopping", Pack.Id); }
        lock (_gate) _state = "stopped";
        if (cleanup is not null)
            throw new IOException($"Language server session {Key} stopped ({reason}), but cleanup is unconfirmed: {cleanup}");
    }

    // Null when every instance's process is confirmed stopped; otherwise each unconfirmed one.
    private async Task<string?> StopInstancesAsync(IEnumerable<LanguageServerInstance> instances) =>
        Join(await Task.WhenAll(instances.Select(instance => instance.ShutdownAsync(_options.ShutdownTimeout))));

    /// <summary>
    /// The analysis to compare an edit against: the open document's current diagnostics when its
    /// text is the given baseline (or no baseline text was given), else null.
    /// </summary>
    internal async Task<(IReadOnlyList<LanguageDiagnostic> Diagnostics, bool Complete)?> OpenBaselineAsync(string path,
        string? baselineText, CancellationToken cancellationToken)
    {
        await _documentGate.WaitAsync(cancellationToken);
        try
        {
            Document? document;
            List<LanguageServerInstance> instances;
            string text;
            int version;
            lock (_gate)
            {
                if (!_documents.TryGetValue(path, out document) || document.Version == 0) return null;
                instances = _instances;
                text = document.Text;
                version = document.Version;
            }
            if (baselineText is not null && baselineText != text) return null;
            return (Merge(instances.Select(instance => instance.Diagnostics(document.Key, text))),
                instances.All(instance => instance.HasAnalysed(document.Key, version)));
        }
        finally
        {
            _documentGate.Release();
        }
    }

    /// <summary>Opens or changes a document in every server and waits for each server's analysis of it.</summary>
    internal async Task<(IReadOnlyList<LanguageDiagnostic> Diagnostics, bool Complete)> UpdateAndWaitAsync(
        string path, string text, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var synchronized = await SynchronizeAsync(path, text, cancellationToken);
        var key = LanguageUri.Key(synchronized.Uri);
        var results = await Task.WhenAll(synchronized.Instances.Select(instance =>
            instance.WaitForDiagnosticsAsync(synchronized.Uri, key, synchronized.Version, text, deadline, cancellationToken)));
        return (Merge(results.Select(result => result.Diagnostics)), results.All(result => result.Complete));
    }

    // Brings every server's copy of the document to this text (a new version when it changed), and closes the
    // least recently used documents above the bound.
    private async Task<Synchronized> SynchronizeAsync(string path, string text, CancellationToken cancellationToken)
    {
        var languageId = Pack.Manifest.LanguageIdFor(Path.GetFileName(path))
            ?? throw new LanguageOperationException(LanguageStatus.Unsupported, $"Language pack {Pack.Id} does not handle {path}.");
        await _documentGate.WaitAsync(cancellationToken);
        try
        {
            Synchronized synchronized;
            lock (_gate)
            {
                if (_instances.Count == 0) throw new LanguageOperationException(LanguageStatus.Starting, DescribeNotReady());
                if (!_documents.TryGetValue(path, out var document))
                    _documents[path] = document = new Document(LanguageUri.FromPath(Path.Combine(Root.Directory, path)), languageId);
                document.LastUsed = _time.GetUtcNow();
                if (document.Version == 0 || document.Text != text)
                {
                    document.Version++;
                    document.Text = text;
                }
                synchronized = new Synchronized(document.Uri, document.Version, text, _instances);
            }
            foreach (var instance in synchronized.Instances)
                await instance.SynchronizeAsync(synchronized.Uri, languageId, synchronized.Version, text, cancellationToken);
            await CloseLeastRecentlyUsedAsync(synchronized.Instances, cancellationToken);
            return synchronized;
        }
        finally
        {
            _documentGate.Release();
        }
    }

    private async Task CloseLeastRecentlyUsedAsync(IReadOnlyList<LanguageServerInstance> instances, CancellationToken cancellationToken)
    {
        List<Document> close;
        lock (_gate)
        {
            if (_documents.Count <= _options.MaximumOpenDocuments) return;
            close = _documents.Values.OrderBy(document => document.LastUsed)
                .Take(_documents.Count - _options.MaximumOpenDocuments).ToList();
            foreach (var document in close)
                _documents.Remove(_documents.First(pair => pair.Value == document).Key);
        }
        foreach (var document in close)
            foreach (var instance in instances)
                await instance.CloseAsync(document.Uri, cancellationToken);
    }

    /// <summary>Last known diagnostics of every analysed file, optionally under a directory.</summary>
    internal IReadOnlyList<LanguageFileDiagnostics> KnownDiagnostics(string? directory)
    {
        List<LanguageServerInstance> instances;
        lock (_gate) instances = _instances;
        var prefix = directory is null or "" or "." ? null : directory.TrimEnd('/') + "/";
        var files = new SortedDictionary<string, List<IReadOnlyList<LanguageDiagnostic>>>(StringComparer.Ordinal);
        foreach (var instance in instances)
            foreach (var (key, items) in instance.AllDiagnostics(DocumentText))
            {
                var path = LanguageUri.ToRelative(key, Root.Directory);
                if (path is null || prefix is not null && !path.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (!files.TryGetValue(path, out var list)) files[path] = list = [];
                list.Add(items);
            }
        return files.Select(pair => new LanguageFileDiagnostics(pair.Key, Merge(pair.Value), true)).ToArray();
    }

    /// <summary>The text of an open document by URI or document key, or null.</summary>
    internal string? DocumentText(string uriOrKey)
    {
        var key = LanguageUri.Key(uriOrKey);
        lock (_gate) return _documents.Values.FirstOrDefault(document => document.Key == key)?.Text;
    }

    internal static IReadOnlyList<LanguageDiagnostic> Merge(IEnumerable<IReadOnlyList<LanguageDiagnostic>> sources) =>
        sources.SelectMany(items => items)
            .OrderBy(item => item.Line).ThenBy(item => item.Column).ThenBy(item => SeverityRank(item.Severity))
            .ThenBy(item => item.Message, StringComparer.Ordinal).ToArray();

    internal static int SeverityRank(string severity) => severity switch
    {
        "error" => 0,
        "warning" => 1,
        "information" => 2,
        _ => 3
    };

    internal async Task<JsonObject> NavigateAsync(LanguageNavigation request, string text, DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        if (request.Action != "symbols" || request.Query is null)
            await SynchronizeAsync(request.Path, text, cancellationToken);
        LanguageServerInstance primary;
        lock (_gate)
            primary = _instances.FirstOrDefault(instance => instance.Primary)
                ?? throw new LanguageOperationException(LanguageStatus.Starting, DescribeNotReady());
        var navigator = new LanguageNavigator(this, primary, Root, deadline, _options);
        return await navigator.RunAsync(request, text, cancellationToken);
    }

    internal LanguageSessionStatus Describe()
    {
        lock (_gate)
        {
            return new LanguageSessionStatus(Pack.Id, Pack.Version, Root.Key, _state, _resident, StartedAt, LastUsed,
                _restarts, _documents.Count, _error);
        }
    }
}

/// <summary>
/// One running language server or linter process with its LSP connection and diagnostics.
/// Documents and diagnostics are keyed by <see cref="LanguageUri.Key"/> (the decoded absolute
/// path), so a server's own URI spelling cannot hide its results. Stored diagnostics are capped
/// per file and in total bytes when they arrive.
/// </summary>
internal sealed class LanguageServerInstance
{
    private readonly LanguageSession _session;
    private readonly LanguageRuntimeOptions _options;
    private readonly Process _process;
    private readonly LspConnection _connection;
    private readonly LanguageProcess.BoundedBuffer _stderr = new(8_192, keepTail: true);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Published> _published = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Version, long Sequence)> _sent = new(StringComparer.Ordinal);
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    private TaskCompletionSource _pulse = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _sequence;
    private long _storedBytes;
    private int _stopping;

    internal const long MaximumStoredDiagnosticBytes = 32L << 20;

    private sealed record Published(int? Version, long Sequence, JsonElement Items, long Bytes, string? ResultId);

    private LanguageServerInstance(LanguageSession session, LanguagePackServer spec, bool primary,
        LanguageRuntimeOptions options, Process process)
    {
        _session = session;
        Spec = spec;
        Primary = primary;
        _options = options;
        _process = process;
        _ = _stderr.DrainAsync(process.StandardError.BaseStream);
        _connection = new LspConnection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream,
            options.MaximumMessageBytes, HandleRequest, HandleNotification, Kill);
        _ = _connection.Completion.ContinueWith(_ => OnEnded(), TaskScheduler.Default);
        process.Exited += (_, _) => OnEnded();
    }

    internal LanguagePackServer Spec { get; }
    internal bool Primary { get; }
    internal string PositionEncoding { get; private set; } = "utf-16";
    internal JsonElement Capabilities { get; private set; }
    internal bool PullDiagnostics { get; private set; }
    internal LspConnection Connection => _connection;

    /// <summary>The process exited or its connection ended.</summary>
    internal bool Ended
    {
        get
        {
            try { return _connection.Completion.IsCompleted || _process.HasExited; }
            catch (InvalidOperationException) { return true; }
        }
    }

    // A blocked stdin write: stop the process (its pipes close, the writer fails, the
    // connection completes and the session records a crash). The trusted launcher is asked to
    // stop the server it owns, through a proved process handle; the managed development
    // sandbox has no owner and kills the tree.
    private void Kill()
    {
        try
        {
            if (_options.UseTrustedLauncher) _ = StartedProcessSignals.Signal(_process, StartedProcessSignals.SigTerm);
            else _process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception
                                          or NotSupportedException or IOException)
        { /* An exited process has nothing to stop; the connection's own failure reports the crash. */ }
    }
    private bool _saveNotifications;
    private bool _saveIncludesText;

    internal static async Task<LanguageServerInstance> StartAsync(LanguageSession session, LanguagePackServer spec,
        bool primary, LanguageRuntimeOptions options)
    {
        var pack = session.Pack;
        var argv = new[] { pack.Manifest.Expand(spec.Command, pack.Directory, session.Root.Directory) }
            .Concat(spec.Args.Select(argument => pack.Manifest.Expand(argument, pack.Directory, session.Root.Directory))).ToArray();
        var process = LanguageProcess.Start(session.Root, pack, argv, spec.Environment, options.UseTrustedLauncher);
        var instance = new LanguageServerInstance(session, spec, primary, options, process);
        try
        {
            await instance.InitializeAsync();
            return instance;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or JsonException)
        {
            // The process's exit status and stderr tail are the actionable part of a failed start.
            var description = await instance.DescribeExitAsync(TimeSpan.FromSeconds(1));
            var cleanup = await instance.ShutdownAsync(TimeSpan.Zero);
            throw new LanguageOperationException(LanguageStatus.Failed, $"{exception.Message} ({description})"
                + (cleanup is null ? "" : $"; cleanup unconfirmed: {cleanup}"));
        }
        catch (Exception failure)
        {
            if (await instance.ShutdownAsync(TimeSpan.Zero) is { } cleanup) throw LanguageProcess.WithCleanupFailure(failure, cleanup);
            throw;
        }
    }

    private async Task InitializeAsync()
    {
        var pack = _session.Pack;
        var rootUri = LanguageUri.FromPath(_session.Root.Directory);
        var parameters = new JsonObject
        {
            // Null, not the execution container's pid: vscode-languageserver servers (Pyright, bash, YAML, JSON,
            // ESLint) poll kill(processId, 0) every 3 s and exit when it fails, and Landlock's signal
            // scoping makes that probe fail from inside the sandbox (EPERM). The execution container owns server
            // lifetime itself; the servers end with the execution container.
            ["processId"] = null,
            ["clientInfo"] = new JsonObject { ["name"] = "Harness" },
            ["locale"] = "en",
            ["rootPath"] = _session.Root.Directory,
            ["rootUri"] = rootUri,
            ["workspaceFolders"] = new JsonArray(new JsonObject { ["uri"] = rootUri, ["name"] = Path.GetFileName(_session.Root.Directory) }),
            ["initializationOptions"] = pack.Manifest.ExpandJson(Spec.InitializationOptions, pack.Directory, _session.Root.Directory),
            ["capabilities"] = ClientCapabilities()
        };
        var timeout = TimeSpan.FromSeconds(Spec.StartupTimeoutSeconds);
        var result = await _connection.RequestAsync("initialize", parameters, timeout, CancellationToken.None);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("capabilities", out var capabilities)
            || capabilities.ValueKind != JsonValueKind.Object)
            throw new LspProtocolException("Language server initialize result has no capabilities object.");
        Capabilities = capabilities.Clone();
        if (capabilities.TryGetProperty("positionEncoding", out var encoding) && encoding.ValueKind == JsonValueKind.String)
            PositionEncoding = encoding.GetString() is "utf-8" or "utf-32" ? encoding.GetString()! : "utf-16";
        PullDiagnostics = capabilities.TryGetProperty("diagnosticProvider", out var diagnostic)
                          && diagnostic.ValueKind is JsonValueKind.Object or JsonValueKind.True;
        if (capabilities.TryGetProperty("textDocumentSync", out var sync) && sync.ValueKind == JsonValueKind.Object
            && sync.TryGetProperty("save", out var save))
        {
            _saveNotifications = save.ValueKind is JsonValueKind.True or JsonValueKind.Object;
            _saveIncludesText = save.ValueKind == JsonValueKind.Object && save.TryGetProperty("includeText", out var include)
                                && include.ValueKind == JsonValueKind.True;
        }
        await _connection.NotifyAsync("initialized", new JsonObject(), CancellationToken.None);
        if (Spec.Settings is not null)
            await _connection.NotifyAsync("workspace/didChangeConfiguration", new JsonObject
            {
                ["settings"] = pack.Manifest.ExpandJson(Spec.Settings, pack.Directory, _session.Root.Directory)
            }, CancellationToken.None);
    }

    private static JsonObject ClientCapabilities() => new()
    {
        ["general"] = new JsonObject { ["positionEncodings"] = new JsonArray("utf-32", "utf-16") },
        ["workspace"] = new JsonObject
        {
            ["configuration"] = true,
            ["workspaceFolders"] = true,
            ["symbol"] = new JsonObject(),
            ["diagnostics"] = new JsonObject { ["refreshSupport"] = false }
        },
        ["window"] = new JsonObject { ["workDoneProgress"] = true },
        ["textDocument"] = new JsonObject
        {
            ["synchronization"] = new JsonObject { ["didSave"] = true, ["dynamicRegistration"] = false },
            ["publishDiagnostics"] = new JsonObject { ["versionSupport"] = true, ["relatedInformation"] = false },
            ["diagnostic"] = new JsonObject { ["dynamicRegistration"] = false, ["relatedDocumentSupport"] = false },
            ["definition"] = new JsonObject { ["linkSupport"] = true },
            ["references"] = new JsonObject(),
            ["documentSymbol"] = new JsonObject { ["hierarchicalDocumentSymbolSupport"] = true },
            ["hover"] = new JsonObject { ["contentFormat"] = new JsonArray("plaintext", "markdown") },
            ["rename"] = new JsonObject { ["prepareSupport"] = true }
        }
    };

    private JsonNode? HandleRequest(string method, JsonElement? parameters)
    {
        switch (method)
        {
            case "workspace/configuration":
                var items = new JsonArray();
                if (parameters is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("items", out var requested)
                    && requested.ValueKind == JsonValueKind.Array)
                    foreach (var item in requested.EnumerateArray())
                        items.Add(ConfigurationSection(item.ValueKind == JsonValueKind.Object && item.TryGetProperty("section", out var section)
                            && section.ValueKind == JsonValueKind.String ? section.GetString() : null));
                return items;
            case "workspace/workspaceFolders":
                return new JsonArray(new JsonObject
                {
                    ["uri"] = LanguageUri.FromPath(_session.Root.Directory),
                    ["name"] = Path.GetFileName(_session.Root.Directory)
                });
            case "workspace/applyEdit":
                return new JsonObject
                {
                    ["applied"] = false,
                    ["failureReason"] = "Harness applies changes only through its file tools."
                };
            case "client/registerCapability" or "client/unregisterCapability" or "window/workDoneProgress/create"
                or "window/showMessageRequest" or "window/showDocument" or "workspace/semanticTokens/refresh"
                or "workspace/inlayHint/refresh" or "workspace/inlineValue/refresh" or "workspace/codeLens/refresh"
                or "workspace/diagnostic/refresh" or "workspace/foldingRange/refresh":
                return null;
            default:
                throw new LspResponseException(-32601, $"Method {method} is not supported by this client.");
        }
    }

    private JsonNode? ConfigurationSection(string? section)
    {
        var settings = _session.Pack.Manifest.ExpandJson(Spec.Settings, _session.Pack.Directory, _session.Root.Directory);
        if (settings is null) return null;
        if (string.IsNullOrEmpty(section)) return settings;
        JsonNode? current = settings;
        foreach (var part in section.Split('.'))
        {
            if (current is not JsonObject item || !item.TryGetPropertyValue(part, out current)) return null;
        }
        return current?.DeepClone();
    }

    private void HandleNotification(string method, JsonElement? parameters)
    {
        if (method != "textDocument/publishDiagnostics" || parameters is not { ValueKind: JsonValueKind.Object } value
            || !value.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String
            || !value.TryGetProperty("diagnostics", out var diagnostics) || diagnostics.ValueKind != JsonValueKind.Array)
            return;
        int? version = value.TryGetProperty("version", out var versionElement) && versionElement.ValueKind == JsonValueKind.Number
            && versionElement.TryGetInt32(out var parsed) ? parsed : null;
        Store(LanguageUri.Key(uri.GetString()!), version, diagnostics, null);
    }

    private void Store(string key, int? version, JsonElement items, string? resultId)
    {
        // Cap at arrival: the conversion limit alone would still retain whole oversized messages.
        var kept = items.GetArrayLength() <= _options.MaximumDiagnosticsPerFile
            ? items.Clone()
            : JsonSerializer.SerializeToElement(items.EnumerateArray().Take(_options.MaximumDiagnosticsPerFile));
        var bytes = (long)kept.GetRawText().Length * 2;
        TaskCompletionSource pulse;
        lock (_gate)
        {
            if (_published.Remove(key, out var previous)) _storedBytes -= previous.Bytes;
            while (_published.Count > 0 && (_published.Count >= _options.MaximumDiagnosticFiles
                                            || _storedBytes + bytes > MaximumStoredDiagnosticBytes))
            {
                var oldest = _published.MinBy(pair => pair.Value.Sequence);
                _published.Remove(oldest.Key);
                _storedBytes -= oldest.Value.Bytes;
            }
            _published[key] = new Published(version, ++_sequence, kept, bytes, resultId);
            _storedBytes += bytes;
            pulse = _pulse;
            _pulse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        pulse.TrySetResult();
    }

    // The instance records a document as open at a version only after the notification was
    // written; a failed write fails the connection (and so the session) instead.
    internal async Task SynchronizeAsync(string uri, string languageId, int version, string text, CancellationToken cancellationToken)
    {
        var key = LanguageUri.Key(uri);
        bool open;
        long sequence;
        lock (_gate)
        {
            open = _open.Contains(key);
            if (open && _sent.TryGetValue(key, out var sent) && sent.Version == version) return;
            sequence = _sequence;
        }
        if (!open)
            await _connection.NotifyAsync("textDocument/didOpen", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = languageId, ["version"] = version, ["text"] = text }
            }, cancellationToken);
        else
            await _connection.NotifyAsync("textDocument/didChange", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = version },
                ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text })
            }, cancellationToken);
        lock (_gate)
        {
            _open.Add(key);
            _sent[key] = (version, sequence);
        }
        if (_saveNotifications)
        {
            var saved = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } };
            if (_saveIncludesText) saved["text"] = text;
            await _connection.NotifyAsync("textDocument/didSave", saved, cancellationToken);
        }
    }

    internal async Task CloseAsync(string uri, CancellationToken cancellationToken)
    {
        var key = LanguageUri.Key(uri);
        lock (_gate)
        {
            if (!_open.Remove(key)) return;
            _sent.Remove(key);
            if (_published.Remove(key, out var previous)) _storedBytes -= previous.Bytes;
        }
        await _connection.NotifyAsync("textDocument/didClose", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri }
        }, cancellationToken);
    }

    internal bool HasAnalysed(string key, int version)
    {
        lock (_gate) return Analysed(key, version);
    }

    // Push servers: a publication after the change was sent, for this version when they publish versions (a
    // reopened document starts again at 1, so a late one of its earlier life can name a higher version).
    // Pull servers are asked on every wait instead.
    private bool Analysed(string key, int version) =>
        _published.TryGetValue(key, out var published) && _sent.TryGetValue(key, out var sent) && sent.Version == version
        && published.Sequence > sent.Sequence && !(published.Version < version);

    internal async Task<(IReadOnlyList<LanguageDiagnostic> Diagnostics, bool Complete)> WaitForDiagnosticsAsync(
        string uri, string key, int version, string text, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        if (PullDiagnostics)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                try
                {
                    var parameters = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } };
                    if (Capabilities.TryGetProperty("diagnosticProvider", out var provider) && provider.ValueKind == JsonValueKind.Object
                        && provider.TryGetProperty("identifier", out var identifier) && identifier.ValueKind == JsonValueKind.String)
                        parameters["identifier"] = identifier.GetString();
                    string? previous;
                    lock (_gate) previous = _published.TryGetValue(key, out var cached) ? cached.ResultId : null;
                    if (previous is not null) parameters["previousResultId"] = previous;
                    var report = await _connection.RequestAsync("textDocument/diagnostic", parameters, remaining, cancellationToken);
                    if (report.ValueKind == JsonValueKind.Object && report.TryGetProperty("kind", out var kind))
                    {
                        var resultId = report.TryGetProperty("resultId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
                        if (kind.ValueKind == JsonValueKind.String && kind.GetString() == "full"
                            && report.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                            Store(key, version, items, resultId);
                        else if (kind.ValueKind == JsonValueKind.String && kind.GetString() == "unchanged")
                            lock (_gate)
                                if (_published.TryGetValue(key, out var cached))
                                    _published[key] = cached with { Version = version, Sequence = ++_sequence };
                    }
                }
                catch (TimeoutException) { }
                catch (LspResponseException) { /* e.g. ServerCancelled; fall back to what was published. */ }
            }
            return (Diagnostics(key, text), HasAnalysed(key, version));
        }
        while (true)
        {
            Task pulse;
            lock (_gate)
            {
                if (Analysed(key, version)) break;
                pulse = _pulse.Task;
            }
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero || _connection.Completion.IsCompleted)
                return (Diagnostics(key, text), false);
            try { await pulse.WaitAsync(remaining, cancellationToken); }
            catch (TimeoutException) { }
        }
        return (Diagnostics(key, text), true);
    }

    internal IReadOnlyList<LanguageDiagnostic> Diagnostics(string key, string? text)
    {
        JsonElement items;
        lock (_gate)
        {
            if (!_published.TryGetValue(key, out var published)) return [];
            items = published.Items;
        }
        return LanguageDiagnosticConverter.Convert(items, text, PositionEncoding, Spec.Id, _options.MaximumDiagnosticsPerFile);
    }

    internal IEnumerable<(string Key, IReadOnlyList<LanguageDiagnostic> Items)> AllDiagnostics(Func<string, string?> text)
    {
        KeyValuePair<string, Published>[] published;
        lock (_gate) published = _published.ToArray();
        foreach (var (key, value) in published)
            yield return (key, LanguageDiagnosticConverter.Convert(value.Items, text(key), PositionEncoding, Spec.Id,
                _options.MaximumDiagnosticsPerFile));
    }

    internal long? ResidentBytes()
    {
        try { return _process.HasExited ? null : LanguageProcess.TreeResidentBytes(_process.Id); }
        catch (InvalidOperationException) { return null; }
    }

    internal async Task<string> DescribeExitAsync(TimeSpan wait)
    {
        try
        {
            using var exited = new CancellationTokenSource(wait);
            await _process.WaitForExitAsync(exited.Token);
            await Task.Delay(50, CancellationToken.None); // Let the stderr drain take the last bytes.
        }
        catch (OperationCanceledException) { }
        return ExitDescription();
    }

    internal string ExitDescription()
    {
        string exit;
        try { exit = _process.HasExited ? $"exit code {_process.ExitCode}" : "protocol failure: " + _connection.Fault?.Message; }
        catch (InvalidOperationException) { exit = "unknown"; }
        var stderr = _stderr.Text.Trim();
        return stderr.Length == 0 ? exit : exit + "; stderr: " + TextBounds.BoundDiagnostic(stderr[^Math.Min(stderr.Length, 400)..], 400);
    }

    private void OnEnded()
    {
        if (Volatile.Read(ref _stopping) != 0) return;
        _session.OnInstanceExited(this);
    }

    /// <summary>
    /// LSP shutdown/exit within the timeout, then the launcher's owned-process termination. Null
    /// when the process is confirmed stopped (or another caller is stopping it); otherwise why not.
    /// </summary>
    internal async Task<string?> ShutdownAsync(TimeSpan timeout)
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return null;
        try
        {
            if (timeout > TimeSpan.Zero && !_connection.Completion.IsCompleted)
            {
                await _connection.RequestAsync("shutdown", null, timeout, CancellationToken.None);
                await _connection.NotifyAsync("exit", null, CancellationToken.None);
                using var exited = new CancellationTokenSource(timeout);
                await _process.WaitForExitAsync(exited.Token);
            }
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or OperationCanceledException
                                          or InvalidOperationException or ObjectDisposedException)
        { }
        var cleanup = await LanguageProcess.StopAsync(_process, _options.UseTrustedLauncher);
        await _connection.DisposeAsync();
        _process.Dispose();
        return cleanup is null ? null : $"{Spec.Id}: {cleanup}";
    }
}

/// <summary>file:// URIs with every path segment percent-encoded (RFC 8089 + RFC 3986).</summary>
internal static class LanguageUri
{
    internal static string FromPath(string absolutePath) =>
        "file://" + string.Join('/', absolutePath.Split('/').Select(Uri.EscapeDataString));

    internal static string? ToPath(string uri)
    {
        if (!uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = uri[7..];
        if (!rest.StartsWith('/'))
        {
            var slash = rest.IndexOf('/');
            if (slash < 0 || !rest[..slash].Equals("localhost", StringComparison.OrdinalIgnoreCase)) return null;
            rest = rest[slash..];
        }
        try { return Path.GetFullPath(Uri.UnescapeDataString(rest)); }
        catch (Exception exception) when (exception is UriFormatException or ArgumentException) { return null; }
    }

    /// <summary>
    /// Identity of a document whatever a server's percent-encoding: the decoded, lexically
    /// normalized absolute path for file URIs (and plain absolute paths); other URIs as given.
    /// </summary>
    internal static string Key(string uriOrPath) =>
        uriOrPath.StartsWith('/') && !uriOrPath.Contains('\0') ? Path.GetFullPath(uriOrPath) : ToPath(uriOrPath) ?? uriOrPath;

    /// <summary>The root-relative path of a URI or document key, or null when it is outside the root.</summary>
    internal static string? ToRelative(string uriOrKey, string root)
    {
        var path = Key(uriOrKey);
        // A server-sent path with NUL names no file; it is never inside the root.
        if (!path.StartsWith('/') || path.Contains('\0')) return null;
        var prefix = root.TrimEnd('/') + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length ? path[prefix.Length..] : null;
    }
}

/// <summary>LSP position encodings ↔ 1-based (line, column in Unicode scalar values).</summary>
internal static class LanguagePositions
{
    internal static string[] Lines(string text) => text.Split('\n');

    internal static int ToColumn(string? line, int character, string encoding)
    {
        // LSP positions are uintegers; one past the line end means the line end.
        if (line is null || character <= 0) return character == int.MaxValue ? int.MaxValue : Math.Max(0, character) + 1;
        if (encoding == "utf-32") return Math.Min(character, line.TrimEnd('\r').EnumerateRunes().Count()) + 1;
        var units = 0;
        var scalars = 0;
        foreach (var rune in line.TrimEnd('\r').EnumerateRunes())
        {
            if (units >= character) break;
            units += encoding == "utf-8" ? rune.Utf8SequenceLength : rune.Utf16SequenceLength;
            scalars++;
        }
        return scalars + 1;
    }

    internal static int FromColumn(string? line, int column, string encoding)
    {
        var target = Math.Max(1, column) - 1;
        if (line is null || encoding == "utf-32") return target;
        var units = 0;
        var scalars = 0;
        foreach (var rune in line.TrimEnd('\r').EnumerateRunes())
        {
            if (scalars >= target) break;
            units += encoding == "utf-8" ? rune.Utf8SequenceLength : rune.Utf16SequenceLength;
            scalars++;
        }
        return units + Math.Max(0, target - scalars);
    }
}

internal static class LanguageDiagnosticConverter
{
    internal const int MaximumMessageCharacters = 500;

    internal static IReadOnlyList<LanguageDiagnostic> Convert(JsonElement items, string? text, string encoding,
        string serverId, int limit)
    {
        var lines = text is null ? null : LanguagePositions.Lines(text);
        var result = new List<LanguageDiagnostic>();
        foreach (var item in items.EnumerateArray())
        {
            if (result.Count >= limit) break;
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("range", out var range)
                || !TryPosition(range, "start", out var startLine, out var startCharacter)
                // A diagnostic needs a complete range; only its start is reported.
                || !TryPosition(range, "end", out _, out _)
                || !item.TryGetProperty("message", out var messageElement) || messageElement.ValueKind != JsonValueKind.String)
                continue;
            var severity = item.TryGetProperty("severity", out var severityElement) && severityElement.ValueKind == JsonValueKind.Number
                && severityElement.TryGetInt32(out var value)
                ? value switch { 1 => "error", 2 => "warning", 3 => "information", 4 => "hint", _ => "error" }
                : "error";
            var source = item.TryGetProperty("source", out var sourceElement) && sourceElement.ValueKind == JsonValueKind.String
                ? TextBounds.BoundDiagnostic(sourceElement.GetString()!, 64) : serverId;
            string? code = item.TryGetProperty("code", out var codeElement)
                ? codeElement.ValueKind switch
                {
                    JsonValueKind.String => TextBounds.BoundDiagnostic(codeElement.GetString()!, 64),
                    JsonValueKind.Number => codeElement.GetRawText(),
                    _ => null
                }
                : null;
            var message = Clip(messageElement.GetString()!.Trim());
            result.Add(new LanguageDiagnostic(severity, startLine + 1,
                LanguagePositions.ToColumn(LineAt(lines, startLine), startCharacter, encoding), message, source, code));
        }
        return result;
    }

    internal static string Clip(string message)
    {
        var bounded = TextBounds.BoundDiagnostic(message, MaximumMessageCharacters + 1);
        return bounded.Length > MaximumMessageCharacters ? TextBounds.Truncate(bounded, MaximumMessageCharacters - 1) + "…" : bounded;
    }

    private static string? LineAt(string[]? lines, int line) => lines is not null && line >= 0 && line < lines.Length ? lines[line] : null;

    internal static bool TryPosition(JsonElement range, string name, out int line, out int character)
    {
        line = character = 0;
        return range.ValueKind == JsonValueKind.Object && range.TryGetProperty(name, out var position)
            && position.ValueKind == JsonValueKind.Object
            && position.TryGetProperty("line", out var lineElement) && lineElement.ValueKind == JsonValueKind.Number
            && lineElement.TryGetInt32(out line) && line >= 0
            && position.TryGetProperty("character", out var characterElement) && characterElement.ValueKind == JsonValueKind.Number
            && characterElement.TryGetInt32(out character) && character >= 0;
    }
}

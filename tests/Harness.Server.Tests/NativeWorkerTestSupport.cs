using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>A worker nothing should reach. Doubles override only what their test is about.</summary>
internal class UnusedNativeWorker : INativeWorkerClient
{
    private static Exception Unused() => new NotSupportedException("This test does not use the native worker.");
    public virtual Task<NativeWorkerState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(new NativeWorkerState(0, 0, 0, false));
    public virtual Task<NativeSettlement> SettleAsync(Guid operationId, TimeSpan wait, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<NativeSettlement> RetireIdleHostsAsync(CancellationToken cancellationToken) => Task.FromResult(new NativeSettlement(true, false));
    public virtual Task<NativeAuthScope> ReadAuthScopeAsync(NativeCall call, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<NativeAuthStatusReply> ReadAuthenticationAsync(NativeCall call, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<NativeLoginStart> StartLoginAsync(NativeCall call, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<NativeLoginCompletion> PollLoginAsync(NativeCall call, string loginId, TimeSpan wait, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<NativeLoginCompletion> CancelLoginAsync(NativeCall call, string loginId, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<NativeLoginCompletion> SubmitLoginCodeAsync(NativeCall call, string loginId, string authorizationCode, CancellationToken cancellationToken) => throw Unused();
    public virtual Task AbandonLoginsAsync(CancellationToken cancellationToken) => throw Unused();
    public virtual Task<NativeAuthScope> EraseAccountAsync(NativeCall call, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<NativeAuthScope> FenceExternalSignInAsync(NativeCall call, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<NativeAuthScope> ReleaseExternalSignInFenceAsync(NativeCall call, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<CodexAuthenticationDiagnosticResult> DiagnoseAsync(NativeCall call, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<string> ReadContinuationScopeAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<NativeCatalogReply> ListModelsAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<HarnessProviderModelSupport> ReadModelSupportAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken) => throw Unused();
    public virtual Task<HarnessTurnResult> ExecuteTurnAsync(NativeCall call, ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken) => throw Unused();
}

/// <summary>
/// The worker's real operations and adapters, called in-process over stub account services. For endpoint tests about what
/// the server does with results; the bridge itself is covered over real sockets in NativeWorkerBridgeTests.
/// </summary>
internal sealed class InProcessNativeWorker : INativeWorkerClient
{
    private readonly NativeWorkerOperations _operations;
    internal const string ManagedDirectory = "/test/managed-native";
    internal ConcurrentQueue<NativeCall> Calls { get; } = new();

    internal InProcessNativeWorker(ICodexAccountService? codex = null, IClaudeCodeAccountService? claude = null, IClaudeCodeRuntime? claudeRuntime = null,
        ICodexAppServerRuntime? codexRuntime = null, Func<CancellationToken, Task<CodexAuthenticationDiagnosticResult>>? diagnose = null, ClaudeCodeAccountAdmission? admission = null,
        ICodexAuthenticationScopeStore? scope = null)
    {
        scope ??= new TestCodexAuthenticationScopeStore();
        _operations = new(Guid.Empty, ManagedDirectory, ManagedDirectory,
            new CodexProviderAdapter(codexRuntime ?? new NoCodexRuntime(), new("/test/codex", "/test/codex-home", CodexSettings.DefaultRequiredVersion), scope, codex),
            new ClaudeCodeProviderAdapter(claudeRuntime ?? new NoClaudeRuntime(), claude ?? new NoClaudeAccounts()),
            scope, admission ?? new ClaudeCodeAccountAdmission(), diagnose);
    }

    private sealed class NoCodexRuntime : ICodexAppServerRuntime
    {
        public Task<CodexAppServerResult> ExecuteAsync(CodexAppServerLaunchOptions launchOptions, CodexAppServerProtocol.ClientInfo clientInfo, CodexAppServerExecution execution,
            Func<CodexAppServerProtocol.DynamicToolCallParams, CancellationToken, Task<CodexAppServerProtocol.DynamicToolCallResponse>>? dynamicToolHandler, TimeSpan? timeout,
            Func<string, ValueTask>? onContentDelta, Func<string, ValueTask>? onReasoningDelta, CancellationToken cancellationToken) =>
            throw new NotSupportedException("This test runs no Codex turn.");
    }

    private sealed class NoClaudeRuntime : IClaudeCodeRuntime
    {
        public Task<ClaudeCodeCatalog> ReadCatalogAsync(ProviderConfig provider, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderAuthenticationStatus> ReadAuthenticationAsync(ProviderConfig provider, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<HarnessTurnResult> ExecuteAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NoClaudeAccounts : IClaudeCodeAccountService
    {
        public Task<ProviderAuthenticationStatus> ReadAuthenticationAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(string loginId, TimeSpan wait, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(string loginId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ProviderAuthenticationCompletion> SubmitAuthenticationCodeAsync(string loginId, string authorizationCode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private NativeCall Record(NativeCall call) { Calls.Enqueue(call); return call; }
    public Task<NativeWorkerState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(_operations.ReadState());
    public Task<NativeSettlement> SettleAsync(Guid operationId, TimeSpan wait, CancellationToken cancellationToken) => _operations.Operations.SettleAsync(operationId, wait, cancellationToken);
    public Task<NativeSettlement> RetireIdleHostsAsync(CancellationToken cancellationToken) => _operations.RetireIdleHostsAsync(cancellationToken);
    public Task<NativeAuthScope> ReadAuthScopeAsync(NativeCall call, CancellationToken cancellationToken) => _operations.ReadAuthScopeAsync(Record(call).Kind, cancellationToken);
    public Task<NativeAuthStatusReply> ReadAuthenticationAsync(NativeCall call, CancellationToken cancellationToken) => _operations.ReadAuthenticationAsync(Record(call).Kind, cancellationToken);
    public Task<NativeLoginStart> StartLoginAsync(NativeCall call, CancellationToken cancellationToken) => _operations.StartLoginAsync(Record(call).Kind, cancellationToken);
    public Task<NativeLoginCompletion> PollLoginAsync(NativeCall call, string loginId, TimeSpan wait, CancellationToken cancellationToken) => _operations.PollLoginAsync(Record(call).Kind, loginId, wait, cancellationToken);
    public Task<NativeLoginCompletion> CancelLoginAsync(NativeCall call, string loginId, CancellationToken cancellationToken) => _operations.CancelLoginAsync(Record(call).Kind, loginId, cancellationToken);
    public Task<NativeLoginCompletion> SubmitLoginCodeAsync(NativeCall call, string loginId, string authorizationCode, CancellationToken cancellationToken) => _operations.SubmitLoginCodeAsync(Record(call).Kind, loginId, authorizationCode, cancellationToken);
    public Task AbandonLoginsAsync(CancellationToken cancellationToken) => _operations.AbandonLoginsAsync(cancellationToken);
    public Task<NativeAuthScope> EraseAccountAsync(NativeCall call, CancellationToken cancellationToken) => _operations.EraseAccountAsync(Record(call).Kind, cancellationToken);
    public Task<NativeAuthScope> FenceExternalSignInAsync(NativeCall call, CancellationToken cancellationToken) => _operations.FenceExternalSignInAsync(Record(call).Kind, cancellationToken);
    public Task<NativeAuthScope> ReleaseExternalSignInFenceAsync(NativeCall call, CancellationToken cancellationToken) => _operations.ReleaseExternalSignInFenceAsync(Record(call).Kind, call.AuthGeneration!.Value, cancellationToken);
    public async Task<CodexAuthenticationDiagnosticResult> DiagnoseAsync(NativeCall call, CancellationToken cancellationToken)
    {
        try { return await _operations.DiagnoseAsync(cancellationToken); }
        catch (CodexDiagnosticCapacityException exception) { throw new ProviderAuthenticationCapacityException(exception); }
    }
    public Task<string> ReadContinuationScopeAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken) => _operations.ReadContinuationScopeAsync(Record(call).Kind, provider, call.ConfigurationRevision, cancellationToken);
    public Task<NativeCatalogReply> ListModelsAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken) => _operations.ListModelsAsync(Record(call).Kind, provider, call.ConfigurationRevision, cancellationToken);
    public Task<HarnessProviderModelSupport> ReadModelSupportAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken) => _operations.ReadModelSupportAsync(Record(call).Kind, provider, call.ConfigurationRevision, cancellationToken);
    public Task<HarnessTurnResult> ExecuteTurnAsync(NativeCall call, ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken) => throw new NotSupportedException("Turns are covered over a real socket.");
}

internal static class NativeAdapters
{
    /// <summary>A server whose owner Pods are this in-process worker, with metadata in memory unless the test has a database.</summary>
    internal static void UseInProcessWorker(Microsoft.Extensions.DependencyInjection.IServiceCollection services, INativeWorkerClient worker, bool durableMetadata = false)
    {
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<IOwnerRuntimes>(services);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IOwnerRuntimes>(services, new TestOwnerRuntimes(native: worker));
        if (durableMetadata) return;
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<INativeProviderMetadata>(services);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<INativeProviderMetadata>(services, new InMemoryNativeMetadata());
    }

    internal static NativeLoginRegistry Logins(IOwnerRuntimes runtimes, AccountAuthorityRegistry? authority = null) =>
        new(runtimes, authority ?? new AccountAuthorityRegistry(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<NativeLoginRegistry>.Instance);
    internal static CodexWorkerProviderAdapter Codex(IOwnerRuntimes runtimes, INativeProviderMetadata? metadata = null, NativeLoginRegistry? logins = null) =>
        new(runtimes, metadata ?? new InMemoryNativeMetadata(), logins ?? Logins(runtimes), TimeProvider.System, "native:test");
    internal static ClaudeCodeWorkerProviderAdapter Claude(IOwnerRuntimes runtimes, INativeProviderMetadata? metadata = null, NativeLoginRegistry? logins = null) =>
        new(runtimes, metadata ?? new InMemoryNativeMetadata(), logins ?? Logins(runtimes), TimeProvider.System, "native:test");
}

/// <summary>The durable store's contract without a database, for endpoint tests that have none.</summary>
internal sealed class InMemoryNativeMetadata : INativeProviderMetadata
{
    private readonly ConcurrentDictionary<(Guid, string), NativeAccountMetadata> _rows = new();
    private static readonly NativeAccountMetadata Empty = new(null, null, null, null, null, false, null, null, null, null, null);
    public Task<NativeAccountMetadata?> ReadAsync(Guid owner, string kind, CancellationToken cancellationToken) =>
        Task.FromResult(_rows.TryGetValue((owner, kind), out var row) ? row : null);
    public Task SaveAccountAsync(Guid owner, string kind, NativeAuthStatusReply status, DateTimeOffset verifiedAt, CancellationToken cancellationToken)
    {
        _rows.AddOrUpdate((owner, kind), _ => Apply(Empty),
            (_, row) => IsCurrentObservation(row, status.AuthGeneration, verifiedAt) ? Apply(row) : row);
        return Task.CompletedTask;
        NativeAccountMetadata Apply(NativeAccountMetadata row) => row with
        {
            Authenticated = status.Authenticated,
            AccountType = status.AccountType,
            DisplayIdentifier = status.DisplayIdentifier,
            PlanType = status.PlanType,
            AuthGeneration = status.AuthGeneration,
            Unresolved = status.Unresolved,
            AccountVerifiedAt = verifiedAt,
            RefreshFailed = false,
            CatalogAuthGeneration = status.Authenticated && !status.Unresolved
                && row.AuthGeneration == status.AuthGeneration && row.AccountType == status.AccountType
                && row.DisplayIdentifier == status.DisplayIdentifier && row.PlanType == status.PlanType
                ? row.CatalogAuthGeneration : null
        };
    }
    public Task<bool> SaveCatalogAsync(Guid owner, string kind, IReadOnlyList<ProviderModel> models, long authGeneration, string? image, DateTimeOffset verifiedAt, CancellationToken cancellationToken)
    {
        var key = (owner, kind);
        while (_rows.TryGetValue(key, out var row) && row.Authenticated == true && !row.Unresolved
            && row.AuthGeneration == authGeneration && row.AccountVerifiedAt <= verifiedAt
            && (row.CatalogAuthGeneration != authGeneration || row.CatalogVerifiedAt is null || row.CatalogVerifiedAt <= verifiedAt))
        {
            var updated = row with
            {
                Models = models,
                CatalogAuthGeneration = authGeneration,
                CatalogImage = image,
                CatalogVerifiedAt = verifiedAt,
                RefreshFailed = false
            };
            if (_rows.TryUpdate(key, updated, row))
                return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }
    public Task MarkRefreshFailedAsync(Guid owner, string kind, CancellationToken cancellationToken,
        DateTimeOffset? notNewerThan = null, long? generation = null)
    {
        _rows.AddOrUpdate((owner, kind), _ => Empty with { RefreshFailed = true },
            (_, row) => row.AccountVerifiedAt > notNewerThan || generation is not null && row.AuthGeneration != generation
                ? row : row with { RefreshFailed = true });
        return Task.CompletedTask;
    }
    public Task SaveErasedAsync(Guid owner, string kind, long? authGeneration, DateTimeOffset verifiedAt, CancellationToken cancellationToken)
    {
        var erased = Empty with { Authenticated = false, AuthGeneration = authGeneration, AccountVerifiedAt = verifiedAt };
        _rows.AddOrUpdate((owner, kind), erased,
            (_, row) => IsCurrentObservation(row, authGeneration, verifiedAt) ? erased : row);
        return Task.CompletedTask;
    }

    private static bool IsCurrentObservation(NativeAccountMetadata row, long? generation, DateTimeOffset at) =>
        row.AuthGeneration is { } current && generation is { } incoming && current != incoming
            ? current < incoming : row.AccountVerifiedAt is null || row.AccountVerifiedAt <= at;
}

/// <summary>A real production worker on a real socket, with fake CLIs. In the Pod each is PID 1 of its container; here all share one process.</summary>
internal sealed class WorkerFixture : IAsyncDisposable
{
    private readonly string _root;
    private readonly bool _ownsRoot;
    private WebApplication? _app;
    internal NativeWorkerOptions Options { get; }
    internal NativeWorkerClient Client { get; }
    internal Guid Owner => Options.Owner;
    internal Guid Instance { get; } = Guid.NewGuid();
    internal string CodexRequestLog => Path.Combine(Options.CodexHome, "requests.jsonl");
    internal string ClaudeLaunchLog => Path.Combine(Options.ClaudeHome, "launches.jsonl");

    private WorkerFixture(string root, bool ownsRoot, NativeWorkerOptions options)
    {
        _root = root;
        _ownsRoot = ownsRoot;
        Options = options;
        Client = new NativeWorkerClient(options.SocketPath, Path.Combine(root, "token" + options.Generation.ToString("N")[..6]));
    }

    internal string Root => _root;

    internal static async Task<WorkerFixture> StartAsync(Guid owner, string? root, string role = OwnerPodTemplate.RoleOwner)
    {
        var ownsRoot = root is null;
        root ??= Directory.CreateTempSubdirectory("hnw-").FullName;
        var binary = Path.Combine(root, "bin");
        Directory.CreateDirectory(binary);
        WriteExecutable(Path.Combine(binary, "claude"), FakeCliScripts.Claude);
        WriteExecutable(Path.Combine(binary, "codex"), FakeCliScripts.Codex);
        WriteExecutable(Path.Combine(binary, "codex-code-mode-host"), "#!/bin/sh\necho 'Usage: codex-code-mode-host [options]'\n");
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var nativeRoot = Path.Combine(root, "native");
        Directory.CreateDirectory(nativeRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var generation = Guid.NewGuid();
        var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var options = new NativeWorkerOptions(Path.Combine(root, generation.ToString("N")[..8] + ".sock"), token, owner, generation, "pod-" + generation.ToString("N")[..8],
            nativeRoot, Path.Combine(binary, "codex"), Path.Combine(binary, "claude"), Role: role);
        var fixture = new WorkerFixture(root, ownsRoot, options);
        await File.WriteAllTextAsync(Path.Combine(root, "token" + generation.ToString("N")[..6]), token);
        fixture._app = await NativeWorkerHost.StartAsync(options);
        await fixture.Client.HandshakeAsync(fixture.Instance, owner, generation, options.PodUid, TestContext.Current.CancellationToken, role);
        return fixture;
    }

    private static void WriteExecutable(string path, string script)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        File.WriteAllText(path, script);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal void SetClaudeSignedIn() => File.WriteAllText(Path.Combine(Options.ClaudeHome, "signed-in"), "");
    internal void SetCodexSignedIn() => File.WriteAllText(Path.Combine(Options.CodexHome, "signed-in"), "");
    /// <summary>What the fake Codex calls on a turn that has tools, instead of one `exec` with no arguments.</summary>
    internal void ScriptCodexToolCalls(params (string Tool, object Arguments)[] calls) => File.WriteAllText(Path.Combine(Options.CodexHome, "tool-calls.json"),
        JsonSerializer.Serialize(calls.Select(call => new { tool = call.Tool, arguments = call.Arguments })));
    internal void FinishCodexLogin() => File.WriteAllText(Path.Combine(Options.CodexHome, "finish-login"), "");
    internal string ClaudeReceived() => File.ReadAllText(Path.Combine(Options.ClaudeHome, "received.jsonl"));
    internal JsonElement[] ClaudeLaunches() => File.ReadAllLines(ClaudeLaunchLog).Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
    internal int ClaudeLaunchCount() => File.Exists(ClaudeLaunchLog) ? File.ReadAllLines(ClaudeLaunchLog).Length : 0;
    // The last stream-json launch: auth and version probes are launches too, but carry no turn.
    internal JsonElement LastClaudeLaunch() => ClaudeLaunches().Last(launch => launch.GetProperty("argv").EnumerateArray().Any(item => item.GetString() == "-p"));
    // Requests the worker sent, without its replies to the fake's own requests.
    internal JsonElement[] CodexRequests() => File.ReadAllLines(CodexRequestLog).Select(line => JsonDocument.Parse(line).RootElement.Clone())
        .Where(message => message.TryGetProperty("method", out _)).ToArray();
    internal bool CodexProcessesExited()
    {
        var path = Path.Combine(Options.CodexHome, "app-server-pid");
        if (!File.Exists(path)) return true;
        var pid = File.ReadAllText(path).Trim();
        return !Directory.Exists("/proc/" + pid);
    }

    internal HttpClient RawClient() => new(UnixSocketHttp.Handler(Options.SocketPath));

    internal HttpClient AuthorizedClient()
    {
        var client = RawClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Options.Token);
        return client;
    }

    internal Task<NativeEnvelope> GoodEnvelopeAsync() => Task.FromResult(new NativeEnvelope(
        Instance, Owner, Options.Generation, Options.PodUid, RuntimeIdentity.Current.InstanceId.ToString("N")));

    internal async Task StopAsync()
    {
        if (_app is null) return;
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Client.Dispose();
        if (_ownsRoot && Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

/// <summary>Fake vendor CLIs. They implement just enough protocol to drive the real worker code, and record what it did.</summary>
internal static class FakeCliScripts
{
    internal const string Claude = """
#!/usr/bin/python3
import json,os,sys,time,uuid
from pathlib import Path
home=Path(os.environ['HOME'])
with (home/'launches.jsonl').open('a') as log:
    log.write(json.dumps({'argv':sys.argv[1:],'cwd':os.getcwd(),'home':str(home),'inherited':'HARNESS_RUNTIME_OWNER' in os.environ or 'DOTNET_ROOT' in os.environ})+'\n')
args=sys.argv[1:]
if args==['--version']:
    print('2.1.358 (Claude Code)');sys.exit(0)
if args==['auth','status']:
    if (home/'signed-in').exists():
        print(json.dumps({'loggedIn':True,'authMethod':'claude.ai','email':'owner@example.test','subscriptionType':'max'}));sys.exit(0)
    print(json.dumps({'loggedIn':False,'authMethod':'none'}));sys.exit(1)
if args==['auth','login']:
    link='https://claude.com/cai/oauth/authorize?state=owned-state&code_challenge=synthetic' if os.environ.get('CLAUDE_CODE_FULL_SIGN_IN_LINK')=='1' else 'https://claude.ai/oauth/authorize?z-synthetic'
    print("Opening browser to sign in\nIf the browser didn't open, visit:\n"+link+"\nPaste code here if prompted > ",end='',flush=True)
    line=sys.stdin.readline().strip()
    if line.startswith('good-code'):
        (home/'signed-in').write_text('');sys.exit(0)
    sys.exit(1)
sid=next((a.split('=',1)[1] for a in args if a.startswith('--session-id=')),'00000000-0000-0000-0000-000000000001')
received=(home/'received.jsonl')
def out(v): print(json.dumps(v),flush=True)
def result(): out({'type':'result','subtype':'success','is_error':False,'uuid':str(uuid.uuid4()),'session_id':sid,'usage':{'input_tokens':1,'output_tokens':1,'cache_read_input_tokens':0,'cache_creation_input_tokens':0}})
tools=False
for line in sys.stdin:
    with received.open('a') as log: log.write(line)
    x=json.loads(line)
    if x.get('type')=='control_request' and x['request']['subtype']=='initialize':
        out({'type':'control_response','response':{'subtype':'success','request_id':x['request_id'],'response':{'claude_code_version':'2.1.358','models':[{'value':'probe-model','resolvedModel':'probe-model','displayName':'Fixture','description':'Synthetic known model'}]}}})
    elif x.get('type')=='user':
        if any(a.startswith('--allowedTools') for a in args):
            out({'type':'stream_event','event':{'type':'content_block_start','index':0,'content_block':{'type':'text'}}})
            out({'type':'stream_event','event':{'type':'content_block_delta','index':0,'delta':{'type':'text_delta','text':'Before tool.'}}})
            out({'type':'stream_event','event':{'type':'content_block_stop','index':0}})
            out({'type':'assistant','uuid':str(uuid.uuid4()),'parent_tool_use_id':None,'message':{'model':'probe-model','content':[{'type':'text','text':'Before tool.'},{'type':'tool_use','id':'toolu_fixture','name':'mcp__harness__exec','input':{}}]}})
            out({'type':'control_request','request_id':'tool','request':{'subtype':'mcp_message','server_name':'harness','message':{'jsonrpc':'2.0','id':1,'method':'tools/call','params':{'name':'exec','arguments':{},'_meta':{'claudecode/toolUseId':'toolu_fixture'}}}}})
        else:
            result()
    elif x.get('type')=='control_response':
        if x['response']['request_id']=='tool': result()
""";

    internal const string Codex = """
#!/usr/bin/python3
import json,os,sys,time,threading
from pathlib import Path
if sys.argv[1:]==['--version']:
    print('codex-cli 0.180.0');sys.exit(0)
assert sys.argv[1:]==['app-server','--stdio']
home=Path(os.environ['CODEX_HOME'])
(home/'app-server-pid').write_text(str(os.getpid()))
(home/'served-home').write_text(str(home))
lock=threading.Lock()
log=(home/'requests.jsonl')
def send(v):
    with lock:
        sys.stdout.write(json.dumps(v)+'\n');sys.stdout.flush()
def reply(i,r): send({'id':i,'result':r})
def account():
    if (home/'signed-in').exists(): return {'account':{'type':'chatgpt','email':'owner@example.test','planType':'plus','usesCodexManagedCredentials':True},'requiresOpenaiAuth':True}
    return {'account':None,'requiresOpenaiAuth':True}
def complete_login(login):
    while not (home/'finish-login').exists():
        if (home/'cancel-login').exists():
            send({'method':'account/login/completed','params':{'loginId':login,'success':False,'error':'cancelled'}});return
        time.sleep(0.02)
    (home/'signed-in').write_text('')
    send({'method':'account/login/completed','params':{'loginId':login,'success':True}})
    send({'method':'account/updated','params':{'authMode':'chatgpt','planType':'plus'}})
steered=threading.Event()
def finish_turn(tid,turn):
    send({'method':'item/started','params':{'threadId':tid,'turnId':turn,'item':{'id':'answer','type':'agentMessage'}}})
    send({'method':'item/agentMessage/delta','params':{'threadId':tid,'turnId':turn,'itemId':'answer','delta':'Done.'}})
    send({'method':'item/completed','params':{'threadId':tid,'turnId':turn,'item':{'id':'answer','type':'agentMessage','phase':'final_answer','text':'Done.'}}})
    send({'method':'turn/completed','params':{'threadId':tid,'turn':{'id':turn,'status':'completed','items':[]}}})
calls=[]
thread='fixture-thread'
def next_call():
    index=len(calls)
    planned=json.loads((home/'tool-calls.json').read_text()) if (home/'tool-calls.json').exists() else [{'tool':'exec','arguments':{}}]
    if index>=len(planned): return False
    calls.append(index)
    send({'id':'tool-%d'%index,'method':'item/tool/call','params':{'threadId':thread,'turnId':'fixture-turn','callId':'call-%d'%(index+1),'tool':planned[index]['tool'],'arguments':planned[index]['arguments']}})
    return True
pending={}
wait_steer=False
for line in sys.stdin:
    x=json.loads(line)
    with log.open('a') as f: f.write(line)
    m=x.get('method');i=x.get('id')
    if m=='initialize': reply(i,{'userAgent':'fake','platformFamily':'unix','platformOs':'linux','codexHome':str(home)})
    elif m=='initialized': pass
    elif m=='account/read': reply(i,account())
    elif m=='model/list':
        reply(i,{'data':[{'id':'fixture-model','model':'fixture-model','upgrade':None,'upgradeInfo':None,'availabilityNux':None,'displayName':'Fixture','description':'Synthetic','modelSpecialty':None,'hidden':False,'supportedReasoningEfforts':[{'reasoningEffort':'high','description':'High'}],'defaultReasoningEffort':'high','inputModalities':['text'],'supportsPersonality':False,'multiAgentVersion':None,'additionalSpeedTiers':[],'serviceTiers':[],'defaultServiceTier':None,'isDefault':True}],'nextCursor':None})
    elif m=='account/login/start':
        login='11111111-1111-4111-8111-111111111111'
        reply(i,{'type':'chatgptDeviceCode','loginId':login,'verificationUrl':'https://auth.example.test/device','userCode':'FIXT-CODE'})
        threading.Thread(target=complete_login,args=(login,),daemon=True).start()
    elif m=='account/login/cancel':
        (home/'cancel-login').write_text('');reply(i,{'status':'canceled'})
    elif m=='config/read': reply(i,{'config':{'model_reasoning_effort':'high'}})
    elif m=='thread/start':
        thread='fixture-thread'
        reply(i,{'thread':{'id':'fixture-thread'},'model':'fixture-model','cwd':x['params']['cwd']})
    elif m=='thread/resume':
        thread=x['params']['threadId']
        if thread=='019b0000-0000-7000-8000-000000000000':
            send({'id':i,'error':{'code':-32600,'message':f'no rollout found for thread id {thread}'}})
        else: reply(i,{'thread':{'id':thread},'model':'fixture-model','cwd':x['params']['cwd']})
    elif m=='thread/fork':
        if x['params']['threadId']=='019b0000-0000-7000-8000-000000000000':
            send({'id':i,'error':{'code':-32600,'message':'turn not found: '+x['params']['lastTurnId']}})
        else:
            thread='forked-thread'
            reply(i,{'thread':{'id':thread},'model':'fixture-model','cwd':x['params']['cwd']})
    elif m=='thread/inject_items': reply(i,{})
    elif m=='turn/start':
        reply(i,{'turn':{'id':'fixture-turn','status':'inProgress','items':[]}})
        text=json.dumps(x['params'])
        if 'wait-for-steer' in text:
            wait_steer=True
        elif (home/'thread-has-tools').exists():
            (home/'thread-has-tools').unlink()
            if not next_call(): finish_turn(thread,'fixture-turn')
        else:
            finish_turn(thread,'fixture-turn')
    elif m=='turn/steer':
        reply(i,{'turnId':'fixture-turn'})
        finish_turn(thread,'fixture-turn')
    elif str(i).startswith('tool-') and m is None:
        if not next_call(): finish_turn(thread,'fixture-turn')
    if m=='thread/start' and x['params'].get('dynamicTools'):
        (home/'thread-has-tools').write_text('')
""";
}

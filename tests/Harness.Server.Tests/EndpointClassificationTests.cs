using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Harness.Server.Tests;

// Spec 7.1 and 18: every route on the web host has a deliberate authority, so a new one cannot silently miss its gate.
// Adding a route fails here until it is listed below. The execution runtime's internal routes are a separate host behind
// its control token.
public sealed class EndpointClassificationTests
{
    // Minimal deployment health; no private runtime inventory.
    private static readonly string[] Health =
    [
        "GET /api/health/live",
        "GET /api/health/ready",
    ];

    // The reviewed public allowlist: purpose-bound credentials, or nothing private at all.
    private static readonly string[] Public =
    [
        "GET /api/auth/state",
        "GET /api/client/upgrade",
        "GET /api/companion/trust",
        "GET /api/https/ca-certificate",
        "GET /api/mcp/oauth/client-metadata",
        "GET /api/voice-device-audio/{ticket}",
        "POST /api/auth/activate",
        "POST /api/auth/activate/check",
        "POST /api/auth/login",
        "POST /api/auth/password-reset/check",
        "POST /api/auth/password-reset/complete",
        "POST /api/auth/password-reset/request",
        "POST /api/auth/recovery-email/verify",
    ];

    // The reviewed machine allowlist: each proves a device or enrollment on its own, with no browser identity.
    private static readonly string[] Machine =
    [
        "ANY /api/companion/connect",
        "GET /api/companion/updates/manifest",
        "GET /api/companion/updates/{version}/{platform}/{arch}",
        "POST /api/companion/certificate-challenges",
        "POST /api/companion/certificate-renewals",
        "POST /api/companion/enroll",
        "POST /api/companion/unregister",
    ];

    // Any active account; the handler applies ownership and the narrower resource scope.
    private static readonly string[] User =
    [
        // An account's own credential for a per-account MCP server, and the sign-in callback every account's browser may
        // reach (a flow exists only for the session that started it; a shared sign-in is stored only for an Administrator).
        "DELETE /api/account/mcp-credentials/{id}",
        "GET /api/account/mcp-credentials",
        "GET /api/mcp/oauth/callback",
        "POST /api/account/mcp-credentials/{id}/oauth/cancel",
        "POST /api/account/mcp-credentials/{id}/oauth/complete",
        "POST /api/account/mcp-credentials/{id}/oauth/start",
        "PUT /api/account/mcp-credentials/{id}",
        "DELETE /api/account/sessions/{sessionId}",
        "DELETE /api/agents/{agentId}",
        "DELETE /api/agents/{agentId}/skills/{skillId}",
        "DELETE /api/conversations/{conversationId}",
        "DELETE /api/conversations/{conversationId}/attachments/{attachmentId}",
        "DELETE /api/conversations/{conversationId}/maintenance-failures/{scopeId}/{kind}",
        "DELETE /api/conversations/{conversationId}/parked-branches/{memberId}",
        "DELETE /api/conversations/{conversationId}/pending-question/{executionId}",
        "DELETE /api/conversations/{conversationId}/pending-wake/{wakeId}",
        "DELETE /api/conversations/{conversationId}/queue/{entryId}",
        "DELETE /api/conversations/{conversationId}/terminals/{terminalId}",
        "DELETE /api/cron-jobs/{jobId}",
        "DELETE /api/devices/{id}",
        "DELETE /api/devices/{deviceId}/enrollments/{enrollmentId}",
        "DELETE /api/devices/ssh/hosts/{id}",
        "DELETE /api/devices/ssh/keys/{id}",
        "DELETE /api/devices/voice/{id}",
        "DELETE /api/list-orders/{list}",
        "DELETE /api/projects/{projectId}",
        "DELETE /api/projects/{projectId}/upstream",
        "DELETE /api/providers/default-chat",
        "DELETE /api/push/subscriptions/{subscriptionId}",
        "DELETE /api/skills/{skillId}",
        "PUT /api/list-orders/{list}",
        "GET /api/account/execution",
        "GET /api/account/providers",
        "GET /api/account/remote-roots",
        "GET /api/account/sessions",
        "GET /api/agents",
        "GET /api/agents/{agentId}/cron-delivery-channels",
        "GET /api/agents/{agentId}/cron-jobs",
        "GET /api/agents/{agentId}/heartbeat",
        "GET /api/agents/{agentId}/instruction-files",
        "DELETE /api/agents/{agentId}/active-memory/calibrate",
        "DELETE /api/agents/{agentId}/active-memory/override",
        "GET /api/agents/{agentId}/active-memory",
        "GET /api/agents/{agentId}/memory-index",
        "GET /api/agents/{agentId}/memory-wiki",
        "GET /api/agents/{agentId}/memory-wiki/changes",
        "GET /api/agents/{agentId}/memory-wiki/directory",
        "GET /api/agents/{agentId}/memory-wiki/related",
        "GET /api/agents/{agentId}/memory-wiki/edits",
        "GET /api/agents/{agentId}/memory-wiki/history",
        "GET /api/agents/{agentId}/memory-wiki/history/{historyId}",
        "GET /api/agents/{agentId}/memory-wiki/maintenance",
        "GET /api/agents/{agentId}/memory-wiki/page",
        "GET /api/agents/{agentId}/memory-wiki/pages/{pageId}",
        "GET /api/agents/{agentId}/memory-wiki/pages/{pageId}/history",
        "GET /api/agents/{agentId}/memory-wiki/pages/{pageId}/links",
        "GET /api/agents/{agentId}/skills",
        "GET /api/agents/{agentId}/skills/mining",
        "GET /api/agents/{agentId}/skills/{skillId}",
        "GET /api/attachments/{attachmentId}/content",
        "GET /api/attachments/{attachmentId}/preview",
        "GET /api/client/bootstrap",
        "GET /api/commands",
        "GET /api/conversations",
        "GET /api/conversations/message-search",
        "GET /api/conversations/message-search/related",
        "GET /api/conversations/search",
        "GET /api/conversations/{conversationId}/attachments",
        "GET /api/conversations/{conversationId}/channel-chatter",
        "GET /api/conversations/{conversationId}/checkpoints",
        "GET /api/conversations/{conversationId}/checkpoints/{checkpointId}/diff",
        "GET /api/conversations/{conversationId}/coding",
        "GET /api/conversations/{conversationId}/compactions",
        "GET /api/conversations/{conversationId}/compactions/manual",
        "GET /api/conversations/{conversationId}/compactions/{compactionId}",
        "GET /api/conversations/{conversationId}/context-injections",
        "GET /api/conversations/{conversationId}/diff",
        "GET /api/conversations/{conversationId}/events",
        "GET /api/conversations/{conversationId}/exec-jobs",
        "GET /api/conversations/{conversationId}/exec-jobs/{jobId}",
        "GET /api/conversations/{conversationId}/execution-scopes",
        "GET /api/conversations/{conversationId}/history",
        "GET /api/conversations/{conversationId}/history-window",
        "GET /api/conversations/{conversationId}/maintenance-failures",
        "GET /api/conversations/{conversationId}/messages",
        "GET /api/conversations/{conversationId}/node-selection",
        "GET /api/conversations/{conversationId}/parked-branches/{memberId}/diff",
        "GET /api/conversations/{conversationId}/pending-question",
        "GET /api/conversations/{conversationId}/pending-wake",
        "GET /api/conversations/{conversationId}/project-diagnostics",
        "GET /api/conversations/{conversationId}/project-sources",
        "GET /api/conversations/{conversationId}/pull-request",
        "GET /api/conversations/{conversationId}/reasoning-messages",
        "GET /api/conversations/{conversationId}/reasoning-messages/content",
        "GET /api/conversations/{conversationId}/runs",
        "GET /api/conversations/{conversationId}/runs/{runId}/interactive-sessions/{sessionId}/events",
        "GET /api/conversations/{conversationId}/subagents",
        "GET /api/conversations/{conversationId}/team/messages",
        "GET /api/conversations/{conversationId}/terminals",
        "GET /api/conversations/{conversationId}/terminals/{terminalId}/events",
        "GET /api/conversations/{conversationId}/tool-executions",
        "GET /api/conversations/{conversationId}/tool-executions/output",
        "GET /api/conversations/{conversationId}/tool-executions/{executionId}/background",
        "GET /api/conversations/{id}/device-confirmations/{confirmationId}",
        "GET /api/conversations/{id}/mcp",
        "GET /api/conversations/{id}/mcp/elicitations/{elicitationId}",
        "GET /api/conversations/{id}/mcp/resources",
        "GET /api/cron-jobs/{jobId}/runs",
        "GET /api/devices",
        "GET /api/devices/ssh",
        "GET /api/devices/enrollments/{id}/registration",
        "GET /api/devices/enrollments/{id}/setup",
        "GET /api/devices/installers/{platform}/{architecture}",
        "GET /api/devices/support",
        "GET /api/devices/voice",
        "GET /api/devices/voice/conversations",
        "GET /api/devices/voice/tools",
        "GET /api/devices/{id}/approved-folders",
        "GET /api/devices/{id}/usage",
        "GET /api/feedback",
        "GET /api/feedback/{feedbackId}",
        "GET /api/feedback/{feedbackId}/screenshots/{screenshotId}",
        "GET /api/me",
        "GET /api/nodes",
        "GET /api/notifications/events/v2",
        "GET /api/notifications/state/v2",
        "GET /api/projects",
        "GET /api/projects/{projectId}",
        "GET /api/projects/{projectId}/conversations",
        "GET /api/projects/{projectId}/deletion",
        "GET /api/projects/{projectId}/file",
        "GET /api/projects/{projectId}/files",
        "GET /api/projects/{projectId}/storage",
        "GET /api/projects/{projectId}/upstream",
        "GET /api/provider-plugins",
        "GET /api/provider/status",
        "GET /api/provider-outages",
        "GET /api/providers",
        "GET /api/providers/{providerId}/capabilities",
        "GET /api/providers/{providerId}/models",
        "GET /api/providers/{providerId}/status",
        "GET /api/push/configuration",
        "GET /api/runs/{runId}",
        "GET /api/runs/{runId}/tool-executions",
        "GET /api/skills",
        "GET /api/skills/mining",
        "GET /api/skills/outcomes",
        "GET /api/skills/settings",
        "GET /api/skills/{skillId}",
        "GET /api/storage",
        "GET /api/usage",
        "GET /api/tool-executions/{toolExecutionId}/call",
        "GET /api/tool-executions/{toolExecutionId}/image",
        "GET /api/tool-executions/{toolExecutionId}/video",
        "GET /api/tool-executions/{toolExecutionId}/audio",
        "GET /api/tool-executions/{toolExecutionId}/media",
        "GET /api/tool-executions/{toolExecutionId}/media/content",
        "POST /api/account/password",
        "POST /api/account/providers/{kind}/refresh",
        "POST /api/account/sessions/revoke-others",
        "POST /api/agents",
        "POST /api/agents/{agentId}/conversations",
        "POST /api/agents/{agentId}/cron-jobs",
        "POST /api/agents/{agentId}/heartbeat/run",
        "POST /api/agents/{agentId}/active-memory/calibrate",
        "POST /api/agents/{agentId}/active-memory/preview",
        "POST /api/agents/{agentId}/active-memory/revert",
        "POST /api/agents/{agentId}/memory-index/retry",
        "POST /api/agents/{agentId}/memory-wiki/curation/retry",
        "POST /api/agents/{agentId}/memory-wiki/edits",
        "POST /api/agents/{agentId}/memory-wiki/history/{historyId}/restore",
        "POST /api/agents/{agentId}/skills/mine",
        "POST /api/agents/{agentId}/skills/mining/retry",
        "POST /api/agents/{agentId}/skills/{skillId}/activate",
        "POST /api/agents/{agentId}/skills/{skillId}/retire",
        "POST /api/auth/activity",
        "POST /api/auth/logout",
        "POST /api/auth/reauthenticate",
        "POST /api/conversations/{conversationId}/attachments",
        "POST /api/conversations/{conversationId}/attachments/copy",
        "POST /api/conversations/{conversationId}/checkpoints",
        "POST /api/conversations/{conversationId}/coding/sync",
        "POST /api/conversations/{conversationId}/commands",
        "POST /api/conversations/{conversationId}/compactions",
        "POST /api/conversations/{conversationId}/context-estimate",
        "POST /api/conversations/{conversationId}/context-reset",
        "POST /api/conversations/{conversationId}/branch",
        "POST /api/conversations/{conversationId}/edit-turn",
        "POST /api/conversations/{conversationId}/exec-jobs/{jobId}/cancel",
        "POST /api/conversations/{conversationId}/exec-jobs/{jobId}/settle",
        "POST /api/conversations/{conversationId}/messages",
        "POST /api/conversations/{conversationId}/parked-branches/{memberId}/merge",
        "POST /api/conversations/{conversationId}/project-diagnostics/analyze",
        "POST /api/conversations/{conversationId}/pull-request",
        "POST /api/conversations/{conversationId}/queue",
        "POST /api/conversations/{conversationId}/rewind",
        "POST /api/conversations/{conversationId}/rewind/redo",
        "POST /api/conversations/{conversationId}/steering/{entryId}/take-back",
        "POST /api/conversations/{conversationId}/terminals",
        "POST /api/conversations/{conversationId}/terminals/{terminalId}/input",
        "POST /api/conversations/{conversationId}/terminals/{terminalId}/resize",
        "POST /api/conversations/{conversationId}/tool-executions/{executionId}/background",
        "POST /api/conversations/{conversationId}/turns",
        "POST /api/conversations/{id}/device-confirmations/{confirmationId}",
        "POST /api/conversations/{id}/mcp/complete",
        "POST /api/conversations/{id}/mcp/elicitations/{elicitationId}",
        "POST /api/conversations/{id}/mcp/resources/attach",
        "POST /api/cron-jobs/{jobId}/cancel",
        "POST /api/cron-jobs/{jobId}/pause",
        "POST /api/cron-jobs/{jobId}/resume",
        "POST /api/cron-jobs/{jobId}/run",
        "POST /api/devices/enrollments",
        "POST /api/devices/ssh/hosts",
        "POST /api/devices/ssh/hosts/{id}/test",
        "POST /api/devices/ssh/keys",
        "POST /api/devices/voice",
        "POST /api/feedback",
        "PATCH /api/devices/ssh/keys/{id}",
        "PUT /api/agents/{agentId}/heartbeat",
        "PUT /api/agents/{agentId}/active-memory",
        "PUT /api/agents/{agentId}/active-memory/override",
        "PUT /api/devices/ssh/hosts/{id}",
        "PUT /api/devices/voice/{id}",
        "POST /api/projects",
        "POST /api/projects/{projectId}/conversations",
        "POST /api/projects/{projectId}/upstream/sync",
        "POST /api/push/subscriptions",
        "POST /api/push/subscriptions/{subscriptionId}/test",
        "POST /api/runs/{runId}/cancel",
        "POST /api/runs/{runId}/steer",
        "POST /api/skills",
        "POST /api/skills/mine",
        "POST /api/skills/mining/retry",
        "POST /api/skills/{skillId}/activate",
        "POST /api/skills/{skillId}/keep",
        "POST /api/skills/{skillId}/restore",
        "POST /api/skills/{skillId}/retire",
        "PUT /api/account/profile",
        "PUT /api/agents/{agentId}",
        "PUT /api/conversations/{conversationId}",
        "PUT /api/conversations/{conversationId}/coding/mode",
        "PUT /api/conversations/{conversationId}/node-selection",
        "PUT /api/conversations/{conversationId}/queue/{entryId}",
        "PUT /api/conversations/{conversationId}/provider-selection",
        "PUT /api/conversations/{conversationId}/provider/{providerId}",
        "PUT /api/conversations/{conversationId}/subagent-number",
        "PUT /api/conversations/{id}/mcp",
        "PUT /api/cron-jobs/{jobId}",
        "PUT /api/devices/{id}/approved-folders",
        "PUT /api/projects/{projectId}",
        "PUT /api/projects/{projectId}/default-branch",
        "PUT /api/projects/{projectId}/upstream",
        "PUT /api/providers/default-chat/{providerId}",
        "PUT /api/skills/settings",
        "PUT /api/skills/{skillId}",
        "PUT /api/skills/{skillId}/verdict",
    ];

    // The account owner's own, with a fresh password check: a recovery address is a way back into the account (spec 5.3).
    private static readonly string[] UserFresh =
    [
        // The Cloak user id gives that Cloak user the account's memory authority in group channels.
        "PUT /api/account/cloak-user-id",
        "PUT /api/account/recovery-email",
    ];

    // Split by the provider's fixed kind in the handler: a shared record needs Administrator, a native one its owner, and a foreign one reads as absent.
    private static readonly string[] SharedOrOwnNative =
    [
        "DELETE /api/providers/{providerId}",
        "GET /api/providers/{providerId}/deletion-preview",
        "POST /api/providers",
        "POST /api/providers/model-catalog",
        "PUT /api/providers/reorder",
        "PUT /api/providers/{providerId}",
        "PUT /api/providers/{providerId}/pricing",
    ];

    // Split by the rule's scope in the handler: a Global rule (stored or requested) needs Administrator and answers 403
    // otherwise; an Agent or Project rule belongs to its owner, and a foreign one reads as absent. Reading and testing
    // the rules that bind the caller are for every account.
    private static readonly string[] GlobalOrOwnRule =
    [
        "DELETE /api/rules/{ruleId}",
        "GET /api/rules",
        "POST /api/rules",
        "POST /api/rules/evaluate",
        "PUT /api/rules/{ruleId}",
    ];

    // The exact owner's native account; a shared kind is refused.
    private static readonly string[] OwnNative =
    [
        "DELETE /api/provider-plugins/{providerType}/authentication/login/{loginId}",
        "POST /api/provider-plugins/codex/authentication/diagnostics",
        "GET /api/provider-plugins/{providerType}/authentication",
        "GET /api/provider-plugins/{providerType}/authentication/login/{loginId}",
        "POST /api/provider-plugins/{providerType}/authentication/login/{loginId}/code",
    ];

    // Starting or replacing a native sign-in, or erasing the account, also needs a fresh password check.
    private static readonly string[] OwnNativeFresh =
    [
        "POST /api/account/providers/{kind}/erase",
        "POST /api/provider-plugins/{providerType}/authentication/login",
    ];

    // Instance configuration and administrative metadata.
    private static readonly string[] Administrator =
    [
        "DELETE /api/admin/providers/default-chat",
        "DELETE /api/command-templates/{templateId}",
        "DELETE /api/language-packs/{id}",
        "DELETE /api/providers/default-compaction",
        "DELETE /api/providers/default-image-generation",
        "DELETE /api/providers/default-music-generation",
        "DELETE /api/providers/default-sound-effect-generation",
        "DELETE /api/providers/default-reranking",
        "DELETE /api/providers/default-feedback-curation",
        "DELETE /api/providers/default-memory-curator",
        "DELETE /api/providers/default-skill-learning",
        "DELETE /api/providers/default-speech-to-text",
        "DELETE /api/providers/default-text-to-speech",
        "GET /api/admin/accounts",
        "GET /api/admin/accounts/{accountId}/remote-roots",
        "GET /api/admin/audit",
        "GET /api/admin/feedback",
        "GET /api/admin/feedback/summary",
        "GET /api/admin/feedback/topics",
        "GET /api/admin/feedback/topics/{topicId}",
        "GET /api/admin/feedback/{feedbackId}/review",
        "GET /api/admin/mail-settings",
        "GET /api/admin/providers",
        "GET /api/admin/usage",
        "GET /api/admin/usage/users",
        "GET /api/channel-plugins",
        "GET /api/command-templates",
        "GET /api/https",
        "GET /api/language-packs",
        "GET /api/language-packs/runtime",
        "GET /api/runtime",
        "GET /api/settings",
        "GET /api/settings/subagents",
        "GET /api/ebay/settings",
        "GET /api/web-search/settings",
        "POST /api/admin/feedback/jobs/{jobId}/retry",
        "POST /api/admin/feedback/overview/refresh",
        "POST /api/admin/feedback/topics/{topicId}/merge",
        "POST /api/admin/feedback/topics/{topicId}/split",
        "POST /api/admin/feedback/{feedbackId}/decline",
        "POST /api/admin/feedback/{feedbackId}/messages",
        "POST /api/admin/feedback/{feedbackId}/ready",
        "POST /api/admin/feedback/{feedbackId}/reopen",
        "POST /api/command-templates",
        "POST /api/language-packs/{id}/install",
        "POST /api/ebay/test",
        "POST /api/web-search/test",
        "PUT /api/admin/feedback/topics/{topicId}/status",
        "PUT /api/admin/feedback/{feedbackId}/note",
        "PUT /api/admin/providers/default-chat/{providerId}",
        "PUT /api/command-templates/{templateId}",
        "PUT /api/providers/default-compaction/{providerId}",
        "PUT /api/providers/default-embedding/{providerId}",
        "PUT /api/providers/default-image-generation/{providerId}",
        "PUT /api/providers/default-music-generation/{providerId}",
        "PUT /api/providers/default-sound-effect-generation/{providerId}",
        "PUT /api/providers/default-reranking/{providerId}",
        "PUT /api/providers/default-feedback-curation/{providerId}",
        "PUT /api/providers/default-memory-curator/{providerId}",
        "PUT /api/providers/default-skill-learning/{providerId}",
        "PUT /api/providers/default-speech-to-text/{providerId}",
        "PUT /api/providers/default-text-to-speech/{providerId}",
        "PUT /api/settings",
        "PUT /api/settings/subagents",
        "PUT /api/ebay/settings",
        "PUT /api/web-search/settings",
    ];

    // The same, with a fresh password check: every administrative account, invitation, role and state operation (spec 18), and
    // the HTTPS and recovery-mail services.
    private static readonly string[] AdministratorFresh =
    [
        "DELETE /api/admin/accounts/{accountId}",
        "DELETE /api/admin/accounts/{accountId}/invitation",
        "DELETE /api/admin/mail-settings",
        "DELETE /api/https",
        "POST /api/admin/accounts",
        "POST /api/admin/accounts/{accountId}/disable",
        "POST /api/admin/accounts/{accountId}/invitation",
        "POST /api/admin/accounts/{accountId}/reactivate",
        "POST /api/admin/accounts/{accountId}/sessions/revoke",
        "POST /api/admin/mail-settings/test",
        "PUT /api/admin/accounts/{accountId}/network-allowlist",
        "PUT /api/admin/accounts/{accountId}/remote-roots",
        "PUT /api/admin/accounts/{accountId}/role",
        "PUT /api/admin/mail-settings",
        "PUT /api/https",
    ];

    // Cloak connections are instance configuration (spec 10.1).
    private static readonly string[] CloakConnections =
    [
        "DELETE /api/channel-accounts/{accountId}",
        "DELETE /api/channel-accounts/{accountId}/authentication",
        "GET /api/channel-accounts",
        "GET /api/channel-accounts/{accountId}/authentication",
        "GET /api/channel-accounts/{accountId}/directory",
        "GET /api/channel-accounts/{accountId}/directory/users",
        "GET /api/channel-accounts/{accountId}/failures",
        "GET /api/channel-accounts/{accountId}/routes",
        "GET /api/channel-accounts/{accountId}/runtime",
        "POST /api/channel-accounts",
        "POST /api/channel-accounts/{accountId}/failures/dismiss",
        "PUT /api/channel-accounts/{accountId}",
        "PUT /api/channel-accounts/{accountId}/authentication",
        "PUT /api/channel-accounts/{accountId}/voice-follow-target",
    ];

    // Administrator plus ownership of the binding (spec 10.1): the role gate is here, ownership is row-level security.
    private static readonly string[] CloakBindings =
    [
        "DELETE /api/channel-bindings/{bindingId}",
        "GET /api/channel-bindings",
        "GET /api/channel-bindings/conversations",
        "GET /api/channel-bindings/tools",
        "GET /api/channel-bindings/{bindingId}/channel-name",
        "GET /api/channel-bindings/{bindingId}/voice",
        "GET /api/channel-bindings/{bindingId}/voice/activity",
        "GET /api/channel-bindings/{bindingId}/voice/context",
        "GET /api/channel-bindings/{bindingId}/voice/participants",
        "POST /api/channel-bindings",
        "POST /api/channel-bindings/{bindingId}/conversation",
        "POST /api/channel-bindings/{bindingId}/voice/join",
        "POST /api/channel-bindings/{bindingId}/voice/leave",
        "PUT /api/channel-bindings/{bindingId}",
        "PUT /api/channel-bindings/{bindingId}/allowed-users",
    ];

    // MCP servers, credentials, sign-in, trust and approval are instance configuration (spec 9.1, 9.3). A User consumes
    // them through the conversation routes in the User list above.
    private static readonly string[] McpConfiguration =
    [
        "DELETE /api/mcp/servers/{id}",
        "GET /api/mcp/servers",
        "GET /api/mcp/servers/{id}",
        "GET /api/mcp/servers/{id}/prompts",
        "GET /api/mcp/servers/{id}/tools",
        "POST /api/mcp/servers",
        "POST /api/mcp/servers/{id}/oauth/cancel",
        "POST /api/mcp/servers/{id}/oauth/complete",
        "POST /api/mcp/servers/{id}/oauth/sign-out",
        "POST /api/mcp/servers/{id}/oauth/start",
        "POST /api/mcp/servers/{id}/refresh",
        "POST /api/mcp/servers/{id}/test",
        "POST /api/mcp/servers/{id}/tools/{toolName}/approve",
        "PUT /api/mcp/servers/{id}",
        "PUT /api/mcp/servers/{id}/tools/{toolName}",
    ];

    private static string Normalize(string pattern) => System.Text.RegularExpressions.Regex.Replace(pattern, "{([^}:]+)(:[^}]*)?}", "{$1}");

    private static IReadOnlyDictionary<string, Endpoint> Registered(IServiceProvider services)
    {
        var routes = new Dictionary<string, Endpoint>(StringComparer.Ordinal);
        foreach (var endpoint in services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>())
        {
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            foreach (var method in methods is { Count: > 0 } ? methods : ["ANY"])
                routes[$"{method} {Normalize(endpoint.RoutePattern.RawText!)}"] = endpoint;
        }
        return routes;
    }

    private static bool HasPolicy(Endpoint endpoint, string policy) =>
        endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(data => data.Policy == policy);
    private static bool IsAnonymous(Endpoint endpoint) => endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
    private static bool IsFresh(Endpoint endpoint) => endpoint.Metadata.GetMetadata<RequireFreshAuthenticationAttribute>() is not null;

    private static DatabaseApplicationFactory Factory(string role) =>
        new(PostgreSqlFactAttribute.ConnectionString!, new CurrentUser(Guid.NewGuid(), "Classified", role));

    [PostgreSqlFact]
    public void EveryRegisteredRouteHasExactlyOneClassificationWithItsGate()
    {
        using var factory = Factory(AccountRoles.Administrator);
        var routes = Registered(factory.Services);
        string[][] all = [Health, Public, Machine, User, UserFresh, SharedOrOwnNative, GlobalOrOwnRule, OwnNative, OwnNativeFresh, Administrator, AdministratorFresh,
            CloakConnections, CloakBindings, McpConfiguration];
        var classified = all.SelectMany(list => list).ToArray();
        Assert.Equal(classified.Length, classified.Distinct(StringComparer.Ordinal).Count());
        var unclassified = routes.Keys.Except(classified, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Assert.True(unclassified.Length == 0, "Classify these routes in EndpointClassificationTests: " + string.Join(", ", unclassified));
        var stale = classified.Except(routes.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Assert.True(stale.Length == 0, "These classified routes no longer exist: " + string.Join(", ", stale));

        // The anonymous allowlist is small, reviewed, and exact: everything else falls to the authenticated default.
        Assert.Equal(Health.Concat(Public).Concat(Machine).Order(StringComparer.Ordinal),
            routes.Where(route => IsAnonymous(route.Value)).Select(route => route.Key).Order(StringComparer.Ordinal));
        var authorization = factory.Services.GetRequiredService<IOptions<AuthorizationOptions>>().Value;
        Assert.NotNull(authorization.FallbackPolicy);
        Assert.Contains(authorization.FallbackPolicy!.Requirements, requirement => requirement is Microsoft.AspNetCore.Authorization.Infrastructure.DenyAnonymousAuthorizationRequirement);

        foreach (var route in Administrator.Concat(AdministratorFresh).Concat(CloakConnections).Concat(CloakBindings).Concat(McpConfiguration))
            Assert.True(HasPolicy(routes[route], AccountPolicies.Administrator), route);
        foreach (var route in User.Concat(UserFresh).Concat(SharedOrOwnNative).Concat(GlobalOrOwnRule).Concat(OwnNative).Concat(OwnNativeFresh))
            Assert.False(HasPolicy(routes[route], AccountPolicies.Administrator), route);
        // Both ways, so a gate lost from a route or added to one is noticed.
        string[] fresh = [.. UserFresh, .. OwnNativeFresh, .. AdministratorFresh];
        foreach (var route in classified)
            Assert.True(IsFresh(routes[route]) == fresh.Contains(route, StringComparer.Ordinal), route);
    }

    [PostgreSqlFact]
    public async Task AUserIsRefusedEveryAdministrativeRouteBeforeAnyHandlerRuns()
    {
        await using var factory = Factory(AccountRoles.User);
        using var client = factory.CreateClient();
        foreach (var route in Administrator.Concat(AdministratorFresh).Concat(CloakConnections).Concat(CloakBindings).Concat(McpConfiguration))
        {
            var parts = route.Split(' ');
            var path = System.Text.RegularExpressions.Regex.Replace(parts[1], "{(providerId|ruleId|templateId|accountId|bindingId|feedbackId|topicId|jobId)}", Guid.NewGuid().ToString());
            path = path.Replace("{toolName}", "tool", StringComparison.Ordinal);
            // Language packs are named; an MCP server is a GUID, and the wrong shape would miss the route altogether.
            path = path.Replace("{id}", path.StartsWith("/api/mcp/", StringComparison.Ordinal) ? Guid.NewGuid().ToString() : "python", StringComparison.Ordinal);
            using var request = new HttpRequestMessage(new HttpMethod(parts[0]), path);
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{route}: {response.StatusCode}");
        }
    }
}

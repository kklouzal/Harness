internal static class DenyRuleEndpoints
{
    private const int MaxPosition = 1_000_000;
    private const int MaxEvaluatedCommandLength = ExecTool.MaxCommandLength;

    // Every signed-in account reads the rules that bind it (the Global ones and its own) and manages the rules of its own
    // agents and projects. A Global rule binds every account, so only an Administrator writes one: the store decides that
    // by the rule's stored and requested scope, and the handlers answer 403 with the reason.
    internal static void MapDenyRules(this WebApplication app)
    {
        app.MapGet("/api/rules", ListAsync);
        app.MapPost("/api/rules", CreateAsync);
        app.MapPost("/api/rules/evaluate", EvaluateAsync);
        app.MapPut("/api/rules/{ruleId:guid}", UpdateAsync);
        app.MapDelete("/api/rules/{ruleId:guid}", DeleteAsync);
    }

    private static bool IsAdministrator(CurrentIdentity identity) => identity.User.Role == AccountRoles.Administrator;

    private static async Task<IResult> ListAsync(DenyRuleStore store, BashParserLibrary parser,
        CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        var rules = await store.ListAsync(currentIdentity.User.Id, cancellationToken);
        return Results.Ok(new
        {
            rules = rules.Select(ToResponse),
            // Whether this caller may add, change or delete Global rules; its own Agent and Project rules always.
            canEditGlobal = IsAdministrator(currentIdentity),
            parser = ParserStatus(parser),
            knownTools = DenyRuleValidation.KnownToolNames.Order(StringComparer.Ordinal),
        });
    }

    private static async Task<IResult> CreateAsync(RuleRequest request, DenyRuleStore store,
        CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        var input = Validate(request, out var error);
        if (input is null) return Results.BadRequest(new { error });
        var result = await store.CreateAsync(currentIdentity.User.Id, IsAdministrator(currentIdentity), input, cancellationToken);
        return result.Status switch
        {
            DenyRuleMutationStatus.Succeeded => Results.Created($"/api/rules/{result.Rule!.Id}", ToResponse(result.Rule)),
            _ => Refused(result.Status) ?? Results.NotFound(new { error = AccountGone })
        };
    }

    private static async Task<IResult> UpdateAsync(Guid ruleId, RuleRequest request, DenyRuleStore store,
        CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        if (request.ExpectedRevision is not > 0)
            return Results.BadRequest(new { error = "expectedRevision must be the rule's current positive revision." });
        var input = Validate(request, out var error);
        if (input is null) return Results.BadRequest(new { error });
        var result = await store.UpdateAsync(currentIdentity.User.Id, IsAdministrator(currentIdentity), ruleId, request.ExpectedRevision.Value, input, cancellationToken);
        return result.Status switch
        {
            DenyRuleMutationStatus.Succeeded => Results.Ok(ToResponse(result.Rule!)),
            DenyRuleMutationStatus.Conflict => Results.Conflict(new { error = "The rule changed since it was loaded. Refresh and try again." }),
            _ => Refused(result.Status) ?? Results.NotFound(new { error = RuleGone })
        };
    }

    private static async Task<IResult> DeleteAsync(Guid ruleId, long? expectedRevision, DenyRuleStore store,
        CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        if (expectedRevision is <= 0)
            return Results.BadRequest(new { error = "expectedRevision must be positive when supplied." });
        var status = await store.DeleteAsync(currentIdentity.User.Id, IsAdministrator(currentIdentity), ruleId, expectedRevision, cancellationToken);
        return status switch
        {
            DenyRuleMutationStatus.Succeeded => Results.NoContent(),
            DenyRuleMutationStatus.Conflict => Results.Conflict(new { error = "The rule changed since it was loaded. Refresh before deleting it." }),
            _ => Refused(status) ?? Results.NotFound(new { error = RuleGone })
        };
    }

    private const string RuleGone = "This rule no longer exists. Reload the rules.";
    // The caller's account row went away between the request's sign-in check and the write.
    private const string AccountGone = "Your account no longer exists, so the rule was not saved. Sign in again.";

    // A write the caller can understand and act on: a Global rule without the Administrator role, a rule added or moved
    // to a full registry, or one saved for an agent or project that does not exist (a mistyped project ID, an agent
    // deleted meanwhile).
    private static IResult? Refused(DenyRuleMutationStatus status) => status switch
    {
        DenyRuleMutationStatus.GlobalNeedsAdministrator => Results.Json(new
        {
            error = "Global rules apply to every account, so only an Administrator can add, change or delete them. You can add rules for your own agents and projects.",
            code = "administrator_required",
        }, statusCode: StatusCodes.Status403Forbidden),
        DenyRuleMutationStatus.LimitReached => Results.Conflict(new { error = $"At most {DenyRuleStore.MaxRulesPerOwner} rules can be saved. Delete unused rules first." }),
        DenyRuleMutationStatus.AgentNotFound => Results.NotFound(new { error = "The agent this rule names no longer exists. Choose another agent." }),
        DenyRuleMutationStatus.ProjectNotFound => Results.NotFound(new { error = "No project of yours has this ID. Check the ID, or open the rules from the project's own settings so it is filled in." }),
        _ => null
    };

    /// <summary>
    /// Checks a command, tool or path against the rules that would apply to the given agent
    /// (and project) without running anything. Scripts are read from that agent's workspace.
    /// </summary>
    private static async Task<IResult> EvaluateAsync(EvaluateRequest request, DenyRuleStore store, DenyRuleToolPolicy policy,
        BashParserLibrary parser, WorkspaceSettings workspaces, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        var subjects = (request.Command is null ? 0 : 1) + (request.Tool is null ? 0 : 1) + (request.Path is null ? 0 : 1);
        if (subjects != 1)
            return Results.BadRequest(new { error = "Supply exactly one of command, tool or path." });
        if (request.Command is not null && (string.IsNullOrWhiteSpace(request.Command) || !TextBounds.IsPersistable(request.Command)
            || request.Command.Length > MaxEvaluatedCommandLength))
            return Results.BadRequest(new { error = $"command must be nonblank text of at most {MaxEvaluatedCommandLength} characters." });
        if (request.Tool is not null && !DenyRuleValidation.KnownToolNames.Contains(request.Tool))
            return Results.BadRequest(new { error = "tool must name a Harness tool." });
        PathAccess? access = null;
        if (request.Path is not null)
        {
            access = DenyRuleNames.ParseAccess(request.Access);
            if (string.IsNullOrWhiteSpace(request.Path) || !TextBounds.IsPersistable(request.Path) || request.Path.Length > 4096 || access is null)
                return Results.BadRequest(new { error = "path needs 1 to 4096 characters and access 'read', 'write' or 'read_write'." });
        }
        else if (request.Access is not null)
            return Results.BadRequest(new { error = "access applies only to a path." });
        var owner = currentIdentity.User.Id;
        if (request.AgentId is { } agentId && !await store.AgentExistsAsync(owner, agentId, cancellationToken))
            return Results.NotFound(new { error = "The agent to test as no longer exists. Choose another agent." });
        var rules = await DenyRuleToolPolicy.LoadRuleSetAsync(store, owner, request.AgentId, request.ProjectId, null, cancellationToken);
        var workspace = request.AgentId is { } agent ? workspaces.EnsureAgentWorkspace(owner, agent) : null;
        // The call that would carry the subject, so tool rules on it are reported too.
        var tool = request.Tool ?? (request.Command is not null ? ExecTool.Name : access switch
        {
            PathAccess.Read => FileTools.ReadName,
            PathAccess.Write => FileTools.CreateName,
            _ => FileTools.EditName
        });
        var operation = new ToolPolicyOperation(tool, request.Command, request.Path is null ? [] : [new(request.Path, access!.Value)]);
        DenyRuleEvaluation evaluation;
        if (request.Path is not null && workspace is null)
        {
            // Without an agent there is no workspace to resolve against; check the path as written.
            var normalized = BashCommandAnalyzer.NormalizeRelative(request.Path.TrimStart('/'));
            evaluation = normalized is null
                ? new([], [], null)
                : DenyRuleEvaluator.Evaluate(rules, new(tool, null, [(normalized, access!.Value)]),
                    () => throw new InvalidOperationException("Path checks do not analyse shell text."), null);
        }
        else
        {
            evaluation = policy.Evaluate(rules, workspace, operation);
        }
        var analysis = evaluation.Analysis;
        return Results.Ok(new
        {
            allowed = evaluation.Denials.Count == 0,
            analysed = analysis is not null,
            denials = evaluation.Denials.Select(denial => new
            {
                subjectKind = denial.SubjectKind,
                subject = denial.Subject,
                construct = denial.Construct,
                reason = denial.Reason,
                suggestion = denial.Suggestion,
                uncertain = denial.Uncertain,
                scope = denial.Scope is { } scope ? DenyRuleNames.Scope(scope) : null,
                rule = denial.Rule is null ? null : ToResponse(denial.Rule),
            }),
            matches = evaluation.Matches.Select(match => new
            {
                subjectKind = match.SubjectKind,
                subject = match.Subject,
                scope = DenyRuleNames.Scope(match.Scope),
                match = match.Match == PatternMatch.Definite ? "definite" : "possible",
                rule = ToResponse(match.Rule),
            }),
            commands = analysis?.Commands.Select(command => new
            {
                argv = command.Argv.Select(word => word.Literal ?? word.Source),
                dynamic = command.Argv.Select(word => !word.IsLiteral),
                origin = command.Origin,
            }),
            paths = analysis?.Paths.Select(path => new
            {
                path = path.Path.Literal ?? path.Path.Source,
                access = DenyRuleNames.Access(path.Access),
                construct = path.Construct,
                origin = path.Origin,
            }),
            opaque = analysis?.Opaque.Select(item => new
            {
                construct = item.Construct,
                source = item.Source,
                suggestion = item.Suggestion,
                origin = item.Origin,
            }),
            parser = ParserStatus(parser),
        });
    }

    private static object ParserStatus(BashParserLibrary parser) => new
    {
        available = parser.Parser is not null,
        error = parser.Diagnostic,
    };

    private static DenyRuleInput? Validate(RuleRequest request, out string? error)
    {
        error = null;
        var scope = DenyRuleNames.ParseScope(request.Scope);
        if (scope is null)
        {
            error = "scope must be 'global', 'project' or 'agent'.";
            return null;
        }
        switch (scope)
        {
            case DenyRuleScope.Global when request.AgentId is not null || request.ProjectId is not null:
                error = "Global rules take neither agentId nor projectId.";
                return null;
            case DenyRuleScope.Agent when request.AgentId is null || request.AgentId == Guid.Empty || request.ProjectId is not null:
                error = "Agent rules need agentId and no projectId.";
                return null;
            case DenyRuleScope.Project when request.ProjectId is null || request.ProjectId == Guid.Empty || request.AgentId is not null:
                error = "Project rules need projectId and no agentId.";
                return null;
        }
        if (request.Position is < 0 or > MaxPosition)
        {
            error = $"position must be from 0 to {MaxPosition}.";
            return null;
        }
        var definition = DenyRuleValidation.Validate(request.Kind, request.Effect, request.Access, request.Pattern, request.Note, out error);
        return definition is null ? null
            : new(scope.Value, request.ProjectId, request.AgentId, definition, request.Enabled ?? true, request.Position);
    }

    internal static object ToResponse(DenyRule rule)
    {
        string? validationError = null;
        if (rule.Kind != DenyRuleKind.Network)
            DenyRuleValidation.Compile(new(rule.Kind, rule.Effect, rule.Access, rule.Pattern, rule.Note), out validationError);
        return new
        {
            id = rule.Source == DenyRuleSource.ProjectFile ? (Guid?)null : rule.Id,
            scope = DenyRuleNames.Scope(rule.Scope),
            projectId = rule.ProjectId,
            agentId = rule.AgentId,
            kind = DenyRuleNames.Kind(rule.Kind),
            effect = DenyRuleNames.Effect(rule.Effect),
            access = DenyRuleNames.Access(rule.Access),
            pattern = rule.Pattern,
            note = rule.Note,
            enabled = rule.Enabled,
            position = rule.Position,
            defaultKey = rule.DefaultKey,
            source = rule.Source == DenyRuleSource.ProjectFile ? "project_file" : "settings",
            revision = rule.Revision,
            createdAt = rule.Source == DenyRuleSource.ProjectFile ? (DateTime?)null : rule.CreatedAt,
            updatedAt = rule.Source == DenyRuleSource.ProjectFile ? (DateTime?)null : rule.UpdatedAt,
            validationError,
        };
    }

    internal sealed record RuleRequest(
        string? Scope,
        Guid? ProjectId,
        Guid? AgentId,
        string? Kind,
        string? Effect,
        string? Access,
        string? Pattern,
        string? Note,
        bool? Enabled,
        int? Position,
        long? ExpectedRevision);

    internal sealed record EvaluateRequest(
        Guid? AgentId,
        Guid? ProjectId,
        string? Command,
        string? Tool,
        string? Path,
        string? Access);
}

using System.Globalization;
using System.Text;

/// <summary>
/// What the upstream (GitHub pull-request) subsystem needs from the projects module (GAP-REPORT
/// §4.3/§4.5), implemented by <see cref="CodingUpstreamDirectory"/>. Every lookup is owner-scoped and
/// returns null when the project or branch does not exist for that owner; failures propagate.
/// </summary>
internal interface IUpstreamProjectDirectory
{
    /// <summary>The owner's project, including projects still being created (clone).</summary>
    Task<UpstreamProjectRecord?> FindProjectAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken);

    /// <summary>
    /// The coding branch of a conversation (project_branches), with its current tip commit. Resolving the tip
    /// reads the repository through the owner's execution runtime, which may start the owner's Pod; a caller that
    /// already knows the tip (the commit it just pushed) passes <paramref name="knownTip"/>, and nothing is started.
    /// </summary>
    Task<UpstreamBranchRecord?> FindConversationBranchAsync(Guid ownerUserId, Guid conversationId,
        CancellationToken cancellationToken, string? knownTip = null);

    /// <summary>The project of a conversation's coding branch, from the database only: never reads the repository or starts the owner's Pod.</summary>
    Task<Guid?> FindConversationProjectAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken);

    /// <summary>
    /// The pull request of this branch was merged on GitHub: mark the conversation merged and
    /// archive its branch (GAP-REPORT §4.6). Called again after a failure, so it must be idempotent.
    /// </summary>
    Task MarkBranchMergedAsync(Guid ownerUserId, Guid projectId, Guid conversationId, string? mergeCommit,
        CancellationToken cancellationToken);

    /// <summary>Local default branch now points at <paramref name="commit"/> (fast-forwarded from upstream).</summary>
    Task DefaultBranchUpdatedAsync(Guid ownerUserId, Guid projectId, string commit, CancellationToken cancellationToken);
}

/// <param name="LocalDefaultBranch">The project's local main (a read-only mirror of the upstream default branch).</param>
/// <remarks>Offline remote storage is not a project property here: every repository access goes through
/// <see cref="UpstreamGitRunner.OpenRepositoryAsync"/>, the storage gate (<c>storage_offline</c>).</remarks>
internal sealed record UpstreamProjectRecord(
    Guid ProjectId,
    Guid OwnerUserId,
    string Name,
    string LocalDefaultBranch);

/// <param name="BranchSlug">The conversation part of the branch name (local <c>harness/&lt;slug&gt;</c>); the pushed branch is the project's prefix plus this slug.</param>
/// <param name="TipCommit">The branch tip (the latest turn commit); uncommitted worktree changes are not part of a pull request.</param>
/// <param name="TurnSummaries">Turn-commit subjects, oldest first, for the pull request body.</param>
internal sealed record UpstreamBranchRecord(
    Guid ProjectId,
    Guid ConversationId,
    string BranchSlug,
    string TipCommit,
    string? Title,
    IReadOnlyList<string> TurnSummaries);

/// <summary>A GitHub repository named by a strictly validated <c>https://github.com/&lt;owner&gt;/&lt;repo&gt;(.git)</c> URL.</summary>
internal sealed record GitHubRepository(string Owner, string Name)
{
    internal const int MaximumOwnerLength = 39;
    internal const int MaximumNameLength = 100;
    private const string Prefix = "https://github.com/";

    internal string FullName => $"{Owner}/{Name}";
    internal string WebUrl => Prefix + FullName;

    /// <summary>
    /// Accepts exactly <c>https://github.com/OWNER/REPO</c> with an optional <c>.git</c> suffix: no
    /// other scheme, host, port, user information, path, query, fragment, whitespace or trailing slash.
    /// </summary>
    internal static bool TryParse(string? url, out GitHubRepository? repository, out string? error)
    {
        repository = null;
        error = "The upstream must be an HTTPS GitHub repository address: https://github.com/OWNER/REPOSITORY.";
        if (url is null || url.Length > Prefix.Length + MaximumOwnerLength + 1 + MaximumNameLength + 4
            || !url.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var path = url[Prefix.Length..];
        var slash = path.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0) return false;
        var owner = path[..slash];
        var name = path[(slash + 1)..];
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (!IsOwner(owner) || !IsName(name)) return false;
        repository = new(owner, name);
        error = null;
        return true;
    }

    // GitHub account names: ASCII letters, digits and single inner hyphens.
    internal static bool IsOwner(string? value) =>
        value is { Length: >= 1 and <= MaximumOwnerLength } && value[0] != '-' && value[^1] != '-'
        && !value.Contains("--", StringComparison.Ordinal) && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    internal static bool IsName(string? value) =>
        value is { Length: >= 1 and <= MaximumNameLength } && value is not ("." or "..")
        && !value.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}

/// <summary>Branch-name rules for the names Harness fetches and pushes (a strict subset of git check-ref-format).</summary>
internal static class UpstreamRefNames
{
    internal const int MaximumBranchLength = 200;
    internal const int MaximumPrefixLength = 100;
    internal const int MaximumSlugLength = 63;
    internal const int MaximumProjectSlugLength = 40;
    internal const string ShaPattern = "^[0-9a-f]{40}$";

    /// <summary>A branch name: <c>/</c>-separated components of ASCII letters, digits, <c>. _ -</c>.</summary>
    internal static bool IsBranch(string? value) =>
        value is { Length: >= 1 and <= MaximumBranchLength } && ValidComponents(value.Split('/'));

    /// <summary>A pushed-branch prefix: one or more branch components, ending with <c>/</c>.</summary>
    internal static bool IsPrefix(string? value) =>
        value is { Length: >= 2 and <= MaximumPrefixLength } && value[^1] == '/' && ValidComponents(value[..^1].Split('/'));

    /// <summary>The conversation slug of a coding branch (projects module: <c>harness/&lt;slug&gt;</c>).</summary>
    internal static bool IsSlug(string? value) =>
        value is { Length: >= 1 and <= MaximumSlugLength } && (char.IsAsciiLetterLower(value[0]) || char.IsAsciiDigit(value[0]))
        && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    internal static bool IsCommit(string? value) =>
        value is { Length: 40 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    /// <summary>True when a branch under <paramref name="prefix"/> could equal or contain <paramref name="defaultBranch"/>.</summary>
    internal static bool PrefixCovers(string prefix, string defaultBranch) =>
        (defaultBranch + "/").StartsWith(prefix, StringComparison.Ordinal);

    /// <summary>Default prefix <c>harness/&lt;project-slug&gt;/</c> (GAP-REPORT §4.5).</summary>
    internal static string DefaultPrefix(Guid projectId, string projectName)
    {
        var slug = Slug(projectName, MaximumProjectSlugLength);
        if (slug.Length == 0) slug = "project-" + projectId.ToString("N")[..8];
        return $"harness/{slug}/";
    }

    /// <summary>
    /// The ref-name slug of a title (project prefixes, conversation branches): lowercase ASCII
    /// letters and digits after compatibility decomposition (so accents drop), every other run
    /// as one inner hyphen, at most <paramref name="maximumLength"/> characters; empty when
    /// nothing is left.
    /// </summary>
    internal static string Slug(string text, int maximumLength)
    {
        var builder = new StringBuilder(maximumLength);
        foreach (var character in text.Normalize(NormalizationForm.FormKD))
        {
            if (builder.Length == maximumLength) break;
            if (char.IsAsciiLetterOrDigit(character)) builder.Append(char.ToLowerInvariant(character));
            else if (builder.Length > 0 && builder[^1] != '-'
                     && CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                builder.Append('-');
        }
        return builder.ToString().Trim('-');
    }

    private static bool ValidComponents(string[] components) => components.All(component =>
        component.Length > 0 && component[0] != '.' && component[^1] != '.'
        && !component.EndsWith(".lock", StringComparison.Ordinal) && !component.Contains("..", StringComparison.Ordinal)
        && component != "HEAD"
        && component.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'));
}

/// <summary>
/// The GitHub hosts Harness talks to. Production is the fixed <see cref="GitHub"/> instance (git over
/// HTTPS at github.com, REST at api.github.com); nothing in configuration can change it. Tests use
/// <see cref="Loopback"/>, which only accepts a loopback address, so a fixture's plain-HTTP git
/// server can never be pointed at a real host.
/// </summary>
internal sealed class UpstreamEndpoints
{
    internal static readonly UpstreamEndpoints GitHub = new(new Uri("https://github.com/"), new Uri("https://api.github.com/"));

    private UpstreamEndpoints(Uri gitBase, Uri apiBase)
    {
        GitBase = gitBase;
        ApiBase = apiBase;
    }

    internal Uri GitBase { get; }
    internal Uri ApiBase { get; }

    /// <summary>The only transport the network runner allows (<c>protocol.&lt;name&gt;.allow=always</c>).</summary>
    internal string GitProtocol => GitBase.Scheme;

    internal static UpstreamEndpoints Loopback(Uri gitBase, Uri apiBase)
    {
        foreach (var uri in new[] { gitBase, apiBase })
            if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || !uri.IsLoopback
                || uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 || uri.Query.Length != 0)
                throw new ArgumentException("Test upstream endpoints must be loopback HTTP(S) origins.");
        return new(gitBase, apiBase);
    }

    internal string GitUrl(GitHubRepository repository) => new Uri(GitBase, repository.FullName + ".git").AbsoluteUri;

    /// <summary>The credential header applies only to the git host (git's URL-scoped <c>http.&lt;url&gt;.*</c> key).</summary>
    internal string ExtraHeaderKey => $"http.{GitBase.GetLeftPart(UriPartial.Authority)}/.extraHeader";
}

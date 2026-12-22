using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Stats;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>
/// GitHub over REST with a personal access token or a GitHub App sign-in (review engine design 8.3).
/// The host comes from <c>Review:CodeHosts:Hosts</c> by the target's host id: its base URL (GitHub
/// Enterprise Server or a proxy) and its token, or its app's installation token
/// (<see cref="GitHubAppTokens"/>), sent as a bearer token and never logged. Every GET is conditional through
/// <see cref="CodeHostResponseCache"/>, so an unchanged resource costs a 304, which GitHub does not
/// count against the rate limit.
/// </summary>
public sealed class GitHubCodeHost(
    HttpClient http,
    IOptions<ReviewCodeHostSettings> settings,
    CodeHostResponseCache cache,
    GitHubAppTokens? appTokens = null,
    TimeProvider? time = null,
    ILogger<GitHubCodeHost>? logger = null,
    CodeHostCallStats? callStats = null,
    IOptions<ReviewCodeHostCallSettings>? callSettings = null,
    ReviewPrStates? prStates = null) : ICodeHost
{
    private static readonly ReviewCodeHostCallSettings DefaultCalls = new();
    private readonly GitHubAppTokens _appTokens = appTokens ?? new GitHubAppTokens();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, string> _postingLogins = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>GitHub #324: <c>Review:CodeHostCalls</c>, read per use.</summary>
    private ReviewCodeHostCallSettings Calls => callSettings?.Value ?? DefaultCalls;

    public const string DefaultApiRoot = "https://api.github.com";
    public const string JsonMediaType = "application/vnd.github+json";
    public const string DiffMediaType = "application/vnd.github.diff";
    public const string ApiVersion = "2022-11-28";
    internal const string MeterName = "Antiphon.Review.CodeHost";

    private const int PageSize = 100;

    /// <summary>CARD-2536: check runs on one head are read up to 10 pages (1000 runs); more fails the read closed.</summary>
    private const int MaxCheckRunPages = 10;

    private const int CompareFileLimit = 300;

    /// <summary>GitHub lists at most 3000 files for a PR.</summary>
    private const int MaxPages = 30;

    public bool Serves(ReviewHost kind) => kind == ReviewHost.GitHub;

    public const string RawMediaType = "application/vnd.github.raw";

    /// <summary>
    /// A machine user's review counts for branch protection; check runs need a GitHub App (design 8.2).
    /// Threads are resolved over GraphQL (<c>resolveReviewThread</c>): the thread node id is in no REST
    /// response, so a posted review reads its threads once over GraphQL (<see cref="PostReviewAsync"/>).
    /// </summary>
    public CodeHostCapabilities Capabilities { get; } = new(
        SupportsCheckRuns: false, CanResolveThreads: true, ApprovalCountsForMerge: true, SupportsAutoMerge: true,
        CanPostReviews: true, CanReplyToThreads: true, SupportsCommitStatuses: true, CanApprove: true, CanUpdateBranch: true,
        CanReadFiles: true, CanListPullRequests: true, CanPostConversation: true, CanMerge: true, CanReadTeamMembership: true,
        CanOpenPullRequests: true);

    /// <summary>A polling listing reads at most this many pages (1,000 open PRs or comments).</summary>
    public const int MaxListingPages = 10;

    /// <summary>The PR's review threads, a page at a time: each thread's node id and its first comment's database id.</summary>
    public const string ReviewThreadsQuery = """
        query($owner: String!, $name: String!, $number: Int!, $after: String) {
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              reviewThreads(first: 100, after: $after) {
                pageInfo { hasNextPage endCursor }
                nodes { id isResolved comments(first: 1) { nodes { databaseId } } }
              }
            }
          }
        }
        """;

    public const string ResolveThreadMutation = """
        mutation($threadId: ID!) {
          resolveReviewThread(input: { threadId: $threadId }) { thread { id isResolved } }
        }
        """;

    private const string ReviewThreadsByPullRequestQuery = """
        query($id: ID!, $after: String) {
          node(id: $id) {
            ... on PullRequest {
              reviewThreads(first: 100, after: $after) {
                pageInfo { hasNextPage endCursor }
                nodes { id isResolved comments(first: 1) { nodes { databaseId } } }
              }
            }
          }
        }
        """;

    /// <summary>GitHub lists at most this many threads per page; a PR is read up to <see cref="MaxThreadPages"/> pages.</summary>
    private const int MaxThreadPages = 10;

    public async Task<CodeHostPullRequest> GetPullRequestAsync(CodeHostTarget target, CancellationToken ct)
    {
        var issuer = ApiRoot(Host(target));
        var number = RequirePr(target);
        // GitHub #324: a fresh pull_request event's payload answers its own refresh's read (ReviewPrStates.FreshPayload).
        var reads = CodeHostCallContext.Current.Reads;
        var fromPayload = false;
        if (target.Repository is not { } wanted || reads is null || CodeHostCallContext.Current.LiveRead
            || !(fromPayload = reads.TryGet(CodeHostReadScope.PayloadKey(wanted.Key, number), _time.GetUtcNow(),
                TimeSpan.FromSeconds(Math.Max(1, Calls.PayloadSeconds)), out var body)))
            body = await GetAsync(target, $"{RepoPath(target)}/pulls/{number}", JsonMediaType, ct, issuer);
        using var doc = Parse(body, "pull request");
        var pullRequest = ParsePullRequest(doc.RootElement);
        var baseRef = doc.RootElement.GetProperty("base");
        if (!baseRef.TryGetProperty("repo", out var repository) || ReadId(repository) is not long repositoryId)
            return pullRequest;
        var identity = new CodeHostRepositoryIdentity(issuer, repositoryId);
        if (reads is not null)
        {
            // GitHub #324: the same pull request under the other URL form is answered too; both name the repository this body is of.
            var now = _time.GetUtcNow();
            reads.Remember(ReadKey(target.HostId, JsonMediaType, FormattableString.Invariant($"repositories/{repositoryId}/pulls/{number}")), body, now);
            if (Text(repository, "full_name")?.Split('/') is [{ Length: > 0 } owner, { Length: > 0 } name])
                reads.Remember(ReadKey(target.HostId, JsonMediaType,
                    $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/pulls/{number}"), body, now);
        }

        if (prStates is not null)
            await prStates.RecordReadAsync(identity.Key, doc.RootElement, fromPayload ? "event-payload" : "read", ct);
        return pullRequest with { Repository = identity };
    }

    public async Task<IReadOnlyList<string>?> ReadTemplateEvidenceAsync(CodeHostTarget target, CodeHostTemplateEvidence kind,
        string sha, CancellationToken ct)
    {
        async Task<JsonDocument> ReadAsync(string path) =>
            Parse(await GetAsync(target, path, JsonMediaType, ct), "template evidence");

        var repo = RepoPath(target);
        switch (kind)
        {
            case CodeHostTemplateEvidence.Languages:
                using (var result = await ReadAsync($"{repo}/languages"))
                    return result.RootElement.EnumerateObject().Take(100).Select(item => $"{item.Name}: {item.Value}").ToArray();
            case CodeHostTemplateEvidence.DefaultBranch:
                using (var result = await ReadAsync(repo))
                    return Text(result.RootElement, "default_branch") is { } branch ? [branch] : null;
            case CodeHostTemplateEvidence.Checks:
                using (var checks = await ReadAsync($"{repo}/commits/{Uri.EscapeDataString(sha)}/check-runs?per_page=100"))
                using (var statuses = await ReadAsync($"{repo}/commits/{Uri.EscapeDataString(sha)}/status?per_page=100"))
                    return new[] { $"Combined status: {Text(statuses.RootElement, "state")}" }.Concat(
                        statuses.RootElement.GetProperty("statuses").EnumerateArray().Take(100)
                            .Select(item => $"{Text(item, "context")}: {Text(item, "state")}")).Concat(
                        checks.RootElement.GetProperty("check_runs").EnumerateArray().Take(100)
                            .Select(item => $"{Text(item, "name")}: {Text(item, "status")} {Text(item, "conclusion")}")).ToArray();
            case CodeHostTemplateEvidence.Reviews:
                using (var result = await ReadAsync($"{repo}/pulls/{RequirePr(target)}/reviews?per_page=100"))
                    return result.RootElement.EnumerateArray().Take(100).Select(item =>
                        $"{Text(item.GetProperty("user"), "login")}: {Text(item, "state")}").ToArray();
            case CodeHostTemplateEvidence.CommentsSince:
                using (var commit = await ReadAsync($"{repo}/commits/{Uri.EscapeDataString(sha)}"))
                {
                    var date = Text(commit.RootElement.GetProperty("commit").GetProperty("committer"), "date");
                    if (!DateTimeOffset.TryParse(date, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var since))
                        return null;
                    using var comments = await ReadAsync($"{repo}/issues/{RequirePr(target)}/comments?per_page=100&since={Uri.EscapeDataString(since.ToString("O"))}");
                    return comments.RootElement.EnumerateArray().Take(100)
                        .Where(item => DateTimeOffset.TryParse(Text(item, "created_at"), out var when) && when > since)
                        .Select(item => $"{Text(item, "created_at")} {Text(item.GetProperty("user"), "login")}: {Text(item, "body")}").ToArray();
                }
            case CodeHostTemplateEvidence.LinkedIssues:
            case CodeHostTemplateEvidence.FilesViewed:
                using (var pull = await ReadAsync($"{repo}/pulls/{RequirePr(target)}"))
                {
                    if (Text(pull.RootElement, "node_id") is not { } id)
                        return null;
                    var connection = kind == CodeHostTemplateEvidence.LinkedIssues ? "closingIssuesReferences" : "files";
                    var fields = kind == CodeHostTemplateEvidence.LinkedIssues ? "number url title" : "path viewerViewedState";
                    var query = "query($id: ID!) { node(id: $id) { ... on PullRequest { "
                        + connection + "(first: 100) { nodes { " + fields + " } } } } }";
                    using var result = await GraphQlAsync(target, query, new Dictionary<string, object?> { ["id"] = id }, ct);
                    if (result.RootElement.GetProperty("data").GetProperty("node") is not { ValueKind: JsonValueKind.Object } node
                        || !node.TryGetProperty(connection, out var items) || items.ValueKind != JsonValueKind.Object)
                        return null;
                    return items.GetProperty("nodes").EnumerateArray().Take(100).Where(item => item.ValueKind == JsonValueKind.Object)
                        .Select(item => kind == CodeHostTemplateEvidence.LinkedIssues
                            ? $"#{item.GetProperty("number")} {Text(item, "title")} {Text(item, "url")}"
                            : $"{Text(item, "path")}: {Text(item, "viewerViewedState")}").ToArray();
                }
            default:
                return null;
        }
    }

    public async Task<bool> IsTeamMemberAsync(CodeHostTarget target, string organization, string team, string login, CancellationToken ct)
    {
        var path = $"orgs/{Uri.EscapeDataString(organization)}/teams/{Uri.EscapeDataString(team)}/memberships/{Uri.EscapeDataString(login)}";
        try
        {
            using var result = Parse(await GetAsync(target, path, JsonMediaType, ct, issuer: ApiRoot(Host(target)),
                requireExactEndpoint: true, organization: organization), "team membership");
            return Text(result.RootElement, "state") == "active";
        }
        catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.NotFound)
        {
            return false;
        }
    }

    /// <summary>GitHub #235: <c>GET orgs/{org}/teams</c>, paged (conditional requests through the response cache).</summary>
    public async Task<IReadOnlyList<CodeHostTeam>?> ListTeamsAsync(CodeHostTarget target, string organization, int maxTeams,
        CancellationToken ct)
    {
        var teams = new List<CodeHostTeam>();
        for (var page = 1; page <= 50 && teams.Count < maxTeams; page++)
        {
            var path = $"orgs/{Uri.EscapeDataString(organization)}/teams?per_page=100&page={page}";
            using var doc = Parse(await GetAsync(target, path, JsonMediaType, ct, issuer: ApiRoot(Host(target)),
                requireExactEndpoint: true, organization: organization), "organisation teams");
            var items = doc.RootElement.EnumerateArray().ToList();
            foreach (var item in items)
            {
                if (Text(item, "slug") is not { Length: > 0 } slug)
                    continue;
                var parent = item.TryGetProperty("parent", out var p) && p.ValueKind == JsonValueKind.Object ? Text(p, "slug") : null;
                teams.Add(new CodeHostTeam(slug, Text(item, "name") ?? slug, parent));
            }

            if (items.Count < 100)
                break;
        }

        return teams.Take(maxTeams).ToList();
    }

    /// <summary>GitHub #235: <c>GET orgs/{org}/teams/{slug}/members</c> for maintainers, then everyone (paged).</summary>
    public async Task<IReadOnlyList<CodeHostTeamMember>?> ListTeamMembersAsync(CodeHostTarget target, string organization,
        string teamSlug, CancellationToken ct)
    {
        var maintainers = await MembersAsync("maintainer");
        var all = await MembersAsync("all");
        var maintainerSet = maintainers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return all.Concat(maintainers).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(login => new CodeHostTeamMember(login, maintainerSet.Contains(login) ? "maintainer" : "member")).ToList();

        async Task<List<string>> MembersAsync(string role)
        {
            var logins = new List<string>();
            for (var page = 1; page <= 50; page++)
            {
                var path = $"orgs/{Uri.EscapeDataString(organization)}/teams/{Uri.EscapeDataString(teamSlug)}/members"
                    + $"?role={role}&per_page=100&page={page}";
                using var doc = Parse(await GetAsync(target, path, JsonMediaType, ct, issuer: ApiRoot(Host(target)),
                    requireExactEndpoint: true, organization: organization), "team members");
                var items = doc.RootElement.EnumerateArray().ToList();
                logins.AddRange(items.Select(item => Text(item, "login")).OfType<string>().Where(l => l.Length > 0));
                if (items.Count < 100)
                    break;
            }

            return logins;
        }
    }

    public async Task<(CodeHostRepositoryIdentity Identity, ReviewRepositoryMetadata Metadata)?> GetRepositoryMetadataAsync(
        CodeHostTarget target, CancellationToken ct)
    {
        var issuer = ApiRoot(Host(target));
        using var doc = Parse(await GetAsync(target, RepoPath(target), JsonMediaType, ct, issuer), "repository metadata");
        return ReadId(doc.RootElement) is long id
            ? (new CodeHostRepositoryIdentity(issuer, id), ReviewRepositoryMetadataJson.Read(doc.RootElement))
            : null;
    }

    public async Task<CodeHostRepositoryIdentity?> GetRepositoryIdentityAsync(CodeHostTarget target, CancellationToken ct)
    {
        var issuer = ApiRoot(Host(target));
        using var doc = Parse(await GetAsync(target, RepoPath(target), JsonMediaType, ct, issuer), "repository metadata");
        return ReadId(doc.RootElement) is long id ? new CodeHostRepositoryIdentity(issuer, id)
            : throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub returned repository metadata without an identity.");
    }

    /// <summary>
    /// The whole PR reads <c>pulls/{n}/files</c> page by page (it reflects the PR's current head); a
    /// recheck, a pinned range (GitHub #259) or a target with no PR reads <c>compare/{from}...{head}</c>, which lists at most 300 files.
    /// </summary>
    public async Task<IReadOnlyList<CodeHostChangedFile>> ListChangedFilesAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct)
    {
        if (!range.IsIncremental && !target.PinnedRange && target.PrNumber is { } number)
        {
            var files = new List<CodeHostChangedFile>();
            for (var page = 1; page <= MaxPages; page++)
            {
                var body = await GetAsync(target, $"{RepoPath(target)}/pulls/{number}/files?per_page={PageSize}&page={page}", JsonMediaType, ct);
                using var doc = Parse(body, "file list");
                var count = 0;
                foreach (var file in doc.RootElement.EnumerateArray())
                {
                    files.Add(ParseFile(file));
                    count++;
                }

                if (count < PageSize)
                    break;
            }

            return files;
        }

        var compare = await GetAsync(target, ComparePath(target, range), JsonMediaType, ct);
        using var compared = Parse(compare, "comparison");
        return compared.RootElement.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(ParseFile).ToList()
            : [];
    }

    /// <summary>The whole PR's diff from <c>pulls/{n}</c> (its current head); a recheck, a pinned range (GitHub #259) or no PR: the compare's.</summary>
    public Task<string> GetDiffAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct) =>
        !range.IsIncremental && !target.PinnedRange && target.PrNumber is { } number
            ? GetAsync(target, $"{RepoPath(target)}/pulls/{number}", DiffMediaType, ct)
            : GetAsync(target, ComparePath(target, range), DiffMediaType, ct);

    /// <summary>
    /// GitHub #296: the diff rebuilt from the changed-file list's patches: <c>pulls/{n}/files</c> (paged, up to 3,000 files) for the whole
    /// PR, else the compare's <c>files</c>. GitHub leaves the patch out for binary and very large files; those with additions or deletions
    /// are <see cref="CodeHostPatchDiff.Missing"/>.
    /// </summary>
    public async Task<CodeHostPatchDiff?> GetPatchDiffAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct)
    {
        var text = new System.Text.StringBuilder();
        var missing = new List<string>();
        if (!range.IsIncremental && !target.PinnedRange && target.PrNumber is { } number)
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var body = await GetAsync(target, $"{RepoPath(target)}/pulls/{number}/files?per_page={PageSize}&page={page}", JsonMediaType, ct);
                using var doc = Parse(body, "file list");
                var count = 0;
                foreach (var file in doc.RootElement.EnumerateArray())
                {
                    AddPatch(file);
                    count++;
                }

                if (count < PageSize)
                    break;
            }
        }
        else
        {
            var compare = await GetAsync(target, ComparePath(target, range), JsonMediaType, ct);
            using var compared = Parse(compare, "comparison");
            if (compared.RootElement.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var file in list.EnumerateArray())
                    AddPatch(file);
            }
        }

        return new CodeHostPatchDiff(text.ToString(), missing);

        void AddPatch(JsonElement file)
        {
            var parsed = ParseFile(file);
            if (file.TryGetProperty("patch", out var patch) && patch.ValueKind == JsonValueKind.String && patch.GetString() is { Length: > 0 } value)
                text.Append(PatchSection(parsed, value));
            else if (parsed.Additions + parsed.Deletions > 0)
                missing.Add(parsed.Path);
        }
    }

    /// <summary>GitHub #296: one file's patch as a <c>git diff</c> section (its header lines, then the hunks GitHub sent).</summary>
    public static string PatchSection(CodeHostChangedFile file, string patch)
    {
        var from = file.PreviousPath ?? file.Path;
        var text = new System.Text.StringBuilder().Append("diff --git a/").Append(from).Append(" b/").Append(file.Path).Append('\n');
        switch (file.Status)
        {
            case CodeHostFileStatus.Added:
                text.Append("new file mode 100644\n--- /dev/null\n+++ b/").Append(file.Path).Append('\n');
                break;
            case CodeHostFileStatus.Deleted:
                text.Append("deleted file mode 100644\n--- a/").Append(file.Path).Append("\n+++ /dev/null\n");
                break;
            case CodeHostFileStatus.Renamed when file.PreviousPath is not null:
                text.Append("rename from ").Append(from).Append("\nrename to ").Append(file.Path).Append("\n--- a/").Append(from)
                    .Append("\n+++ b/").Append(file.Path).Append('\n');
                break;
            default:
                text.Append("--- a/").Append(file.Path).Append("\n+++ b/").Append(file.Path).Append('\n');
                break;
        }

        text.Append(patch);
        if (!patch.EndsWith('\n'))
            text.Append('\n');
        return text.ToString();
    }

    /// <summary>
    /// GitHub #115: <c>GET compare/{base}...{head}</c>'s <c>commits</c>: the commits on head and not on base, oldest first, each with
    /// its parents and message (GitHub lists up to 250). GitHub #346: and its author and committer (git's name and email, and the
    /// GitHub account each maps to, when one does).
    /// </summary>
    public async Task<IReadOnlyList<CodeHostCommit>?> ListCommitsAsync(CodeHostTarget target, string baseSha, string headSha, CancellationToken ct)
    {
        var body = await GetAsync(target, $"{RepoPath(target)}/compare/{EscapeRef(baseSha)}...{EscapeRef(headSha)}", JsonMediaType, ct);
        using var doc = Parse(body, "comparison");
        if (!doc.RootElement.TryGetProperty("commits", out var commits) || commits.ValueKind != JsonValueKind.Array)
            return [];
        return commits.EnumerateArray()
            .Select(c => new CodeHostCommit(Text(c, "sha") ?? "",
                c.TryGetProperty("parents", out var parents) && parents.ValueKind == JsonValueKind.Array
                    ? parents.EnumerateArray().Select(p => Text(p, "sha")).OfType<string>().ToList()
                    : [],
                c.TryGetProperty("commit", out var commit) && commit.ValueKind == JsonValueKind.Object ? Text(commit, "message") ?? "" : "")
            {
                Author = CommitPerson(c, "author"),
                Committer = CommitPerson(c, "committer"),
            })
            .Where(c => c.Sha.Length > 0)
            .ToList();
    }

    // GitHub #346: commit.{author|committer} carries git's name and email; the top-level {author|committer} the GitHub account, or null.
    private static CodeHostCommitPerson? CommitPerson(JsonElement item, string role)
    {
        var git = item.TryGetProperty("commit", out var commit) && commit.ValueKind == JsonValueKind.Object
            && commit.TryGetProperty(role, out var person) && person.ValueKind == JsonValueKind.Object ? person : default;
        var account = item.TryGetProperty(role, out var user) && user.ValueKind == JsonValueKind.Object ? Text(user, "login") : null;
        var name = git.ValueKind == JsonValueKind.Object ? Text(git, "name") : null;
        var email = git.ValueKind == JsonValueKind.Object ? Text(git, "email") : null;
        return name is null && email is null && account is null ? null : new CodeHostCommitPerson(name, email, account);
    }

    /// <summary>GitHub #232: <c>GET tags</c>, up to three pages of 100, as the API orders them.</summary>
    public async Task<IReadOnlyList<CodeHostTag>?> ListTagsAsync(CodeHostTarget target, CancellationToken ct)
    {
        var tags = new List<CodeHostTag>();
        for (var page = 1; page <= 3; page++)
        {
            using var doc = ParseArray(await GetAsync(target, $"{RepoPath(target)}/tags?per_page={PageSize}&page={page}", JsonMediaType, ct), "tag list");
            var count = 0;
            foreach (var tag in doc.RootElement.EnumerateArray())
            {
                count++;
                if (Text(tag, "name") is { Length: > 0 } name && tag.TryGetProperty("commit", out var commit) && Text(commit, "sha") is { Length: > 0 } sha)
                    tags.Add(new CodeHostTag(name, sha));
            }

            if (count < PageSize)
                break;
        }

        return tags;
    }

    /// <summary>
    /// GitHub #239: <c>GET deployments?environment=</c>, the newest <paramref name="max"/> (at most 20), each with its latest status
    /// (<c>GET deployments/{id}/statuses?per_page=1</c>).
    /// </summary>
    public async Task<IReadOnlyList<CodeHostDeployment>?> ListDeploymentsAsync(CodeHostTarget target, string environment, int max, CancellationToken ct)
    {
        var count = Math.Clamp(max, 1, 20);
        using var doc = ParseArray(await GetAsync(target,
            $"{RepoPath(target)}/deployments?environment={Uri.EscapeDataString(environment)}&per_page={count}", JsonMediaType, ct), "deployment list");
        var deployments = new List<CodeHostDeployment>();
        foreach (var item in doc.RootElement.EnumerateArray().Take(count))
        {
            if (CodeHostDeployments.Parse(item) is not { } deployment)
                continue;
            using var statuses = ParseArray(await GetAsync(target,
                $"{RepoPath(target)}/deployments/{Uri.EscapeDataString(deployment.Id)}/statuses?per_page=1", JsonMediaType, ct), "deployment statuses");
            deployments.Add(statuses.RootElement.GetArrayLength() > 0 ? CodeHostDeployments.WithStatus(deployment, statuses.RootElement[0]) : deployment);
        }

        return deployments;
    }

    /// <summary>
    /// CARD-2418 (D-6): one <c>GET actions/workflows/{workflow}/runs?per_page=30</c> with the host's token and timeout: the
    /// <c>head_sha</c> of the first listed run (newest first) whose <c>display_title</c> or <c>name</c> is <paramref name="version"/> or
    /// whose <c>head_branch</c> is <paramref name="refName"/>, ordinal. A <c>head_sha</c> that is not 40 lowercase hex is not a commit.
    /// One page; no artifact or log. A <paramref name="workflow"/> that is not one file name or numeric id is refused unrequested.
    /// </summary>
    public async Task<string?> WorkflowHeadShaAsync(CodeHostTarget target, string workflow, string version, string refName, CancellationToken ct)
    {
        if (!IsWorkflowSegment(workflow))
            throw new CodeHostException(CodeHostFailureKind.InvalidRequest, "The workflow is not one file name or numeric workflow id.");
        using var doc = Parse(await GetAsync(target,
            $"{RepoPath(target)}/actions/workflows/{Uri.EscapeDataString(workflow)}/runs?per_page={WorkflowRunsPage}", JsonMediaType, ct), "workflow run list");
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub returned a workflow run list that is not a JSON object.");
        if (!doc.RootElement.TryGetProperty("workflow_runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var run in runs.EnumerateArray().Take(WorkflowRunsPage))
        {
            if (run.ValueKind != JsonValueKind.Object)
                continue;
            var named = string.Equals(Text(run, "display_title"), version, StringComparison.Ordinal)
                || string.Equals(Text(run, "name"), version, StringComparison.Ordinal)
                || string.Equals(Text(run, "head_branch"), refName, StringComparison.Ordinal);
            if (named && Text(run, "head_sha") is { } sha && IsFullSha(sha))
                return sha;
        }

        return null;
    }

    /// <summary>CARD-2418 (D-6): the one page of workflow runs read per lookup.</summary>
    private const int WorkflowRunsPage = 30;

    /// <summary>
    /// One URL path segment naming a workflow: 1 to 100 letters, digits, <c>.</c>, <c>_</c> or <c>-</c>, and not <c>.</c> or <c>..</c>
    /// (which a URL resolves into another path).
    /// </summary>
    private static bool IsWorkflowSegment(string? workflow)
    {
        if (workflow is not { Length: > 0 and <= 100 } || workflow is "." or "..")
            return false;
        foreach (var c in workflow)
        {
            if (c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-'))
                return false;
        }

        return true;
    }

    /// <summary>A full commit SHA as GitHub writes one: exactly 40 lowercase hex characters.</summary>
    private static bool IsFullSha(string sha)
    {
        if (sha.Length != 40)
            return false;
        foreach (var c in sha)
        {
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }

        return true;
    }

    /// <summary>GitHub #232: <c>GET releases</c>, the newest 30, drafts left out.</summary>
    public async Task<IReadOnlyList<CodeHostRelease>?> ListReleasesAsync(CodeHostTarget target, CancellationToken ct)
    {
        using var doc = ParseArray(await GetAsync(target, $"{RepoPath(target)}/releases?per_page=30", JsonMediaType, ct), "release list");
        return doc.RootElement.EnumerateArray()
            .Where(r => !(r.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True))
            .Select(r => new CodeHostRelease(Text(r, "tag_name") ?? "", Text(r, "name"), Text(r, "body"), Time(r, "published_at")))
            .Where(r => r.TagName.Length > 0)
            .ToList();
    }

    /// <summary>
    /// <c>GET compare/{from}...{to}</c>: <c>merge_base_commit</c>, <c>ahead_by</c>, <c>behind_by</c> and up to 300 files. The head commit is
    /// the last commit listed; with none ahead (<c>ref...ref</c>, or a head behind the base) the head is the merge base (GitHub #177 follow-up:
    /// not the ref's name, which was stamped as a floating bundle's commit).
    /// </summary>
    public async Task<CodeHostComparison> CompareAsync(CodeHostTarget target, string fromRef, string toRef, CancellationToken ct)
    {
        var body = await GetAsync(target, $"{RepoPath(target)}/compare/{EscapeRef(fromRef)}...{EscapeRef(toRef)}", JsonMediaType, ct);
        using var doc = Parse(body, "comparison");
        var root = doc.RootElement;
        var hasFiles = root.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array;
        var files = hasFiles ? list.EnumerateArray().Select(ParseFile).ToList() : [];
        var mergeBase = CommitSha(root, "merge_base_commit");
        var ahead = Int(root, "ahead_by");
        return new CodeHostComparison(
            CommitSha(root, "base_commit") ?? fromRef,
            root.TryGetProperty("commits", out var commits) && commits.ValueKind == JsonValueKind.Array && commits.GetArrayLength() > 0
                ? Text(commits[commits.GetArrayLength() - 1], "sha") ?? toRef
                : ahead == 0 && mergeBase is not null ? mergeBase : toRef,
            mergeBase ?? "",
            ahead,
            Int(root, "behind_by"),
            files)
        {
            // GitHub gives no total to distinguish exactly 300 files from a truncated list.
            FilesComplete = hasFiles && files.Count < CompareFileLimit,
        };
    }

    /// <summary>
    /// <c>GET compare/{baseRef}...{head}</c>: <c>base_commit</c> is the base tip, <c>merge_base_commit</c>
    /// the merge base and <c>behind_by</c> the base commits the head lacks (D-37 option B).
    /// </summary>
    public async Task<CodeHostBranchState> GetBranchStateAsync(CodeHostTarget target, string baseRef, string headSha, CancellationToken ct)
    {
        var body = await GetAsync(target, $"{RepoPath(target)}/compare/{EscapeRef(baseRef)}...{EscapeRef(headSha)}", JsonMediaType, ct);
        using var doc = Parse(body, "comparison");
        var root = doc.RootElement;
        var tip = CommitSha(root, "base_commit")
            ?? throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub compared {baseRef}...{headSha} with no base commit.");
        return new CodeHostBranchState(tip, CommitSha(root, "merge_base_commit") ?? "", Int(root, "behind_by"), Int(root, "ahead_by"));
    }

    /// <summary><c>GET git/trees/{sha}?recursive=1</c>, filtered to blobs under the directory.</summary>
    public async Task<IReadOnlyList<string>> ListFilesAsync(CodeHostTarget target, string sha, string directory, CancellationToken ct)
    {
        var body = await GetAsync(target, $"{RepoPath(target)}/git/trees/{Uri.EscapeDataString(sha)}?recursive=1", JsonMediaType, ct);
        using var doc = Parse(body, "tree");
        var prefix = directory.Length == 0 ? "" : directory.Trim('/') + "/";
        return doc.RootElement.TryGetProperty("tree", out var tree) && tree.ValueKind == JsonValueKind.Array
            ? tree.EnumerateArray()
                .Where(e => Text(e, "type") == "blob" && Text(e, "path") is { } p && p.StartsWith(prefix, StringComparison.Ordinal))
                .Select(e => Text(e, "path")!)
                .ToList()
            : [];
    }

    /// <summary><c>GET contents/{path}?ref={sha}</c> as raw text; a 404 is null.</summary>
    public async Task<string?> ReadFileAsync(CodeHostTarget target, string sha, string path, CancellationToken ct)
    {
        try
        {
            return await GetAsync(target, $"{RepoPath(target)}/contents/{EscapeRef(path)}?ref={Uri.EscapeDataString(sha)}", RawMediaType, ct);
        }
        catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// CARD-2575 (GitHub #323): <c>GET contents/{path}</c> with no ref, which follows the current default branch (also after a rename), as
    /// raw text. The caller's <paramref name="prior"/> is the only validator: its ETag is sent to this resource alone, and the response cache
    /// is neither read nor written. A 304 returns the prior text with the current ETag; a 404 is a version with no text; anything else,
    /// a 304 without a validator included, throws <see cref="CodeHostException"/>.
    /// </summary>
    public async Task<CodeHostFileVersion?> ReadDefaultBranchFileAsync(CodeHostTarget target, string path, CodeHostFileVersion? prior,
        CancellationToken ct)
    {
        var validator = prior is { Text: { } text, ETag: { Length: > 0 } etag } ? new CodeHostResponseCache.Entry(etag, text) : null;
        try
        {
            var (body, tag) = await GetWithETagAsync(target, $"{RepoPath(target)}/contents/{EscapeRef(path)}", RawMediaType, ct,
                null, false, null, validator, persisted: true);
            return new CodeHostFileVersion(body, tag);
        }
        catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.NotFound && ex.StatusCode == 404)
        {
            return new CodeHostFileVersion(null, null);
        }
    }

    /// <summary>
    /// GitHub #315: <c>GET contents/{path}?ref={sha}</c> as raw bytes (a deck's screenshot), never cached; a 404, or a file over
    /// <paramref name="maxBytes"/>, is null.
    /// </summary>
    public async Task<byte[]?> ReadFileBytesAsync(CodeHostTarget target, string sha, string path, int maxBytes, CancellationToken ct) =>
        (await ReadRawAsync(target, sha, path, maxBytes, null, ct)).Bytes;

    /// <summary>
    /// CARD-2308: <c>GET contents/{path}?ref={sha}</c> as raw text, refused as over the cap before the body is buffered (a declared
    /// length, or a body read past the byte budget for <paramref name="maxChars"/> characters), then decoded and capped at
    /// <paramref name="maxChars"/> characters; a 404 is missing. Conditional through <see cref="CodeHostResponseCache"/> under the same
    /// key as <see cref="ReadFileAsync"/> (Review e01fa2a7 D-1): a 304 answers from the cached text, still capped at
    /// <paramref name="maxChars"/>, and only an in-cap 200 is kept.
    /// </summary>
    public async Task<CodeHostBoundedFile> ReadBoundedFileAsync(CodeHostTarget target, string sha, string path, int maxChars, CancellationToken ct)
    {
        var key = ResponseKey(target, RawMediaType, ContentsPath(target, sha, path));
        var cached = await cache.GetAsync(key, ct);
        var read = await ReadRawAsync(target, sha, path, CodeHostBoundedFile.MaxBytes(maxChars), cached, ct);
        if (read.NotModified)
            return CodeHostBoundedFile.Of(cached!.Body, maxChars);
        if (read.TooLarge)
            return CodeHostBoundedFile.Over;
        if (read.Bytes is null)
            return CodeHostBoundedFile.Missing;
        using var reader = new StreamReader(new MemoryStream(read.Bytes), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var file = CodeHostBoundedFile.Of(await reader.ReadToEndAsync(ct), maxChars);
        if (file.Text is { } text && read.ETag is { } etag)
            await cache.SetAsync(key, etag, text, ct);
        return file;
    }

    /// <summary>The <c>contents</c> path of <paramref name="path"/> at <paramref name="sha"/>, relative to the API root.</summary>
    private static string ContentsPath(CodeHostTarget target, string sha, string path) =>
        $"{RepoPath(target)}/contents/{EscapeRef(path)}?ref={Uri.EscapeDataString(sha)}";

    /// <summary>The <see cref="CodeHostResponseCache"/> key of a GET: the host id, the media type and the absolute URL.</summary>
    private string ResponseKey(CodeHostTarget target, string accept, string apiPath) =>
        $"{target.HostId}|{accept}|{new Uri(ApiRoot(Host(target).BaseUrl), apiPath)}";

    /// <summary>One raw read: the bytes (null for a 404), over the budget, or (with a validator) not modified, and the response ETag.</summary>
    private readonly record struct RawRead(byte[]? Bytes, bool TooLarge, bool NotModified, string? ETag);

    /// <summary>
    /// GitHub #315 and CARD-2308: <c>GET contents/{path}?ref={sha}</c> as raw bytes: null bytes for a 404, and <c>TooLarge</c> for a
    /// declared length over <paramref name="maxBytes"/> (nothing read) or a body that runs past it (read no further than one byte past
    /// it). The cache is not touched here; with <paramref name="cached"/> the GET sends its ETag and a 304 is <c>NotModified</c>.
    /// </summary>
    private async Task<RawRead> ReadRawAsync(CodeHostTarget target, string sha, string path, int maxBytes,
        CodeHostResponseCache.Entry? cached, CancellationToken ct)
    {
        var host = Host(target);
        var apiPath = ContentsPath(target, sha, path);
        var uri = new Uri(ApiRoot(host.BaseUrl), apiPath);
        var issuer = target.Repository?.Issuer;
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(RawMediaType));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Antiphon-Review", "1.0"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", ApiVersion);
        await AuthorizeAsync(request, target, host, ct);
        if (cached is not null)
            request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);

        var seconds = Math.Max(1, host.TimeoutSeconds);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            using var call = Call(request, apiPath);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (issuer is not null && (response.RequestMessage?.RequestUri is not { } responseUri || !issuer.IsBaseOf(responseUri) || responseUri != uri))
                throw new CodeHostException(CodeHostFailureKind.Rejected, "GitHub did not answer from the expected API endpoint.");
            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                call.Complete(response, null);
                return new(null, false, true, null);
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                call.Complete(response, "");
                return new(null, false, false, null);
            }

            if (!response.IsSuccessStatusCode)
                throw Failure(response, await call.ReadBodyAsync(response, budget.Token), "GET", apiPath);
            var etag = response.Headers.ETag?.ToString();
            if (response.Content.Headers.ContentLength > maxBytes)
            {
                call.Complete(response, "");
                return new(null, true, false, etag);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            using var bytes = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, maxBytes - bytes.Length + 1)), budget.Token)) > 0)
            {
                if (bytes.Length + read > maxBytes)
                {
                    call.Complete(response, "");
                    return new(null, true, false, etag);
                }

                bytes.Write(chunk, 0, read);
            }

            call.Complete(response, "");
            return new(bytes.ToArray(), false, false, etag);
        }
        catch (HttpRequestException ex)
        {
            throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub GET {apiPath}: {ex.Message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub GET {apiPath}: no response within {seconds}s.");
        }
    }

    /// <summary>
    /// GitHub #80: the newest code scanning analysis for the commit, as SARIF (<c>code-scanning/analyses?sha=</c>, then the
    /// analysis with <c>application/sarif+json</c>), or null when there is none or code scanning is off or not permitted.
    /// </summary>
    public async Task<string?> GetCodeScanningSarifAsync(CodeHostTarget target, string sha, CancellationToken ct)
    {
        try
        {
            using var list = Parse(await GetAsync(target, $"{RepoPath(target)}/code-scanning/analyses?sha={Uri.EscapeDataString(sha)}&per_page=1",
                JsonMediaType, ct), "code scanning analyses");
            if (list.RootElement.ValueKind != JsonValueKind.Array || list.RootElement.GetArrayLength() == 0
                || !list.RootElement[0].TryGetProperty("id", out var id))
                return null;
            return await GetAsync(target, $"{RepoPath(target)}/code-scanning/analyses/{id.GetRawText()}", "application/sarif+json", ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Rejected)
        {
            return null;
        }
    }

    /// <summary>
    /// GitHub #217: <c>commits/{sha}/check-runs</c> and <c>pulls/{n}/reviews</c> (first page each), for the explainer deck's chips;
    /// null when either is not found or not permitted.
    /// </summary>
    public async Task<CodeHostPullRequestSignals?> GetPullRequestSignalsAsync(CodeHostTarget target, string sha, CancellationToken ct)
    {
        try
        {
            var repo = RepoPath(target);
            using var checks = Parse(await GetAsync(target, $"{repo}/commits/{Uri.EscapeDataString(sha)}/check-runs?per_page={PageSize}",
                JsonMediaType, ct), "check runs");
            using var reviews = ParseArray(await GetAsync(target, $"{repo}/pulls/{RequirePr(target)}/reviews?per_page={PageSize}", JsonMediaType, ct),
                "reviews");
            var runs = checks.RootElement.TryGetProperty("check_runs", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(item => new CodeHostCheckRun(Text(item, "name") ?? "", Text(item, "status") ?? "", Text(item, "conclusion")))
                    .ToList()
                : [];
            var states = reviews.RootElement.EnumerateArray()
                .Select(item => new CodeHostReviewState(
                    item.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? Text(user, "login") ?? "" : "",
                    Text(item, "state") ?? ""))
                .Where(r => r.Login.Length > 0 && r.State.Length > 0).ToList();
            return new CodeHostPullRequestSignals(runs, states);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Rejected)
        {
            return null;
        }
    }

    /// <summary>
    /// GitHub #282: <c>GET commits/{sha}/check-runs</c> (the latest run per name) and <c>GET commits/{sha}/status</c> (the latest status
    /// per context), and the base branch's required checks from its protection and its rulesets. A check run's success, neutral or
    /// skipped conclusion passes; any other conclusion fails; one not completed is pending. A status's pending is pending, success
    /// passes, failure and error fail. A check run wins over a status of the same name. CARD-2534: a check read GitHub refuses or hides
    /// (403/404) throws, never reads as no checks. CARD-2536: check runs are read in pages of 100, up to 1000; more fails the read
    /// (Unavailable), never a partial list read as complete. CARD-2625: statuses are paged the same way, and in both reads a short page
    /// below a numeric <c>total_count</c> fails the read (Unavailable).
    /// </summary>
    public async Task<CodeHostChecks?> GetChecksAsync(CodeHostTarget target, string baseRef, string sha, CancellationToken ct)
    {
        var repo = RepoPath(target);
        var commit = EscapeRef(sha);
        var checks = new Dictionary<string, CodeHostCheck>(StringComparer.Ordinal);
        var listed = 0L;
        for (var page = 1; ; page++)
        {
            if (page > MaxCheckRunPages)
                throw new CodeHostException(CodeHostFailureKind.Unavailable,
                    $"GitHub lists more than {MaxCheckRunPages * PageSize} check runs on {sha}; the checks cannot be read in full.");
            var url = $"{repo}/commits/{commit}/check-runs?per_page={PageSize}" + (page == 1 ? "" : $"&page={page}");
            using var runs = Parse(await GetAsync(target, url, JsonMediaType, ct), "check runs");
            var total = runs.RootElement.TryGetProperty("total_count", out var count) && count.ValueKind == JsonValueKind.Number
                && count.TryGetInt64(out var all) ? all : (long?)null;
            var length = 0;
            if (runs.RootElement.TryGetProperty("check_runs", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                length = list.GetArrayLength();
                foreach (var item in list.EnumerateArray())
                {
                    if (Text(item, "name") is not { Length: > 0 } name)
                        continue;
                    var conclusion = Text(item, "conclusion");
                    var state = Text(item, "status") != "completed" || conclusion is null ? CodeHostCheckState.Pending
                        : conclusion is "success" or "neutral" or "skipped" ? CodeHostCheckState.Passed : CodeHostCheckState.Failed;
                    // GitHub #337: the run's output title is its one-line description.
                    var title = item.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object ? Text(output, "title") : null;
                    checks.TryAdd(name, new CodeHostCheck(name, state, Text(item, "html_url") ?? Text(item, "details_url"),
                        conclusion ?? Text(item, "status"), title));
                }
            }
            listed += length;
            // CARD-2625 (Review 9cb760fa D-1): a short page below total_count is a truncated list (a capped per_page, or a page cut
            // short), never a complete one.
            if (length < PageSize && total is { } expected && listed < expected)
                throw new CodeHostException(CodeHostFailureKind.Unavailable,
                    $"GitHub listed {listed} of {expected} check runs on {sha}; the checks cannot be read in full.");
            if (length < PageSize || listed >= total)
                break;
        }

        await ReadStatusesAsync(target, sha, checks, fresh: false, ct);

        var (required, incomplete) = await RequiredChecksAsync(target, repo, baseRef, ct);
        return new CodeHostChecks(checks.Values.ToList(), required, incomplete);
    }

    public async Task<CodeHostCommitStatus?> CurrentStatusAsync(CodeHostTarget target, string sha, string context, CancellationToken ct)
    {
        var checks = new Dictionary<string, CodeHostCheck>(StringComparer.Ordinal);
        await ReadStatusesAsync(target, sha, checks, fresh: true, ct);
        return checks.TryGetValue(context, out var check) && Enum.TryParse<CodeHostStatusState>(check.Result, true, out var state)
            ? new(context, state, check.Description ?? "", check.Url) : null;
    }

    private async Task ReadStatusesAsync(CodeHostTarget target, string sha, Dictionary<string, CodeHostCheck> checks,
        bool fresh, CancellationToken ct)
    {
        var repo = RepoPath(target);
        var commit = EscapeRef(sha);
        var listed = 0L;
        for (var page = 1; ; page++)
        {
            if (page > MaxCheckRunPages)
                throw new CodeHostException(CodeHostFailureKind.Unavailable,
                    $"GitHub lists more than {MaxCheckRunPages * PageSize} statuses on {sha}; the checks cannot be read in full.");
            var url = $"{repo}/commits/{commit}/status?per_page={PageSize}" + (page == 1 ? "" : $"&page={page}");
            var response = await GetWithETagAsync(target, url, JsonMediaType, ct, null, false, null, null, persisted: fresh);
            using var combined = Parse(response.Body, "statuses");
            var total = combined.RootElement.TryGetProperty("total_count", out var count) && count.ValueKind == JsonValueKind.Number
                && count.TryGetInt64(out var all) ? all : (long?)null;
            var length = 0;
            if (combined.RootElement.TryGetProperty("statuses", out var statuses) && statuses.ValueKind == JsonValueKind.Array)
            {
                length = statuses.GetArrayLength();
                foreach (var item in statuses.EnumerateArray())
                {
                    if (Text(item, "context") is not { Length: > 0 } context)
                        continue;
                    var word = Text(item, "state");
                    var state = word switch
                    {
                        "success" => CodeHostCheckState.Passed,
                        "failure" or "error" => CodeHostCheckState.Failed,
                        _ => CodeHostCheckState.Pending,
                    };
                    checks.TryAdd(context, new CodeHostCheck(context, state, Text(item, "target_url"), word, Text(item, "description")));
                }
            }
            listed += length;
            // CARD-2625 (Review 9cb760fa D-1): a short page below total_count is a truncated list (a capped per_page, or a page cut
            // short), never a complete one.
            if (length < PageSize && total is { } expected && listed < expected)
                throw new CodeHostException(CodeHostFailureKind.Unavailable,
                    $"GitHub listed {listed} of {expected} statuses on {sha}; the checks cannot be read in full.");
            if (length < PageSize || listed >= total)
                break;
        }
    }

    /// <summary>
    /// GitHub #282: the check names <paramref name="baseRef"/> requires: its protection's required status checks and every
    /// <c>required_status_checks</c> rule of the rulesets that apply to it. Null when neither could be read. CARD-2534: a protection 404
    /// is none only when GitHub says so (<see cref="ProvesNoRequiredChecks"/>). On a permission 403 or any other 404, try the
    /// branch's read-only protection summary (CARD-2557, <see cref="BranchRequiredChecksAsync"/>): it names the protection's required
    /// checks, or (GitHub #306) shows there are none. A ruleset 403 independently leaves the list incomplete.
    /// </summary>
    private async Task<(IReadOnlyList<string>? Names, string? Incomplete)> RequiredChecksAsync(CodeHostTarget target, string repo, string baseRef,
        CancellationToken ct)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var readable = false;
        string? incomplete = null;
        var branch = EscapeRef(baseRef);
        // GitHub #324 (#306): a protection the token cannot read (403, or a 404 that may hide one) is remembered for the repository, and
        // "not protected" for the branch, for Review:CodeHostCalls:ProtectionUnreadableHours: no call is made until the time runs out.
        var now = _time.GetUtcNow();
        var memoHours = TimeSpan.FromHours(Math.Max(0, Calls.ProtectionUnreadableHours));
        var repoMemo = $"protection|{target.HostId}|{repo}";
        var branchMemo = $"{repoMemo}|{branch}";
        var unreadable = await cache.RecallAsync(repoMemo, now, ct);
        if (unreadable is null && await cache.RecallAsync(branchMemo, now, ct) == ProtectionNone)
            readable = true;
        else if (unreadable is not null)
        {
            if (await BranchRequiredChecksAsync(target, $"{repo}/branches/{branch}", ct) is { } recovered)
            {
                names.UnionWith(recovered);
                readable = true;
            }
            else
                incomplete = $"the branch protection of {baseRef} could not be read: HTTP {unreadable}";
        }
        else
        {
            try
            {
                using var protection = Parse(await GetAsync(target, $"{repo}/branches/{branch}/protection/required_status_checks", JsonMediaType, ct),
                    "required status checks");
                readable = true;
                if (protection.RootElement.TryGetProperty("contexts", out var contexts) && contexts.ValueKind == JsonValueKind.Array)
                    names.UnionWith(contexts.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!));
                if (protection.RootElement.TryGetProperty("checks", out var required) && required.ValueKind == JsonValueKind.Array)
                    names.UnionWith(required.EnumerateArray().Select(c => Text(c, "context")).OfType<string>());
            }
            catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.NotFound && ProvesNoRequiredChecks(ex))
            {
                readable = true;
                await cache.RememberAsync(branchMemo, ProtectionNone, memoHours, now, ct);
            }
            catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Rejected)
            {
                // No permission to read the protection, or a 404 that may hide one: the branch summary may still say (CARD-2557, GitHub
                // #306); else the rulesets may, but not all.
                if (ex.StatusCode is 403 or 404)
                    await cache.RememberAsync(repoMemo, ex.StatusCode.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        memoHours, now, ct);
                if (ex.StatusCode is 403 or 404
                    && await BranchRequiredChecksAsync(target, $"{repo}/branches/{branch}", ct) is { } recovered)
                {
                    names.UnionWith(recovered);
                    readable = true;
                }
                else
                    incomplete = $"the branch protection of {baseRef} could not be read: HTTP {ex.StatusCode}";
            }
        }

        try
        {
            using var rules = ParseArray(await GetAsync(target, $"{repo}/rules/branches/{branch}?per_page={PageSize}", JsonMediaType, ct), "branch rules");
            readable = true;
            foreach (var rule in rules.RootElement.EnumerateArray())
            {
                if (Text(rule, "type") != "required_status_checks" || !rule.TryGetProperty("parameters", out var parameters)
                    || !parameters.TryGetProperty("required_status_checks", out var required) || required.ValueKind != JsonValueKind.Array)
                    continue;
                names.UnionWith(required.EnumerateArray().Select(c => Text(c, "context")).OfType<string>());
            }
        }
        catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.NotFound)
        {
            // An older GitHub Enterprise without rulesets.
        }
        catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.Rejected)
        {
            incomplete ??= $"the rulesets of {baseRef} could not be read: HTTP {ex.StatusCode}";
        }

        return (readable ? names.Where(n => n.Length > 0).ToList() : null, incomplete);
    }

    /// <summary>
    /// CARD-2557: the branch's read-only protection summary, read after a protection 403 or ambiguous 404. Both name formats
    /// (<c>contexts</c>, <c>checks[].context</c>) are validated before any name is published, so a malformed sibling cannot make a
    /// partial list look complete. GitHub #306: the summary also shows that no protection requires a check: <c>protected: false</c>, or
    /// a protected branch whose classic required status checks are off (<c>enforcement_level: off</c>) or name none; the list is then
    /// empty and complete (the rulesets are still read). Null (unknown) when the branch cannot be read, is malformed, or does not say.
    /// </summary>
    private async Task<IReadOnlyList<string>?> BranchRequiredChecksAsync(CodeHostTarget target, string path, CancellationToken ct)
    {
        try
        {
            using var branch = Parse(await GetAsync(target, path, JsonMediaType, ct), "branch");
            var root = branch.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("protected", out var isProtected))
                return null;
            if (isProtected.ValueKind == JsonValueKind.False)
                return [];
            if (isProtected.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("protection", out var protection) || protection.ValueKind != JsonValueKind.Object
                || !protection.TryGetProperty("required_status_checks", out var required) || required.ValueKind != JsonValueKind.Object)
                return null;
            if (required.TryGetProperty("enforcement_level", out var level) && level.ValueKind == JsonValueKind.String && level.GetString() == "off")
                return [];

            var names = new List<string>();
            var listed = false;
            if (!ReadNames("contexts", c => c.ValueKind == JsonValueKind.String ? c.GetString() : null)
                || !ReadNames("checks", c => c.ValueKind == JsonValueKind.Object ? Text(c, "context") : null))
                return null;
            // Neither list given says nothing; given and empty, no classic protection requires a check (GitHub #306).
            return listed ? names : null;

            bool ReadNames(string property, Func<JsonElement, string?> readName)
            {
                if (!required.TryGetProperty(property, out var entries))
                    return true;
                if (entries.ValueKind != JsonValueKind.Array)
                    return false;
                listed = true;
                foreach (var entry in entries.EnumerateArray())
                {
                    var name = readName(entry);
                    if (string.IsNullOrWhiteSpace(name))
                        return false;
                    names.Add(name);
                }
                return true;
            }
        }
        catch (CodeHostException)
        {
            // Keep the original protection error and continue reading independent ruleset requirements.
            return null;
        }
    }

    /// <summary>
    /// CARD-2534: the protection 404s that mean no protection requires a check: an unprotected branch, or one whose protection has no
    /// required status checks. Any other 404 may hide a missing permission.
    /// </summary>
    /// <summary>GitHub #324: the remembered answer for a branch that GitHub says is not protected.</summary>
    private const string ProtectionNone = "none";

    private static bool ProvesNoRequiredChecks(CodeHostException ex) =>
        ex.Message.EndsWith("HTTP 404: Branch not protected", StringComparison.Ordinal)
        || ex.Message.EndsWith("HTTP 404: Required status checks not enabled", StringComparison.Ordinal);

    /// <summary>
    /// <c>POST pulls/{n}/reviews</c> with event <c>COMMENT</c>, then <c>GET pulls/{n}/reviews/{id}/comments</c>
    /// for the comment ids (the create response does not carry them), matched by path and line in order.
    /// </summary>
    public async Task<CodeHostPostedReview> PostReviewAsync(CodeHostTarget target, CodeHostReview review, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        var number = RequirePr(target);
        var payload = new
        {
            commit_id = review.CommitSha,
            body = review.Body,
            @event = "COMMENT",
            comments = review.Comments.Select(c => new { path = c.Path, line = c.Line, side = "RIGHT", body = c.Body }).ToArray(),
        };
        var created = await SendAsync(target, HttpMethod.Post, $"{RepoPath(target)}/pulls/{number}/reviews", payload, ct);
        using var doc = Parse(created, "review");
        var reviewId = doc.RootElement.TryGetProperty("id", out var id) ? id.ToString() : "";
        var url = Text(doc.RootElement, "html_url");
        if (review.Comments.Count == 0 || reviewId.Length == 0)
            return new CodeHostPostedReview(reviewId, url, []);

        string listed;
        try
        {
            listed = await GetAsync(target, $"{RepoPath(target)}/pulls/{number}/reviews/{reviewId}/comments?per_page={PageSize}", JsonMediaType, ct);
        }
        catch (CodeHostException ex)
        {
            // The review was accepted. A failure reading its comment IDs cannot be audited as a refused write.
            throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub accepted the review but its comments could not be read.", ex.StatusCode);
        }
        using var comments = Parse(listed, "review comments");
        var remaining = comments.RootElement.ValueKind == JsonValueKind.Array ? comments.RootElement.EnumerateArray().ToList() : [];
        var posted = new List<CodeHostPostedComment>();
        foreach (var wanted in review.Comments)
        {
            var match = remaining.FirstOrDefault(c => Text(c, "path") == wanted.Path
                && (Int(c, "line") == wanted.Line || Int(c, "original_line") == wanted.Line));
            // GitHub's per-review listing sends position but line null, and stores the body with CRLF:
            // match the body that was posted instead.
            if (match.ValueKind != JsonValueKind.Object)
                match = remaining.FirstOrDefault(c => Text(c, "path") == wanted.Path && SameBody(Text(c, "body"), wanted.Body));
            if (match.ValueKind != JsonValueKind.Object)
                continue;
            remaining.Remove(match);
            posted.Add(new CodeHostPostedComment(wanted.Path, wanted.Line, match.GetProperty("id").ToString(), null, Text(match, "html_url")));
        }

        if (posted.Count == 0)
            return new CodeHostPostedReview(reviewId, url, posted);

        // The thread ids, so a later resolution is one mutation. A failure here leaves them null: the
        // review is posted, and resolving looks the thread up by its comment instead.
        try
        {
            var threads = await ThreadIdsByCommentAsync(target, ct);
            posted = posted.Select(c => threads.TryGetValue(c.CommentId, out var thread) ? c with { ThreadId = thread } : c).ToList();
        }
        catch (CodeHostException)
        {
        }

        return new CodeHostPostedReview(reviewId, url, posted);
    }

    private static bool SameBody(string? posted, string wanted) =>
        posted is not null && string.Equals(posted.ReplaceLineEndings("\n").Trim(), wanted.ReplaceLineEndings("\n").Trim(), StringComparison.Ordinal);

    /// <summary>
    /// GraphQL <c>resolveReviewThread</c>. <paramref name="threadId"/> is the thread's node id, or the
    /// database id of the REST comment that started it (all digits), which is mapped to the thread through
    /// <c>repository.pullRequest.reviewThreads</c> first. An already-resolved thread is left alone.
    /// </summary>
    public async Task ResolveThreadAsync(CodeHostTarget target, string threadId, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        var id = threadId.Trim();
        if (id.Length == 0)
            throw new CodeHostException(CodeHostFailureKind.InvalidRequest, "No thread id to resolve.");
        if (id.All(char.IsAsciiDigit))
        {
            var threads = await ThreadIdsByCommentAsync(target, ct);
            id = threads.TryGetValue(id, out var found)
                ? found
                : throw new CodeHostException(CodeHostFailureKind.NotFound, $"No review thread on {target.Repo}#{target.PrNumber} starts with comment {threadId}.");
        }

        JsonDocument doc;
        try
        {
            doc = await GraphQlAsync(target, ResolveThreadMutation, new Dictionary<string, object?> { ["threadId"] = id }, ct);
        }
        catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.Rejected)
        {
            // GitHub #356/#363: "does not have the correct permissions to execute ResolveReviewThread": an account with read access.
            // Best effort: a permission lookup that fails never replaces the refusal itself.
            try
            {
                await RememberStatusRefusalAsync(target, ct);
            }
            catch (Exception memo) when (memo is not OperationCanceledException)
            {
                logger?.LogDebug("Could not read the reviewer account's permission after a refused resolve ({Kind}).", memo.GetType().Name);
            }
            throw;
        }

        using var _ = doc;
        var resolved = doc.RootElement.GetProperty("data").TryGetProperty("resolveReviewThread", out var payload)
            && payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("thread", out var thread) && thread.ValueKind == JsonValueKind.Object
            && thread.TryGetProperty("isResolved", out var flag) && flag.ValueKind == JsonValueKind.True;
        if (!resolved)
            throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub did not report thread {id} as resolved.");
    }

    // GraphQL combines the count and node selections on the same comments connection.
    private const string ThreadDetail = """
        nodes {
          comments(first: 50) { totalCount }
          id isResolved isOutdated path line originalLine resolvedBy { login }
          comments(first: 50) { nodes { databaseId body createdAt url authorAssociation author { login } } }
          opening: comments(first: 1) { nodes { reactions { totalCount } } }
        }
        """;

    /// <summary>GitHub #64: every review thread with its state and comments, by owner/name.</summary>
    public const string ReviewThreadDetailsQuery = """
        query($owner: String!, $name: String!, $number: Int!, $after: String) {
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              reviewThreads(first: 100, after: $after) {
                pageInfo { hasNextPage endCursor }
        """ + ThreadDetail + """
              }
            }
          }
        }
        """;

    private const string ReviewThreadDetailsByPullRequestQuery = """
        query($id: ID!, $after: String) {
          node(id: $id) {
            ... on PullRequest {
              reviewThreads(first: 100, after: $after) {
                pageInfo { hasNextPage endCursor }
        """ + ThreadDetail + """
              }
            }
          }
        }
        """;

    /// <summary>GitHub #64: every review thread on the PR (paged GraphQL <c>reviewThreads</c>): state, place and comments.</summary>
    /// <summary>
    /// CARD-2219: the configured <see cref="ReviewCodeHost.PostingLogin"/>, else the app's <c>&lt;slug&gt;[bot]</c> (<c>GET /app</c>),
    /// else the token owner (<c>GET /user</c>); looked up once per host.
    /// </summary>
    public async Task<string?> GetPostingLoginAsync(CodeHostTarget target, CancellationToken ct)
    {
        var host = Host(target);
        if (!string.IsNullOrWhiteSpace(host.PostingLogin))
            return host.PostingLogin.Trim();
        if (_postingLogins.TryGetValue(target.HostId, out var known))
            return known;
        string? login;
        if (host.App is { IsConfigured: true })
        {
            login = await _appTokens.GetAppSlugAsync(http, target.HostId, host, ApiRoot(host), ct) + "[bot]";
        }
        else
        {
            using var user = Parse(await GetAsync(target, "user", JsonMediaType, ct), "user");
            login = Text(user.RootElement, "login");
        }

        if (string.IsNullOrWhiteSpace(login))
            throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub did not name the posting identity.");
        return _postingLogins[target.HostId] = login;
    }

    public async Task<IReadOnlyList<CodeHostReviewThread>> ListReviewThreadsAsync(CodeHostTarget target, CancellationToken ct)
    {
        var number = RequirePr(target);
        string? pullNode = null;
        string[]? namedRepository = null;
        if (target.Repository is not null)
        {
            using var pull = Parse(await GetAsync(target, $"{RepoPath(target)}/pulls/{number}", JsonMediaType, ct), "pull request");
            pullNode = Text(pull.RootElement, "node_id")
                ?? throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub did not identify the pull request node.");
        }
        else
        {
            namedRepository = RepoPath(target).Split('/');
        }

        var list = new List<CodeHostReviewThread>();
        string? after = null;
        for (var page = 0; page < MaxThreadPages; page++)
        {
            var variables = new Dictionary<string, object?> { ["after"] = after };
            if (namedRepository is not null)
            {
                variables["owner"] = Uri.UnescapeDataString(namedRepository[1]);
                variables["name"] = Uri.UnescapeDataString(namedRepository[2]);
                variables["number"] = number;
            }
            else
            {
                variables["id"] = pullNode;
            }

            using var doc = await GraphQlAsync(target, namedRepository is null ? ReviewThreadDetailsByPullRequestQuery : ReviewThreadDetailsQuery, variables, ct);
            var data = doc.RootElement.GetProperty("data");
            var pr = default(JsonElement);
            if (namedRepository is null)
                data.TryGetProperty("node", out pr);
            else if (data.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object)
                repo.TryGetProperty("pullRequest", out pr);
            if (pr.ValueKind != JsonValueKind.Object)
                throw new CodeHostException(CodeHostFailureKind.NotFound, $"GitHub GraphQL found no pull request {target.Repo}#{number}.");
            var threads = pr.GetProperty("reviewThreads");
            foreach (var node in threads.GetProperty("nodes").EnumerateArray())
            {
                if (Text(node, "id") is not { } nodeId)
                    continue;
                var comments = new List<CodeHostThreadComment>();
                if (node.TryGetProperty("comments", out var c) && c.TryGetProperty("nodes", out var cn) && cn.ValueKind == JsonValueKind.Array)
                {
                    foreach (var comment in cn.EnumerateArray())
                    {
                        if (!comment.TryGetProperty("databaseId", out var id) || id.ValueKind != JsonValueKind.Number)
                            continue;
                        var author = comment.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object ? Text(a, "login") ?? "ghost" : "ghost";
                        var created = comment.TryGetProperty("createdAt", out var at) && at.ValueKind == JsonValueKind.String ? at.GetDateTime().ToUniversalTime() : DateTime.MinValue;
                        comments.Add(new CodeHostThreadComment(id.GetRawText(), author, Text(comment, "body") ?? "", created, Text(comment, "url"),
                            Text(comment, "authorAssociation")));
                    }
                }

                // GitHub #335: the opening comment's reaction count (only the opening one is read: a count per comment would cost a
                // connection per comment), so a sync reads who reacted only when it changed.
                if (comments.Count > 0 && node.TryGetProperty("opening", out var opening) && opening.TryGetProperty("nodes", out var openingNodes)
                    && openingNodes.ValueKind == JsonValueKind.Array && openingNodes.GetArrayLength() > 0
                    && openingNodes[0].TryGetProperty("reactions", out var reactions) && reactions.ValueKind == JsonValueKind.Object
                    && reactions.TryGetProperty("totalCount", out var total) && total.ValueKind == JsonValueKind.Number)
                    comments[0] = comments[0] with { Reactions = total.GetInt32() };

                int? Line(string name) => node.TryGetProperty(name, out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : null;
                var isResolved = node.TryGetProperty("isResolved", out var r) && r.ValueKind == JsonValueKind.True;
                list.Add(new CodeHostReviewThread(nodeId, isResolved,
                    node.TryGetProperty("isOutdated", out var o) && o.ValueKind == JsonValueKind.True,
                    Text(node, "path"), Line("line") ?? Line("originalLine"), comments)
                {
                    // GitHub #336: who resolved it, for the event that says how the finding was settled.
                    ResolvedBy = isResolved && node.TryGetProperty("resolvedBy", out var by) && by.ValueKind == JsonValueKind.Object ? Text(by, "login") : null,
                    CommentsIncomplete = c.ValueKind != JsonValueKind.Object || !c.TryGetProperty("totalCount", out var commentTotal)
                        || commentTotal.GetInt32() != comments.Count,
                });
            }

            var info = threads.GetProperty("pageInfo");
            if (!info.TryGetProperty("hasNextPage", out var more) || more.ValueKind != JsonValueKind.True)
                break;
            after = Text(info, "endCursor");
        }

        return list;
    }

    /// <summary>The PR's review threads by the database id of their first comment (paged GraphQL <c>reviewThreads</c>).</summary>
    public async Task<IReadOnlyDictionary<string, string>> ThreadIdsByCommentAsync(CodeHostTarget target, CancellationToken ct)
    {
        var number = RequirePr(target);
        string? pullNode = null;
        string[]? namedRepository = null;
        if (target.Repository is not null)
        {
            using var pull = Parse(await GetAsync(target, $"{RepoPath(target)}/pulls/{number}", JsonMediaType, ct), "pull request");
            pullNode = Text(pull.RootElement, "node_id")
                ?? throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub did not identify the pull request node.");
        }
        else
        {
            namedRepository = RepoPath(target).Split('/');
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string? after = null;
        for (var page = 0; page < MaxThreadPages; page++)
        {
            var variables = new Dictionary<string, object?> { ["after"] = after };
            if (namedRepository is not null)
            {
                variables["owner"] = Uri.UnescapeDataString(namedRepository[1]);
                variables["name"] = Uri.UnescapeDataString(namedRepository[2]);
                variables["number"] = number;
            }
            else
            {
                variables["id"] = pullNode;
            }

            using var doc = await GraphQlAsync(target, namedRepository is null ? ReviewThreadsByPullRequestQuery : ReviewThreadsQuery, variables, ct);
            var data = doc.RootElement.GetProperty("data");
            var pr = default(JsonElement);
            if (namedRepository is null)
                data.TryGetProperty("node", out pr);
            else if (data.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object)
                repo.TryGetProperty("pullRequest", out pr);
            if (pr.ValueKind != JsonValueKind.Object)
                throw new CodeHostException(CodeHostFailureKind.NotFound, $"GitHub GraphQL found no pull request {target.Repo}#{number}.");
            var threads = pr.GetProperty("reviewThreads");
            foreach (var node in threads.GetProperty("nodes").EnumerateArray())
            {
                if (Text(node, "id") is not { } nodeId || !node.TryGetProperty("comments", out var first)
                    || !first.TryGetProperty("nodes", out var firstNodes) || firstNodes.ValueKind != JsonValueKind.Array || firstNodes.GetArrayLength() == 0)
                    continue;
                if (firstNodes[0].TryGetProperty("databaseId", out var databaseId) && databaseId.ValueKind == JsonValueKind.Number)
                    map[databaseId.GetRawText()] = nodeId;
            }

            var info = threads.GetProperty("pageInfo");
            if (!info.TryGetProperty("hasNextPage", out var more) || more.ValueKind != JsonValueKind.True)
                break;
            after = Text(info, "endCursor");
        }

        return map;
    }

    /// <summary>
    /// <c>{api root}/api/graphql</c> for GitHub Enterprise Server (<c>…/api/v3</c>), <c>{root}/graphql</c>
    /// otherwise (<c>https://api.github.com/graphql</c>), or the host's <c>GraphQlUrl</c>.
    /// </summary>
    public static Uri GraphQlEndpoint(ReviewCodeHost host)
    {
        if (!string.IsNullOrWhiteSpace(host.GraphQlUrl))
            return new Uri(host.GraphQlUrl.Trim(), UriKind.Absolute);
        var root = (string.IsNullOrWhiteSpace(host.BaseUrl) ? DefaultApiRoot : host.BaseUrl.Trim()).TrimEnd('/');
        return new Uri(root.EndsWith("/api/v3", StringComparison.OrdinalIgnoreCase) ? root[..^"v3".Length] + "graphql" : root + "/graphql", UriKind.Absolute);
    }

    /// <summary>
    /// One GraphQL POST. A non-2xx is mapped like REST; a 200 with <c>errors</c> is mapped by the first
    /// error's type (NOT_FOUND, FORBIDDEN, RATE_LIMITED; anything else is an invalid request).
    /// </summary>
    private async Task<JsonDocument> GraphQlAsync(CodeHostTarget target, string query, IReadOnlyDictionary<string, object?> variables, CancellationToken ct)
    {
        var host = Host(target);
        var endpoint = GraphQlEndpoint(host);
        if (target.Repository is { } repository
            && endpoint.GetLeftPart(UriPartial.Authority) != repository.Issuer.GetLeftPart(UriPartial.Authority))
            throw new CodeHostException(CodeHostFailureKind.Rejected, "GitHub GraphQL is outside the repository issuer.");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Antiphon-Review", "1.0"));
        await AuthorizeAsync(request, target, host, ct);
        request.Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), System.Text.Encoding.UTF8, "application/json");
        // GitHub #324: a mutation is a write: the scope's reads are forgotten.
        var mutation = query.AsSpan().TrimStart().StartsWith("mutation", StringComparison.Ordinal);
        if (mutation)
            CodeHostCallContext.Current.Reads?.Forget();

        var seconds = Math.Max(1, host.TimeoutSeconds);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        string body;
        try
        {
            using var call = Call(request, "graphql");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (target.Repository is not null && response.RequestMessage?.RequestUri != endpoint)
                throw new CodeHostException(CodeHostFailureKind.Rejected, "GitHub GraphQL redirected away from the repository issuer.");
            body = await call.ReadBodyAsync(response, budget.Token);
            if (!response.IsSuccessStatusCode)
                throw Failure(response, body, "POST", "graphql");
        }
        catch (HttpRequestException ex)
        {
            throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub POST graphql: {ex.Message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub POST graphql: no response within {seconds}s.");
        }
        finally
        {
            if (mutation)
                CodeHostCallContext.Current.Reads?.Forget();
        }

        var doc = Parse(body, "GraphQL response");
        if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            var first = errors[0];
            var type = Text(first, "type");
            var message = Text(first, "message") ?? "GraphQL error";
            doc.Dispose();
            throw new CodeHostException(type switch
            {
                "NOT_FOUND" => CodeHostFailureKind.NotFound,
                "FORBIDDEN" or "INSUFFICIENT_SCOPES" => CodeHostFailureKind.Rejected,
                "RATE_LIMITED" => CodeHostFailureKind.RateLimited,
                _ => CodeHostFailureKind.InvalidRequest,
            }, $"GitHub GraphQL: {message}");
        }

        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            doc.Dispose();
            throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub GraphQL answered with no data.");
        }

        return doc;
    }

    /// <summary><c>POST pulls/{n}/comments/{id}/replies</c>.</summary>
    public async Task<CodeHostThreadReply> ReplyToThreadAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        var created = await SendAsync(target, HttpMethod.Post,
            $"{RepoPath(target)}/pulls/{RequirePr(target)}/comments/{Uri.EscapeDataString(commentId)}/replies", new { body }, ct);
        using var doc = Parse(created, "reply");
        return new CodeHostThreadReply(doc.RootElement.TryGetProperty("id", out var id) ? id.ToString() : "", Text(doc.RootElement, "html_url"));
    }

    /// <summary><c>POST statuses/{sha}</c>; the description is cut to GitHub's 140 characters.</summary>
    public async Task SetCommitStatusAsync(CodeHostTarget target, string sha, CodeHostCommitStatus status, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        var description = CodeHostCommitStatus.RenderDescription(status.Description);
        try
        {
            await SendAsync(target, HttpMethod.Post, $"{RepoPath(target)}/statuses/{Uri.EscapeDataString(sha)}", new
            {
                state = status.State.ToString().ToLowerInvariant(),
                target_url = status.TargetUrl,
                description,
                context = status.Context,
            }, ct);
        }
        catch (CodeHostException ex) when (ex.StatusCode is 403 or 404)
        {
            await RememberStatusRefusalAsync(target, ct);
            throw;
        }
    }

    private static string StatusRefusalMemo(CodeHostTarget target) => $"statuses|{target.HostId}|{target.Repo}";

    /// <summary>
    /// GitHub #356: GitHub answers a status write from an account with read access with 404 (or 403). After such a refusal the reviewer
    /// account's permission is read once; below write, it is remembered for Review:CodeHostCalls:StatusRefusedHours, and
    /// <see cref="StatusWritesRefusedAsync"/> says so until then. An unknown login or permission (a GitHub App's bot is not a
    /// collaborator) remembers nothing: each write is tried as before.
    /// </summary>
    private async Task RememberStatusRefusalAsync(CodeHostTarget target, CancellationToken ct)
    {
        var hours = Calls.StatusRefusedHours;
        if (hours <= 0)
            return;
        try
        {
            if (await GetPostingLoginAsync(target, ct) is not { Length: > 0 } login
                || await GetLoginPermissionAsync(target, login, ct) is not { Length: > 0 } permission
                || ReviewAuthSettings.Rank(permission) >= ReviewAuthSettings.Rank("write"))
                return;
            await cache.RememberAsync(StatusRefusalMemo(target), $"{login}|{permission}", TimeSpan.FromHours(hours), _time.GetUtcNow(), ct);
        }
        catch (CodeHostException)
        {
            // The permission could not be read: nothing is remembered.
        }
    }

    public async Task<string?> StatusWritesRefusedAsync(CodeHostTarget target, CancellationToken ct)
    {
        if (Calls.StatusRefusedHours <= 0 || await cache.RecallAsync(StatusRefusalMemo(target), _time.GetUtcNow(), ct) is not { } memo)
            return null;
        var parts = memo.Split('|', 2);
        var who = parts.Length == 2 ? $"{parts[0]} has {parts[1]} access" : "the reviewer account cannot write";
        return $"the reviewer account {who} to {target.Repo}, so no antiphon/review or antiphon/approval status is posted there "
            + "(a required status check on them cannot pass, and its approval may not count toward required reviews); grant it write "
            + $"access to post them. Checked again within {Calls.StatusRefusedHours} h (Review:CodeHostCalls:StatusRefusedHours).";
    }

    public async Task<string?> ThreadResolvesRefusedAsync(CodeHostTarget target, CancellationToken ct)
    {
        if (Calls.StatusRefusedHours <= 0 || await cache.RecallAsync(StatusRefusalMemo(target), _time.GetUtcNow(), ct) is not { } memo)
            return null;
        var parts = memo.Split('|', 2);
        var who = parts.Length == 2 ? $"{parts[0]} has {parts[1]} access" : "the reviewer account cannot write";
        return $"Not resolved: the reviewer account {who} to {target.Repo}, which can reply in a thread but not resolve it; grant it "
            + "write access for threads to be resolved when fixed.";
    }

    /// <summary><c>POST pulls/{n}/reviews</c> with event <c>APPROVE</c> at the head.</summary>
    public async Task ApproveAsync(CodeHostTarget target, string headSha, string body, CancellationToken ct) =>
        await SendAsync(RequireCapturedRepository(target), HttpMethod.Post, $"{RepoPath(target)}/pulls/{RequirePr(target)}/reviews",
            new { commit_id = headSha, body, @event = "APPROVE" }, ct);

    /// <summary>
    /// GitHub #337: <c>PUT pulls/{n}/reviews/{id}/dismissals</c> for the posting identity's approval at <paramref name="headSha"/>
    /// (<see cref="FindApprovalAsync"/>); false when there is none.
    /// </summary>
    public async Task<bool> DismissApprovalAsync(CodeHostTarget target, string headSha, string message, CancellationToken ct)
    {
        if (await FindApprovalAsync(target, headSha, ct) is not { ReviewId: { Length: > 0 } reviewId })
            return false;
        await SendAsync(RequireCapturedRepository(target), HttpMethod.Put,
            $"{RepoPath(target)}/pulls/{RequirePr(target)}/reviews/{Uri.EscapeDataString(reviewId)}/dismissals", new { message, @event = "DISMISS" }, ct);
        return true;
    }

    /// <summary>
    /// GitHub #209: the posting identity's <c>APPROVED</c> review at <paramref name="headSha"/> (<c>GET pulls/{n}/reviews</c>, paged).
    /// Only a short page establishes that there is no match.
    /// </summary>
    public async Task<CodeHostExistingApproval?> FindApprovalAsync(CodeHostTarget target, string headSha, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        var login = await GetPostingLoginAsync(target, ct);
        var path = $"{RepoPath(target)}/pulls/{RequirePr(target)}/reviews";
        for (var page = 1; page <= MaxListingPages; page++)
        {
            using var entries = ParseArray(await GetAsync(target, $"{path}?per_page={PageSize}&page={page}", JsonMediaType, ct), "reviews");
            foreach (var entry in entries.RootElement.EnumerateArray())
            {
                var by = entry.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? Text(user, "login") : null;
                if (string.Equals(Text(entry, "state"), "APPROVED", StringComparison.OrdinalIgnoreCase) && Same(Text(entry, "commit_id"), headSha)
                    && string.Equals(by, login, StringComparison.OrdinalIgnoreCase))
                    return new(entry.TryGetProperty("id", out var id) ? id.ToString() : null, by, Text(entry, "html_url"));
            }
            if (entries.RootElement.GetArrayLength() < PageSize)
                return null;
        }
        throw new CodeHostException(CodeHostFailureKind.TooLarge, "Incomplete review history cannot establish whether the bot already approved this head.");
    }

    /// <summary>
    /// GitHub #343: the PR's <c>reviewDecision</c> (GraphQL: null when nothing requires a review, <c>APPROVED</c> when the reviews satisfy
    /// it), and the approving review count from the base branch's rulesets (<c>pull_request</c> rules, readable with read access) and its
    /// branch protection (readable only with admin access: a refusal, or none, leaves the rulesets' count).
    /// </summary>
    public async Task<CodeHostReviewRequirement?> GetReviewRequirementAsync(CodeHostTarget target, string baseRef, CancellationToken ct)
    {
        var number = RequirePr(target);
        using var pull = Parse(await GetAsync(target, $"{RepoPath(target)}/pulls/{number}", JsonMediaType, ct), "pull request");
        var node = Text(pull.RootElement, "node_id")
            ?? throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub did not identify the pull request node.");
        using var doc = await GraphQlAsync(target, ReviewDecisionQuery, new Dictionary<string, object?> { ["id"] = node }, ct);
        var decision = doc.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("node", out var pr)
            && pr.ValueKind == JsonValueKind.Object
            ? Text(pr, "reviewDecision")
            : null;

        var count = 0;
        var owners = false;
        try
        {
            using var rules = ParseArray(await GetAsync(target, $"{RepoPath(target)}/rules/branches/{EscapeRef(baseRef)}", JsonMediaType, ct),
                "branch rules");
            foreach (var rule in rules.RootElement.EnumerateArray())
            {
                if (Text(rule, "type") != "pull_request" || !rule.TryGetProperty("parameters", out var parameters)
                    || parameters.ValueKind != JsonValueKind.Object)
                    continue;
                count = Math.Max(count, Int(parameters, "required_approving_review_count"));
                owners |= parameters.TryGetProperty("require_code_owner_review", out var codeOwners) && codeOwners.ValueKind == JsonValueKind.True;
            }
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Rejected)
        {
        }

        try
        {
            using var protection = Parse(await GetAsync(target,
                $"{RepoPath(target)}/branches/{EscapeRef(baseRef)}/protection/required_pull_request_reviews", JsonMediaType, ct), "branch protection");
            count = Math.Max(count, Int(protection.RootElement, "required_approving_review_count"));
            owners |= protection.RootElement.TryGetProperty("require_code_owner_reviews", out var codeOwners)
                && codeOwners.ValueKind == JsonValueKind.True;
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Rejected)
        {
        }

        if (decision is null && count == 0)
            return null;
        return new(count, owners, decision is null or "APPROVED", Text(pull.RootElement, "html_url"));
    }

    public const string ReviewDecisionQuery = """
        query($id: ID!) {
          node(id: $id) { ... on PullRequest { reviewDecision } }
        }
        """;

    /// <summary>How long a rebase is waited for, and how often the head is re-read meanwhile.</summary>
    private static readonly TimeSpan RebaseSettleBudget = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan RebaseSettlePoll = TimeSpan.FromSeconds(2);

    private static bool Same(string? a, string? b) => !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public const string UpdateBranchMutation = """
        mutation($id: ID!, $head: GitObjectID!, $method: PullRequestBranchUpdateMethod!) {
          updatePullRequestBranch(input: { pullRequestId: $id, expectedHeadOid: $head, updateMethod: $method }) {
            pullRequest { headRefOid }
          }
        }
        """;

    /// <summary>
    /// Brings the PR branch up to date with its base. By default a rebase, over GraphQL
    /// (<c>updatePullRequestBranch</c>, <c>REBASE</c>): REST <c>update-branch</c> can only merge, which
    /// puts a merge commit on the author's branch. <see cref="ReviewCodeHost.UpdateMethod"/> <c>merge</c>
    /// keeps the REST merge (asynchronous, 202, so the new head is not known yet).
    /// </summary>
    public async Task<CodeHostBranchUpdate> UpdateBranchAsync(CodeHostTarget target, string expectedHeadSha, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        if (!string.Equals(Host(target).UpdateMethod, "merge", StringComparison.OrdinalIgnoreCase))
        {
            var pr = await GetAsync(target, $"{RepoPath(target)}/pulls/{RequirePr(target)}", JsonMediaType, ct);
            using var prDoc = Parse(pr, "pull request");
            var nodeId = Text(prDoc.RootElement, "node_id")
                ?? throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub sent the pull request without a node_id.");
            using var updated = await GraphQlAsync(target, UpdateBranchMutation,
                new Dictionary<string, object?> { ["id"] = nodeId, ["head"] = expectedHeadSha, ["method"] = "REBASE" }, ct);
            var head = updated.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("updatePullRequestBranch", out var result) && result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("pullRequest", out var updatedPr)
                    ? Text(updatedPr, "headRefOid")
                    : null;
            // GitHub answers the mutation before the rebase lands (live, 2026-11-23: the old head came
            // back), so wait briefly for the new head. Reported now, the run accepts it as a base-only
            // update and keeps its approval; seen later as a push, it would start a new round.
            for (var waited = TimeSpan.Zero; Same(head, expectedHeadSha) && waited < RebaseSettleBudget; waited += RebaseSettlePoll)
            {
                await Task.Delay(RebaseSettlePoll, ct);
                using var reread = Parse(await GetAsync(target, $"{RepoPath(target)}/pulls/{RequirePr(target)}", JsonMediaType, ct), "pull request");
                head = reread.RootElement.TryGetProperty("head", out var headRef) ? Text(headRef, "sha") : head;
            }

            return new CodeHostBranchUpdate(true, Same(head, expectedHeadSha) ? null : head, "Rebased onto the base branch.");
        }

        var body = await SendAsync(target, HttpMethod.Put, $"{RepoPath(target)}/pulls/{RequirePr(target)}/update-branch",
            new { expected_head_sha = expectedHeadSha }, ct);
        string? message = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            message = Text(doc.RootElement, "message");
        }
        catch (JsonException)
        {
        }

        return new CodeHostBranchUpdate(true, null, message);
    }

    /// <summary>
    /// GitHub #181: a prompt change pull request: the base branch's tip (<c>git/ref/heads/{base}</c>, the repo's default branch when none is
    /// named), a new branch at it (<c>POST git/refs</c>), each file written on the branch (<c>PUT contents/{path}</c>, with the blob sha when the
    /// file exists), then the pull request (<c>POST pulls</c>).
    /// </summary>
    public async Task<CodeHostOpenedPullRequest> OpenPullRequestAsync(CodeHostTarget target, CodeHostPullRequestDraft draft, CancellationToken ct)
    {
        var repo = RepoPath(target);
        var baseRef = draft.BaseRef;
        if (string.IsNullOrWhiteSpace(baseRef))
        {
            using var repository = Parse(await GetAsync(target, repo, JsonMediaType, ct), "repository");
            baseRef = Text(repository.RootElement, "default_branch")
                ?? throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub sent the repository without a default branch.");
        }

        using var head = Parse(await GetAsync(target, $"{repo}/git/ref/heads/{EscapeRef(baseRef)}", JsonMediaType, ct), "branch");
        var baseSha = head.RootElement.TryGetProperty("object", out var tip) ? Text(tip, "sha") : null;
        if (baseSha is null)
            throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub sent branch {baseRef} without its commit.");
        await SendAsync(target, HttpMethod.Post, $"{repo}/git/refs", new { @ref = $"refs/heads/{draft.Branch}", sha = baseSha }, ct);

        string? headSha = null;
        foreach (var (path, text) in draft.Files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            string? blob = null;
            try
            {
                using var existing = Parse(await GetAsync(target, $"{repo}/contents/{EscapeRef(path)}?ref={Uri.EscapeDataString(draft.Branch)}", JsonMediaType, ct),
                    "file");
                blob = Text(existing.RootElement, "sha");
            }
            catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.NotFound)
            {
            }

            var content = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));
            object payload = blob is null
                ? new { message = draft.CommitMessage, content, branch = draft.Branch }
                : new { message = draft.CommitMessage, content, branch = draft.Branch, sha = blob };
            using var written = Parse(await SendAsync(target, HttpMethod.Put, $"{repo}/contents/{EscapeRef(path)}", payload, ct), "file write");
            headSha = written.RootElement.TryGetProperty("commit", out var commit) ? Text(commit, "sha") : headSha;
        }

        using var opened = Parse(await SendAsync(target, HttpMethod.Post, $"{repo}/pulls",
            new { title = draft.Title, head = draft.Branch, @base = baseRef, body = draft.Body }, ct), "pull request");
        var number = opened.RootElement.TryGetProperty("number", out var n) && n.TryGetInt32(out var value) ? value
            : throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub sent the new pull request without a number.");
        // GitHub #68: the labels (POST issues/{n}/labels), best effort: the pull request is open either way.
        if (draft.Labels is { Count: > 0 } labels)
        {
            try
            {
                await SendAsync(target, HttpMethod.Post, $"{repo}/issues/{number}/labels", new { labels }, ct);
            }
            catch (CodeHostException)
            {
            }
        }

        return new CodeHostOpenedPullRequest(number, Text(opened.RootElement, "html_url"), draft.Branch, baseRef, headSha);
    }

    /// <summary>How often a merge GitHub answers 405 (not mergeable yet) is tried, and the pause between tries.</summary>
    private const int MergeAttempts = 4;

    private static readonly TimeSpan MergeRetryDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// <c>PUT pulls/{n}/merge</c> with <c>sha</c> = the approved head, so GitHub refuses (409) a head that
    /// moved since the approval. Just after a rebase GitHub may still be computing mergeability and
    /// answer 405; that is retried a few times. A 405 merged nothing, so the retry is safe for a write.
    /// </summary>
    public Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CancellationToken ct) =>
        MergeAsync(target, expectedHeadSha, method, null, ct);

    /// <summary>GitHub #68: with <paramref name="commit"/>, the merge commit's <c>commit_title</c> and <c>commit_message</c>.</summary>
    public async Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CodeHostMergeCommit? commit, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        var path = $"{RepoPath(target)}/pulls/{RequirePr(target)}/merge";
        object request = commit is null
            ? new { sha = expectedHeadSha, merge_method = method }
            : new { sha = expectedHeadSha, merge_method = method, commit_title = commit.Title, commit_message = commit.Message };
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var doc = Parse(await SendAsync(target, HttpMethod.Put, path, request, ct), "merge");
                var merged = doc.RootElement.TryGetProperty("merged", out var flag) && flag.ValueKind == JsonValueKind.True;
                return new CodeHostMerge(merged, Text(doc.RootElement, "sha"), Text(doc.RootElement, "message"));
            }
            catch (CodeHostException ex) when (ex.StatusCode == 405 && attempt < MergeAttempts)
            {
                await Task.Delay(MergeRetryDelay, ct);
            }
        }
    }

    /// <summary>
    /// <c>GET pulls?state=open</c>, page by page. Each page is a conditional GET, so an unchanged
    /// listing costs a 304 that GitHub does not count against the rate limit.
    /// </summary>
    public async Task<IReadOnlyList<CodeHostOpenPullRequest>> ListOpenPullRequestsAsync(CodeHostTarget target, CancellationToken ct)
    {
        var prs = new List<CodeHostOpenPullRequest>();
        for (var page = 1; page <= MaxListingPages; page++)
        {
            var body = await GetAsync(target, $"{RepoPath(target)}/pulls?state=open&per_page={PageSize}&page={page}", JsonMediaType, ct);
            using var doc = ParseArray(body, "pull request list");
            var count = 0;
            foreach (var pr in doc.RootElement.EnumerateArray())
            {
                prs.Add(ParseOpenPullRequest(pr));
                count++;
            }

            if (count < PageSize)
                break;
        }

        return prs;
    }

    public async Task<IReadOnlyList<CodeHostReviewRequest>> ListReviewRequestsAsync(CodeHostTarget target, CancellationToken ct)
    {
        var path = $"{RepoPath(target)}/issues/{RequirePr(target)}/timeline";
        var requests = new List<CodeHostReviewRequest>();
        for (var page = 1; page <= MaxListingPages; page++)
        {
            using var doc = ParseArray(await GetAsync(target, $"{path}?per_page={PageSize}&page={page}", JsonMediaType, ct), "PR timeline");
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && Text(item, "event") == "review_requested"
                    && ReviewWebhookEvents.ReviewRequest(item, "actor", Time(item, "created_at")) is { } request)
                    requests.Add(request);
            }
            if (doc.RootElement.GetArrayLength() < PageSize)
                break;
        }
        return requests;
    }

    /// <summary>
    /// <c>GET issues/comments?since=</c>, page by page, keeping comments on PRs: a PR comment's
    /// <c>html_url</c> has <c>/pull/</c>, or the comment carries a <c>pull_request_url</c>. The URL only
    /// changes when <paramref name="since"/> does, so a caller that keeps its cursor still gets 304s.
    /// </summary>
    public async Task<IReadOnlyList<CodeHostConversationComment>> ListConversationCommentsAsync(CodeHostTarget target, DateTime since, CancellationToken ct) =>
        await ListCommentsAsync(target, null, since, ct);

    /// <summary>GitHub #321: <c>GET issues/{n}/comments?since=</c>, the PR's own conversation comments.</summary>
    public Task<CodeHostConversationListing> ListPrConversationCommentsAsync(CodeHostTarget target, DateTime since, CancellationToken ct) =>
        ListCommentsAsync(target, RequirePr(target), since, ct);

    private async Task<CodeHostConversationListing> ListCommentsAsync(CodeHostTarget target, int? prNumber, DateTime since,
        CancellationToken ct)
    {
        var path = prNumber is null ? $"{RepoPath(target)}/issues/comments" : $"{RepoPath(target)}/issues/{prNumber}/comments";
        var utc = since.Kind == DateTimeKind.Local ? since.ToUniversalTime() : DateTime.SpecifyKind(since, DateTimeKind.Utc);
        var stamp = utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var comments = new List<CodeHostConversationComment>();
        for (var page = 1; page <= MaxListingPages; page++)
        {
            var body = await GetAsync(target, $"{path}?since={stamp}&per_page={PageSize}&page={page}", JsonMediaType, ct);
            using var doc = ParseArray(body, "comment list");
            var count = 0;
            foreach (var comment in doc.RootElement.EnumerateArray())
            {
                count++;
                if (ParseConversationComment(comment) is { } parsed)
                    comments.Add(parsed);
            }

            if (count < PageSize)
                return new(comments, capped: false);
        }

        return new(comments, capped: true);
    }

    public async Task<IReadOnlyList<CodeHostConversationComment>> ListPullRequestCommentsAsync(CodeHostTarget target, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        var number = RequirePr(target);
        var path = $"{RepoPath(target)}/issues/{number}/comments";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, Host(target).TimeoutSeconds)));
        try
        {
            // A deletion can move the next unread comment behind an offset. A short final
            // page alone proves nothing across requests. Require an identical second view,
            // including the authors and bodies, before using any multi-page evidence.
            var comments = await ReadHistoryAsync(target, path, number, budget.Token);
            if (comments.Count >= PageSize && !comments.SequenceEqual(await ReadHistoryAsync(target, path, number, budget.Token)))
                throw new CodeHostException(CodeHostFailureKind.Unavailable, "Pull request comments changed during reconciliation.");
            return comments;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CodeHostException(CodeHostFailureKind.Unavailable, "Pull request comment reconciliation timed out.");
        }
    }

    private async Task<List<CodeHostConversationComment>> ReadHistoryAsync(CodeHostTarget target, string path, int number, CancellationToken ct)
    {
        var comments = new List<CodeHostConversationComment>();
        long previous = 0;
        for (var page = 1; page <= MaxListingPages; page++)
        {
            var body = await GetAsync(target, $"{path}?per_page={PageSize}&page={page}", JsonMediaType, ct);
            using var entries = ParseArray(body, "pull request comments");
            if (entries.RootElement.GetArrayLength() > PageSize)
                throw new CodeHostException(CodeHostFailureKind.Unavailable, "Unexpected pull request comment page size.");
            foreach (var entry in entries.RootElement.EnumerateArray())
            {
                // The issue's comment feed is in ascending immutable comment ID order.
                if (entry.ValueKind != JsonValueKind.Object || Text(entry, "body") is null
                    || !entry.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
                    || !id.TryGetInt64(out var current) || current <= previous
                    || ParseConversationComment(entry) is not { } comment || comment.PrNumber != number)
                    throw new CodeHostException(CodeHostFailureKind.Unavailable, "Incomplete pull request comment evidence.");
                previous = current;
                comments.Add(comment);
            }
            if (entries.RootElement.GetArrayLength() < PageSize)
                return comments;
        }
        throw new CodeHostException(CodeHostFailureKind.TooLarge, "Incomplete pull request history cannot rule out a previous delivery.");
    }

    /// <summary>CARD-2412: <c>GET pulls/{n}/reviews</c>, page by page, keeping submitted reviews that have a body.</summary>
    public async Task<IReadOnlyList<CodeHostSubmittedReview>> ListSubmittedReviewsAsync(CodeHostTarget target, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        var number = RequirePr(target);
        var path = $"{RepoPath(target)}/pulls/{number}/reviews";
        var reviews = new List<CodeHostSubmittedReview>();
        for (var page = 1; page <= MaxListingPages; page++)
        {
            using var entries = ParseArray(await GetAsync(target, $"{path}?per_page={PageSize}&page={page}", JsonMediaType, ct), "reviews");
            foreach (var entry in entries.RootElement.EnumerateArray())
            {
                if (ParseSubmittedReview(entry) is not { } parsed)
                    continue;
                reviews.Add(parsed.PrNumber == 0 ? parsed with { PrNumber = number } : parsed);
            }

            if (entries.RootElement.GetArrayLength() < PageSize)
                break;
        }

        return reviews;
    }

    /// <summary>
    /// CARD-2154 (D-7): <c>GET pulls/{n}/reviews</c>, page by page like <see cref="ListSubmittedReviewsAsync"/>, keeping only
    /// <c>APPROVED</c> reviews (<see cref="ParseApproval"/>), empty bodies included.
    /// </summary>
    public async Task<IReadOnlyList<CodeHostApproval>> ListApprovalsAsync(CodeHostTarget target, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        var number = RequirePr(target);
        var path = $"{RepoPath(target)}/pulls/{number}/reviews";
        var approvals = new List<CodeHostApproval>();
        // GitHub #334: GitHub lists reviews oldest first; a person's later CHANGES_REQUESTED replaces their earlier approval.
        var changesRequested = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        for (var page = 1; page <= MaxListingPages; page++)
        {
            using var entries = ParseArray(await GetAsync(target, $"{path}?per_page={PageSize}&page={page}", JsonMediaType, ct), "reviews");
            foreach (var entry in entries.RootElement.EnumerateArray())
            {
                if (ParseApproval(entry) is { } approval)
                    approvals.Add(approval);
                else if (entry.ValueKind == JsonValueKind.Object
                         && string.Equals(Text(entry, "state"), "CHANGES_REQUESTED", StringComparison.OrdinalIgnoreCase)
                         && entry.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object
                         && Text(user, "login") is { Length: > 0 } login
                         && (Time(entry, "submitted_at") ?? Time(entry, "created_at")) is { } at)
                    changesRequested[login] = at;
            }

            if (entries.RootElement.GetArrayLength() < PageSize)
                break;
            if (page == MaxListingPages)
                throw new CodeHostException(CodeHostFailureKind.TooLarge, "Incomplete review history cannot establish current approvals.");
        }

        return approvals.Select(a => changesRequested.TryGetValue(a.Login, out var later) && later > a.SubmittedAt ? a with { Current = false } : a)
            .ToList();
    }

    /// <summary><c>POST issues/{n}/comments</c>: a PR's conversation is its issue; the Pull requests permission is enough.</summary>
    public async Task<CodeHostThreadReply> PostConversationCommentAsync(CodeHostTarget target, string body, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        var created = await SendAsync(target, HttpMethod.Post, $"{RepoPath(target)}/issues/{RequirePr(target)}/comments", new { body }, ct);
        using var doc = Parse(created, "comment");
        return new CodeHostThreadReply(doc.RootElement.TryGetProperty("id", out var id) ? id.ToString() : "", Text(doc.RootElement, "html_url"));
    }

    /// <summary>GitHub #277: <c>PATCH issues/comments/{id}</c>.</summary>
    public async Task<bool> EditConversationCommentAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct)
    {
        await SendAsync(RequireCapturedRepository(target), HttpMethod.Patch, $"{RepoPath(target)}/issues/comments/{Uri.EscapeDataString(commentId)}",
            new { body }, ct);
        return true;
    }

    /// <summary>GitHub #335: <c>GET pulls/comments/{id}/reactions</c>, every page: each reaction's content, who left it and when.</summary>
    public async Task<IReadOnlyList<CodeHostReaction>> ListReviewCommentReactionsAsync(CodeHostTarget target, string commentId, CancellationToken ct)
    {
        var path = $"{RepoPath(target)}/pulls/comments/{Uri.EscapeDataString(commentId)}/reactions";
        var reactions = new List<CodeHostReaction>();
        for (var page = 1; page <= MaxListingPages; page++)
        {
            using var entries = ParseArray(await GetAsync(target, $"{path}?per_page={PageSize}&page={page}", JsonMediaType, ct), "reactions");
            foreach (var entry in entries.RootElement.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object && Text(entry, "content") is { Length: > 0 } content
                    && entry.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object && Text(user, "login") is { Length: > 0 } login)
                    reactions.Add(new CodeHostReaction(login, content, Time(entry, "created_at") ?? DateTime.MinValue));
            }

            if (entries.RootElement.GetArrayLength() < PageSize)
                break;
        }

        return reactions;
    }

    /// <summary><c>POST issues/comments/{id}/reactions</c>.</summary>
    public async Task AddCommentReactionAsync(CodeHostTarget target, string commentId, string reaction, CancellationToken ct) =>
        await SendAsync(RequireCapturedRepository(target), HttpMethod.Post, $"{RepoPath(target)}/issues/comments/{Uri.EscapeDataString(commentId)}/reactions",
            new { content = reaction }, ct);

    public async Task<CodeHostWriteEvidence?> FindWriteAsync(CodeHostTarget target, CodeHostWriteIntent intent, CancellationToken ct)
    {
        RequireCapturedRepository(target);
        if (intent.Operation == "thread_resolved")
        {
            var threads = await ListReviewThreadsAsync(target, ct);
            var thread = threads.FirstOrDefault(t => t.IsResolved &&
                (t.ThreadId == intent.ResourceId || t.Comments.FirstOrDefault()?.CommentId == intent.ResourceId));
            return thread is null ? null : new(thread.ThreadId, thread.Comments.FirstOrDefault()?.Url);
        }

        var repo = RepoPath(target);
        var path = intent.Operation switch
        {
            "comment_posted" => $"{repo}/issues/{RequirePr(target)}/comments",
            "review_posted" or "approved" => $"{repo}/pulls/{RequirePr(target)}/reviews",
            "thread_reply_posted" => $"{repo}/pulls/{RequirePr(target)}/comments",
            "status_set" when intent.Sha is { } sha => $"{repo}/commits/{Uri.EscapeDataString(sha)}/statuses",
            _ => null,
        };
        if (path is null)
            return null;

        var field = intent.Operation == "status_set" ? "description" : "body";
        for (var page = 1; page <= MaxListingPages; page++)
        {
            using var entries = ParseArray(await GetAsync(target, $"{path}?per_page={PageSize}&page={page}", JsonMediaType, ct), "write evidence");
            foreach (var entry in entries.RootElement.EnumerateArray())
            {
                var content = Text(entry, field);
                var matched = intent.Operation == "status_set"
                    ? Text(entry, "context") == intent.ResourceId && content?.StartsWith(intent.Marker + " ", StringComparison.Ordinal) == true
                    : content?.EndsWith($"<!-- {intent.Marker} -->", StringComparison.Ordinal) == true;
                if (matched && (intent.Operation != "thread_reply_posted" ||
                    (entry.TryGetProperty("in_reply_to_id", out var parent) && parent.ToString() == intent.ResourceId)))
                    return new(entry.TryGetProperty("id", out var id) ? id.ToString() : null, Text(entry, "html_url"));
            }
            if (entries.RootElement.GetArrayLength() < PageSize)
                break;
        }
        return null;
    }

    public static CodeHostOpenPullRequest ParseOpenPullRequest(JsonElement pr) => new CodeHostOpenPullRequest(
        pr.GetProperty("number").GetInt32(),
        Text(pr, "title") ?? "",
        pr.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? Text(user, "login") ?? "" : "",
        pr.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True,
        pr.TryGetProperty("base", out var @base) && @base.ValueKind == JsonValueKind.Object ? Text(@base, "ref") ?? "" : "",
        pr.TryGetProperty("head", out var head) && head.ValueKind == JsonValueKind.Object ? Text(head, "sha") ?? "" : "",
        pr.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
            ? labels.EnumerateArray().Select(l => l.ValueKind == JsonValueKind.Object ? Text(l, "name") : null).OfType<string>().ToList()
            : [],
        Time(pr, "updated_at") ?? DateTime.MinValue, Time(pr, "created_at"))
    {
        AuthorAssociation = Text(pr, "author_association"),
        RequestedReviewers = RequestedReviewers(pr),
    };

    private static IReadOnlyList<CodeHostReviewTarget> RequestedReviewers(JsonElement pr)
    {
        List<CodeHostReviewTarget>? result = null;
        if (pr.TryGetProperty("requested_reviewers", out var users) && users.ValueKind == JsonValueKind.Array)
            foreach (var user in users.EnumerateArray())
                if (user.ValueKind == JsonValueKind.Object && Text(user, "login") is { Length: > 0 } login)
                    (result ??= []).Add(new(login));
        if (pr.TryGetProperty("requested_teams", out var teams) && teams.ValueKind == JsonValueKind.Array)
            foreach (var team in teams.EnumerateArray())
                if (team.ValueKind == JsonValueKind.Object && Text(team, "slug") is { Length: > 0 } slug)
                    (result ??= []).Add(new(null, slug));
        // Keep the shared empty value when a conditional GET reuses a PR without requests.
        return result is null ? Array.Empty<CodeHostReviewTarget>() : result;
    }

    /// <summary>
    /// CARD-2412: a submitted review with a body, or null for a pending review, an empty body, or any other state.
    /// The stored state is the host's original text. The pull-request number comes from <c>html_url</c> or <c>pull_request_url</c>.
    /// </summary>
    public static CodeHostSubmittedReview? ParseSubmittedReview(JsonElement review)
    {
        var state = Text(review, "state");
        if (!IsSubmittedReviewState(state))
            return null;
        var body = Text(review, "body");
        if (string.IsNullOrWhiteSpace(body) || !review.TryGetProperty("id", out var id))
            return null;
        var number = NumberAfter(Text(review, "html_url"), "/pull/")
            ?? NumberAfter(Text(review, "pull_request_url"), "/pulls/")
            ?? 0;
        return new CodeHostSubmittedReview(
            id.ToString(),
            number,
            review.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? Text(user, "login") ?? "" : "",
            Text(review, "author_association") ?? "NONE",
            body,
            state!,
            Time(review, "submitted_at") ?? Time(review, "created_at") ?? DateTime.MinValue,
            Text(review, "html_url"));
    }

    /// <summary>
    /// CARD-2154 (D-7): an <c>APPROVED</c> review with a login and a submitted (else created) time, whatever its body; null for
    /// anything else, including a review with no parseable time (never a substituted time).
    /// </summary>
    public static CodeHostApproval? ParseApproval(JsonElement review)
    {
        if (review.ValueKind != JsonValueKind.Object || !string.Equals(Text(review, "state"), "APPROVED", StringComparison.OrdinalIgnoreCase))
            return null;
        var login = review.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? Text(user, "login") : null;
        if (string.IsNullOrWhiteSpace(login))
            return null;
        return (Time(review, "submitted_at") ?? Time(review, "created_at")) is { } at
            ? new CodeHostApproval(login, at, Text(review, "commit_id"), review.TryGetProperty("id", out var id) ? id.ToString() : null,
                Text(review, "author_association"))
            : null;
    }

    private static bool IsSubmittedReviewState(string? state) =>
        state is not null && (state.Equals("COMMENTED", StringComparison.OrdinalIgnoreCase)
            || state.Equals("CHANGES_REQUESTED", StringComparison.OrdinalIgnoreCase)
            || state.Equals("APPROVED", StringComparison.OrdinalIgnoreCase));

    /// <summary>A comment on a PR, or null for a comment on an issue.</summary>
    public static CodeHostConversationComment? ParseConversationComment(JsonElement comment)
    {
        var number = NumberAfter(Text(comment, "html_url"), "/pull/");
        if (number is null && Text(comment, "pull_request_url") is { } pullUrl)
            number = NumberAfter(pullUrl, "/pulls/") ?? NumberAfter(Text(comment, "issue_url"), "/issues/");
        if (number is null || !comment.TryGetProperty("id", out var id))
            return null;
        return new CodeHostConversationComment(
            id.ToString(),
            number.Value,
            comment.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? Text(user, "login") ?? "" : "",
            Text(comment, "author_association") ?? "NONE",
            Text(comment, "body") ?? "",
            Time(comment, "created_at") ?? DateTime.MinValue);
    }

    /// <summary>The number after the last <paramref name="marker"/> in a URL (<c>…/pull/12#issuecomment-1</c> is 12).</summary>
    private static int? NumberAfter(string? url, string marker)
    {
        if (string.IsNullOrEmpty(url))
            return null;
        var at = url.LastIndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
            return null;
        var start = at + marker.Length;
        var end = start;
        while (end < url.Length && char.IsAsciiDigit(url[end]))
            end++;
        return end > start && int.TryParse(url.AsSpan(start, end - start), out var n) ? n : null;
    }

    public static CodeHostPullRequest ParsePullRequest(JsonElement root)
    {
        var merged = root.TryGetProperty("merged", out var m) && m.ValueKind == JsonValueKind.True
            || root.TryGetProperty("merged_at", out var at) && at.ValueKind == JsonValueKind.String;
        var state = Text(root, "state") == "closed"
            ? merged ? CodeHostPullRequestState.Merged : CodeHostPullRequestState.Closed
            : CodeHostPullRequestState.Open;
        var head = root.GetProperty("head");
        var @base = root.GetProperty("base");
        return new CodeHostPullRequest(
            root.GetProperty("number").GetInt32(),
            Text(root, "title") ?? "",
            Text(root, "body"),
            root.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? Text(user, "login") ?? "" : "",
            null,
            Text(@base, "ref") ?? "",
            Text(@base, "sha") ?? "",
            Text(head, "ref") ?? "",
            Text(head, "sha") ?? "",
            Text(root, "html_url"),
            state,
            root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True,
            Labels: root.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                ? labels.EnumerateArray().Take(100).Select(label => Text(label, "name") ?? "").ToArray() : null,
            UpdatedAt: Time(root, "updated_at"), ClosedAt: Time(root, "closed_at") ?? Time(root, "merged_at"))
        {
            AuthorAssociation = Text(root, "author_association"),
            RequestedReviewers = RequestedReviewers(root),
            MergeCommitSha = state == CodeHostPullRequestState.Merged ? Text(root, "merge_commit_sha") : null,
            ChangedFileCount = root.TryGetProperty("changed_files", out var changedFiles) &&
                changedFiles.ValueKind == JsonValueKind.Number && changedFiles.TryGetInt32(out var count) ? count : null,
        };
    }

    public static CodeHostChangedFile ParseFile(JsonElement file)
    {
        var (gitLinkFrom, gitLinkTo) = GitLinkShas(GitLinkPatch(file));
        return new CodeHostChangedFile(
            Text(file, "filename") ?? "",
            Text(file, "status") switch
            {
                "added" => CodeHostFileStatus.Added,
                "modified" => CodeHostFileStatus.Modified,
                "removed" => CodeHostFileStatus.Deleted,
                "renamed" => CodeHostFileStatus.Renamed,
                "copied" => CodeHostFileStatus.Copied,
                _ => CodeHostFileStatus.Other,
            },
            file.TryGetProperty("additions", out var add) && add.TryGetInt32(out var a) ? a : 0,
            file.TryGetProperty("deletions", out var del) && del.TryGetInt32(out var d) ? d : 0,
            Text(file, "previous_filename"),
            gitLinkFrom,
            gitLinkTo);
    }

    /// <summary>Longest patch read for gitlink lines. A gitlink patch is a hunk header and two lines, about 110 characters.</summary>
    private const int MaxGitLinkPatchChars = 512;

    private const string SubprojectCommit = "Subproject commit ";

    /// <summary>
    /// The file's <c>patch</c> when its raw JSON (quotes and escapes included, at least one byte per character) is short enough
    /// to hold a gitlink patch. An ordinary file's patch, which can be large, is never decoded.
    /// </summary>
    private static string? GitLinkPatch(JsonElement file) =>
        file.TryGetProperty("patch", out var patch) && patch.ValueKind == JsonValueKind.String
        && System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(patch).Length <= 2 * MaxGitLinkPatchChars + 2
            ? patch.GetString()
            : null;

    /// <summary>
    /// CARD-2418 (D-4): the two commits of a submodule gitlink, from a patch that is only a removed and an added
    /// <c>Subproject commit {40 hex}</c> line (plus hunk headers and no-newline markers). The patch is pull request content:
    /// it is read only up to <see cref="MaxGitLinkPatchChars"/>, without a regex, and any other line, a second gitlink line on
    /// one side, or a SHA that is not 40 lowercase hex gives no SHAs.
    /// </summary>
    internal static (string? From, string? To) GitLinkShas(string? patch)
    {
        if (string.IsNullOrEmpty(patch) || patch.Length > MaxGitLinkPatchChars)
            return (null, null);

        string? from = null, to = null;
        foreach (var raw in patch.Split('\n'))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (line.Length == 0 || line.StartsWith("@@", StringComparison.Ordinal) || line[0] == '\\')
                continue;
            var text = line.AsSpan(1);
            if (!text.StartsWith(SubprojectCommit, StringComparison.Ordinal) || !GitCommitSha.IsCommitSha(text[SubprojectCommit.Length..]))
                return (null, null);
            var sha = text[SubprojectCommit.Length..].ToString();
            if (line[0] == '-' && from is null)
                from = sha;
            else if (line[0] == '+' && to is null)
                to = sha;
            else
                return (null, null);
        }

        return from is not null && to is not null ? (from, to) : (null, null);
    }

    /// <summary>
    /// The verified user's access to a repository on the same GitHub API issuer.
    /// GitHub's collaborator endpoint addresses the account by login and returns its immutable id.
    /// </summary>
    public async Task<ReviewRepositoryPermission?> GetRepoPermissionAsync(CodeHostTarget target, GitHubSignInUser user, CancellationToken ct)
    {
        if (user.Id <= 0 || ApiRoot(Host(target)) != user.Issuer)
            return null;

        CodeHostRepositoryIdentity? repository;
        string body;
        try
        {
            repository = await GetRepositoryIdentityAsync(target, ct);
            if (repository is null)
                return null;
            var path = FormattableString.Invariant($"repositories/{repository.Id}/collaborators/{Uri.EscapeDataString(user.Login)}/permission");
            body = await GetAsync(target, path, JsonMediaType, ct, issuer: user.Issuer, requireExactEndpoint: true);
        }
        catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.NotFound)
        {
            return null;
        }

        using var doc = Parse(body, "permission");
        return doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("user", out var collaborator) && ReadId(collaborator) == user.Id
            && PermissionOf(doc.RootElement) is { Length: > 0 } permission
            ? new ReviewRepositoryPermission(repository, permission)
            : null;
    }

    /// <summary>
    /// GitHub #96: a login's permission on a repository, by login alone, for a viewer a trusted proxy named (there is no
    /// signed-in user id to verify). Null when GitHub knows no such collaborator.
    /// </summary>
    public async Task<string?> GetLoginPermissionAsync(CodeHostTarget target, string login, CancellationToken ct, string? repositoryKey = null)
    {
        try
        {
            var repository = await GetRepositoryIdentityAsync(target, ct);
            if (repository is null || (repositoryKey is not null && repository.Key != repositoryKey))
                return null;
            var path = FormattableString.Invariant($"repositories/{repository.Id}/collaborators/{Uri.EscapeDataString(login)}/permission");
            var body = await GetAsync(target, path, JsonMediaType, ct, issuer: repositoryKey is null ? null : repository.Issuer, requireExactEndpoint: repositoryKey is not null);
            using var doc = Parse(body, "permission");
            return doc.RootElement.ValueKind == JsonValueKind.Object ? PermissionOf(doc.RootElement) : null;
        }
        catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// CARD-2196: GitHub's legacy <c>permission</c> folds maintain into write and triage into read; <c>role_name</c> keeps them.
    /// A custom role name falls back to the base permission.
    /// </summary>
    internal static string? PermissionOf(JsonElement root) =>
        Text(root, "role_name") is { Length: > 0 } role && ReviewAuthSettings.Rank(role) > 0 ? role : Text(root, "permission");

    internal static Uri ApiRoot(string? url) =>
        new((string.IsNullOrWhiteSpace(url) ? DefaultApiRoot : url).TrimEnd('/') + "/");

    internal static long? ReadId(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("id", out var id)
        && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var result) && result > 0 ? result : null;

    /// <summary>One conditional GET. A 304 returns the cached body; any other non-2xx throws <see cref="CodeHostException"/>.</summary>
    private async Task<string> GetAsync(CodeHostTarget target, string path, string accept, CancellationToken ct,
        Uri? issuer = null, bool requireExactEndpoint = false, string? organization = null) =>
        (await GetWithETagAsync(target, path, accept, ct, issuer, requireExactEndpoint, organization, null, persisted: false)).Body;

    /// <summary>
    /// <see cref="GetAsync"/>, returning the response's ETag too. CARD-2575: with <paramref name="persisted"/> the validator is the caller's
    /// (<paramref name="validator"/>, possibly none) instead of the response cache's, and the cache is not written.
    /// </summary>
    private async Task<(string Body, string? ETag)> GetWithETagAsync(CodeHostTarget target, string path, string accept, CancellationToken ct,
        Uri? issuer, bool requireExactEndpoint, string? organization, CodeHostResponseCache.Entry? validator, bool persisted)
    {
        var host = Host(target);
        issuer ??= target.Repository?.Issuer;
        requireExactEndpoint |= target.Repository is not null;
        var uri = new Uri(ApiRoot(host.BaseUrl), path);
        var key = ResponseKey(target, accept, path);
        // GitHub #324: within one refresh or event, a repeated read is answered from the first answer. Not a read validated by the
        // caller's own stored version (CARD-2575): it needs the response's ETag, and keeps its answer itself.
        var reads = persisted ? null : CodeHostCallContext.Current.Reads;
        var readKey = ReadKey(target.HostId, accept, path);
        if (reads is not null && !CodeHostCallContext.Current.LiveRead && reads.TryGet(readKey, _time.GetUtcNow(), ReadWindow, out var answered))
            return (answered, null);
        var cached = persisted ? validator : await cache.GetAsync(key, ct);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Antiphon-Review", "1.0"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", ApiVersion);
        await AuthorizeAsync(request, target, host, ct, organization);
        if (cached is not null)
            request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);

        var seconds = Math.Max(1, host.TimeoutSeconds);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            using var call = Call(request, path);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (issuer is not null && (response.RequestMessage?.RequestUri is not { } responseUri
                    || !issuer.IsBaseOf(responseUri) || requireExactEndpoint && responseUri != uri))
                throw new CodeHostException(CodeHostFailureKind.Rejected, "GitHub did not answer from the expected API endpoint.");
            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                call.Complete(response, null);
                reads?.Remember(readKey, cached.Body, _time.GetUtcNow());
                return (cached.Body, response.Headers.ETag?.ToString() ?? cached.ETag);
            }
            var body = await call.ReadBodyAsync(response, budget.Token);
            if (!response.IsSuccessStatusCode)
                throw Failure(response, body, "GET", path);
            var etag = response.Headers.ETag?.ToString();
            if (etag is not null && !persisted)
                await cache.SetAsync(key, etag, body, ct);
            reads?.Remember(readKey, body, _time.GetUtcNow());
            return (body, etag);
        }
        catch (HttpRequestException ex)
        {
            throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub GET {path}: {ex.Message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub GET {path}: no response within {seconds}s.");
        }
    }

    /// <summary>One write with a JSON body. Never cached and never retried: a write is not idempotent.</summary>
    private async Task<string> SendAsync(CodeHostTarget target, HttpMethod method, string path, object payload, CancellationToken ct)
    {
        var host = Host(target);
        var uri = new Uri(ApiRoot(host), path);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonMediaType));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Antiphon-Review", "1.0"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", ApiVersion);
        request.Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
        // GitHub #324: a write changes what the scope read: later reads go to the host.
        var reads = CodeHostCallContext.Current.Reads;
        reads?.Forget();

        var seconds = Math.Max(1, host.TimeoutSeconds);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds), _time);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            await AuthorizeAsync(request, target, host, budget.Token);
            using var call = Call(request, path);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (target.Repository is not null && response.RequestMessage?.RequestUri != uri)
                throw new CodeHostException(CodeHostFailureKind.Rejected, "GitHub redirected a repository-bound write.");
            var body = await call.ReadBodyAsync(response, budget.Token);
            if (!response.IsSuccessStatusCode)
                throw Failure(response, body, method.Method, path);
            return body;
        }
        catch (HttpRequestException ex)
        {
            throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub {method.Method} {path}: {ex.Message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub {method.Method} {path}: no response within {seconds}s.");
        }
        finally
        {
            reads?.Forget();
        }
    }

    /// <summary>One adapter send through the body read, including failed sends and conditional rechecks.</summary>
    /// <summary>One measured send, counted against the scope's budget (GitHub #324).</summary>
    private HttpCall Call(HttpRequestMessage request, string path) => new(_time, request, path, logger, callStats, Calls.RefreshBudget);

    /// <summary>GitHub #324: how long a read scope's answer serves a repeat.</summary>
    private TimeSpan ReadWindow => TimeSpan.FromSeconds(Math.Max(0, Calls.ReadScopeSeconds));

    /// <summary>GitHub #324: a read scope's key for a GET: the host, the media type and the path relative to the API root.</summary>
    private static string ReadKey(string hostId, string accept, string path) => $"{hostId}|{accept}|{path}";

    private sealed class HttpCall(TimeProvider clock, HttpRequestMessage request, string path, ILogger<GitHubCodeHost>? logger,
        CodeHostCallStats? callStats, int budget = 0) : IDisposable
    {
        // Registration can invoke listeners too. Create the instruments once, inside Complete's guard.
        private static readonly Lazy<Instruments> Metrics = new(() => new Instruments());

        private sealed class Instruments
        {
            private static readonly Meter Meter = new(MeterName);
            public readonly Counter<long> Calls = Meter.CreateCounter<long>("review.code_host.http.calls");
            public readonly Counter<long> RequestBytes = Meter.CreateCounter<long>("review.code_host.http.request.size", "By");
            public readonly Counter<long> ResponseBytes = Meter.CreateCounter<long>("review.code_host.http.response.size", "By");
            public readonly Histogram<double> Duration = Meter.CreateHistogram<double>("review.code_host.http.duration", "s",
                advice: new InstrumentAdvice<double>
                {
                    HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 0.75, 1, 1.5, 2, 3, 5, 7.5, 10, 15, 20, 30, 45, 60, 120],
                });
        }

        private readonly (string Method, long RequestBytes, long Timestamp)? _start = TryStart(clock, request);
        private bool _completed;

        private static (string, long, long)? TryStart(TimeProvider clock, HttpRequestMessage request)
        {
            try
            {
                return (request.Method.Method, request.Content?.Headers.ContentLength ?? 0, clock.GetTimestamp());
            }
            catch (Exception)
            {
                // Skip this measurement without preventing the send.
                return null;
            }
        }

        public async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            Complete(response, body);
            return body;
        }

        public void Complete(HttpResponseMessage? response, string? body)
        {
            if (_completed || _start is not { } start)
                return;
            _completed = true;
            try
            {
                var elapsed = clock.GetElapsedTime(start.Timestamp);
                var seconds = elapsed.TotalSeconds;
                var status = response?.StatusCode;
                // A 304 can declare the representation's length even though no body was transferred.
                var responseBytes = response is null || body is null || status == HttpStatusCode.NotModified
                    ? 0
                    : response.Content.Headers.ContentLength ?? System.Text.Encoding.UTF8.GetByteCount(body);
                var route = Route(path);
                var outcome = status is { } code ? ((int)code).ToString(System.Globalization.CultureInfo.InvariantCulture) : "error";
                var context = CodeHostCallContext.Current;
                try
                {
                    // GitHub #324: the scope's budget; crossing it is said once, with the calls by endpoint.
                    if (context.Reads is { } reads && reads.Count(route, budget))
                        logger?.LogInformation(
                            "Review code host {Caller} for run {RunId} (event {EventType}) reached its budget of {Budget} calls: {Breakdown}. "
                            + "Work that can wait goes to the next pass.", context.Caller, context.RunId, context.EventType, budget, reads.Breakdown());
                }
                catch (Exception)
                {
                    // Counting never affects the send.
                }
                try
                {
                    callStats?.Record(clock.GetUtcNow(), context, start.Method, route, outcome, elapsed, start.RequestBytes, responseBytes);
                }
                catch (Exception)
                {
                    // The report's wall clock and history are independent of logging, metrics and the send.
                }
                try
                {
                    if (logger?.IsEnabled(LogLevel.Debug) == true)
                        logger.LogDebug(
                            "Review code host {Caller} {Method} {Route} {Status} in {DurationSeconds}s, sent {RequestBytes} B, received {ResponseBytes} B, run {RunId}, event {EventType}, delivery {DeliveryId}",
                            context.Caller, start.Method, route, outcome, seconds, start.RequestBytes, responseBytes,
                            context.RunId, context.EventType, context.DeliveryId);
                }
                catch (Exception)
                {
                    // A broken logging provider must not suppress the meter or affect the operation.
                }
                var tags = new TagList
                {
                    { "caller", context.Caller },
                    { "method", start.Method },
                    { "route", route },
                    { "status", outcome },
                };
                var metrics = Metrics.Value;
                metrics.Calls.Add(1, tags);
                metrics.Duration.Record(seconds, tags);
                metrics.RequestBytes.Add(start.RequestBytes, tags);
                metrics.ResponseBytes.Add(responseBytes, tags);
            }
            catch (Exception)
            {
                // Synchronous listeners must never replace an HTTP result or an exception unwinding through Dispose.
            }
        }

        public void Dispose() => Complete(null, null);

        // Only literals reach the meter and report. Match the relative path before any host prefix or redirect.
        private static string Route(string path)
        {
            var query = path.IndexOf('?');
            var parts = (query < 0 ? path : path[..query]).Split('/');
            return parts switch
            {
                ["graphql"] => "/graphql",
                ["user"] => "/user",
                ["orgs", _, "teams"] => "/orgs/{org}/teams",
                ["orgs", _, "teams", _, "members"] => "/orgs/{org}/teams/{team}/members",
                ["orgs", _, "teams", _, "memberships", _] => "/orgs/{org}/teams/{team}/memberships/{login}",
                ["repos", _, _, ..] => RepositoryRoute(parts.AsSpan(3)),
                ["repositories", _, ..] => RepositoryRoute(parts.AsSpan(2)),
                _ => "/other",
            };
        }

        private const string Repo = "/repositories/{id}";

        private static string RepositoryRoute(ReadOnlySpan<string> parts) => parts switch
        {
            [] => Repo,
            ["issues", "comments"] => Repo + "/issues/comments",
            ["issues", "comments", _] => Repo + "/issues/comments/{comment}",
            ["issues", "comments", _, "reactions"] => Repo + "/issues/comments/{comment}/reactions",
            ["issues", _, "comments"] => Repo + "/issues/{number}/comments",
            ["issues", _, "labels"] => Repo + "/issues/{number}/labels",
            ["pulls"] => Repo + "/pulls",
            ["pulls", _] => Repo + "/pulls/{number}",
            ["pulls", _, "files"] => Repo + "/pulls/{number}/files",
            ["pulls", _, "reviews"] => Repo + "/pulls/{number}/reviews",
            ["pulls", _, "reviews", _, "comments"] => Repo + "/pulls/{number}/reviews/{review}/comments",
            ["pulls", _, "comments"] => Repo + "/pulls/{number}/comments",
            ["pulls", _, "comments", _, "replies"] => Repo + "/pulls/{number}/comments/{comment}/replies",
            ["pulls", "comments", _, "reactions"] => Repo + "/pulls/comments/{comment}/reactions",
            ["pulls", _, "merge"] => Repo + "/pulls/{number}/merge",
            ["pulls", _, "update-branch"] => Repo + "/pulls/{number}/update-branch",
            ["contents", ..] => Repo + "/contents/{path}",
            ["compare", ..] => Repo + "/compare/{base}...{head}",
            ["commits", _] => Repo + "/commits/{sha}",
            ["commits", _, "check-runs"] => Repo + "/commits/{sha}/check-runs",
            ["commits", _, "status"] => Repo + "/commits/{sha}/status",
            ["commits", _, "statuses"] => Repo + "/commits/{sha}/statuses",
            ["statuses", _] => Repo + "/statuses/{sha}",
            ["branches", .., "protection", "required_status_checks"] => Repo + "/branches/{branch}/protection/required_status_checks",
            ["branches", ..] => Repo + "/branches/{branch}",
            ["rules", "branches", ..] => Repo + "/rules/branches/{branch}",
            ["git", "trees", _] => Repo + "/git/trees/{sha}",
            ["git", "ref", "heads", ..] => Repo + "/git/ref/heads/{branch}",
            ["git", "refs"] => Repo + "/git/refs",
            ["collaborators", _, "permission"] => Repo + "/collaborators/{login}/permission",
            ["code-scanning", "analyses"] => Repo + "/code-scanning/analyses",
            ["code-scanning", "analyses", _] => Repo + "/code-scanning/analyses/{analysis}",
            ["actions", "workflows", _, "runs"] => Repo + "/actions/workflows/{workflow}/runs",
            ["deployments"] => Repo + "/deployments",
            ["deployments", _, "statuses"] => Repo + "/deployments/{deployment}/statuses",
            ["languages"] => Repo + "/languages",
            ["tags"] => Repo + "/tags",
            ["releases"] => Repo + "/releases",
            _ => "/other",
        };
    }

    private static CodeHostException Failure(HttpResponseMessage response, string body, string method, string path)
    {
        var status = (int)response.StatusCode;
        var spent = response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) && remaining.FirstOrDefault() == "0";
        var kind = status switch
        {
            404 => CodeHostFailureKind.NotFound,
            429 => CodeHostFailureKind.RateLimited,
            403 when spent => CodeHostFailureKind.RateLimited,
            401 or 403 => CodeHostFailureKind.Rejected,
            406 => CodeHostFailureKind.TooLarge,
            400 or 422 => CodeHostFailureKind.InvalidRequest,
            _ => CodeHostFailureKind.Unavailable,
        };
        return new CodeHostException(kind, $"GitHub {method} {path}: HTTP {status}: {ErrorText(body)}", status);
    }

    /// <summary>
    /// GitHub's <c>{"message"}</c> or the first 300 characters of the body. GitHub #357: with the <c>errors</c> entries GitHub names
    /// (resource, field, code, message; a 422 on create-review names the comment it objected to), capped at 600 characters.
    /// </summary>
    internal static string ErrorText(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && Text(doc.RootElement, "message") is { } message)
            {
                if (!doc.RootElement.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array)
                    return message;
                var entries = errors.EnumerateArray().Select(ErrorEntry).Where(e => e.Length > 0).ToList();
                if (entries.Count == 0)
                    return message;
                var text = $"{message} ({string.Join("; ", entries)})";
                return text.Length <= 600 ? text : text[..599] + "…";
            }
        }
        catch (JsonException)
        {
        }

        return body.Length <= 300 ? body : body[..300];
    }

    private static string ErrorEntry(JsonElement entry)
    {
        if (entry.ValueKind == JsonValueKind.String)
            return entry.GetString() ?? "";
        if (entry.ValueKind != JsonValueKind.Object)
            return "";
        var where = string.Join(" ", new[] { Text(entry, "resource"), Text(entry, "field") }.Where(p => !string.IsNullOrEmpty(p)));
        var what = string.Join(": ", new[] { Text(entry, "code"), Text(entry, "message") }.Where(p => !string.IsNullOrEmpty(p)));
        return where.Length > 0 && what.Length > 0 ? $"{where} {what}" : where + what;
    }

    /// <summary>The bearer: an installation token when the host signs in as a GitHub App, else its PAT.</summary>
    private async Task AuthorizeAsync(HttpRequestMessage request, CodeHostTarget target, ReviewCodeHost host, CancellationToken ct,
        string? organization = null)
    {
        var token = host.Token;
        if (host.App is { IsConfigured: true })
            token = organization is null
                ? await _appTokens.GetTokenAsync(http, target.HostId, host, ApiRoot(host), target.Repo, ct)
                : await _appTokens.GetOrganizationTokenAsync(http, target.HostId, host, ApiRoot(host), organization, ct);
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static Uri ApiRoot(ReviewCodeHost host) => ApiRoot(host.BaseUrl);

    private ReviewCodeHost Host(CodeHostTarget target)
    {
        if (!settings.Value.Hosts.TryGetValue(target.HostId, out var host) || host.Kind != ReviewHost.GitHub)
            throw new CodeHostException(CodeHostFailureKind.NotConfigured, $"GitHub host '{target.HostId}' is not configured.");
        if (target.Repository is { } repository && ApiRoot(host) != repository.Issuer)
            throw new CodeHostException(CodeHostFailureKind.NotFound, "The configured code host differs from the stored repository issuer.");
        return host;
    }

    /// <summary>
    /// Every write is addressed by the repository identity captured at intake (GH-56 D-3). A target with
    /// none (a run from before 2026-11-29) has only its mutable slug, which may now name another
    /// repository, so the write is refused before any request. Reads may still use the slug.
    /// </summary>
    private static CodeHostTarget RequireCapturedRepository(CodeHostTarget target) =>
        target.Repository is not null
            ? target
            : throw new CodeHostException(CodeHostFailureKind.Rejected,
                $"No repository identity was captured for {target.Repo}; GitHub writes by its name are refused.");

    private static int RequirePr(CodeHostTarget target) =>
        target.PrNumber ?? throw new CodeHostException(CodeHostFailureKind.InvalidRequest, $"A GitHub review of {target.Repo} needs a PR number.");

    /// <summary><c>repos/{owner}/{name}</c>, each segment escaped.</summary>
    private static string RepoPath(CodeHostTarget target)
    {
        if (target.Repository is { } repository)
            return FormattableString.Invariant($"repositories/{repository.Id}");

        var parts = target.Repo.Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0 || p is "." or ".."))
            throw new CodeHostException(CodeHostFailureKind.InvalidRequest, $"'{target.Repo}' is not an owner/name repo.");
        return $"repos/{Uri.EscapeDataString(parts[0])}/{Uri.EscapeDataString(parts[1])}";
    }

    /// <summary>
    /// <c>compare/{base}...{head}</c> with each ref escaped as <see cref="CompareAsync"/> escapes it, slashes kept: a GitHub #95
    /// source range names refs such as <c>release/1.2</c>, and its diff must reach the same path as its comparison.
    /// </summary>
    private static string ComparePath(CodeHostTarget target, CodeHostRange range) =>
        $"{RepoPath(target)}/compare/{EscapeRef(range.SinceSha ?? range.BaseSha)}...{EscapeRef(range.HeadSha)}";

    private static JsonDocument Parse(string body, string what)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub returned a {what} that is not JSON: {ex.Message}");
        }
    }

    /// <summary>A listing must be a JSON array; anything else is an unavailable host.</summary>
    private static JsonDocument ParseArray(string body, string what)
    {
        var doc = Parse(body, what);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
            return doc;
        doc.Dispose();
        throw new CodeHostException(CodeHostFailureKind.Unavailable, $"GitHub returned a {what} that is not a JSON array.");
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTime? Time(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var at)
            ? at.UtcDateTime
            : null;

    private static int Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;

    private static string? CommitSha(JsonElement root, string name) =>
        root.TryGetProperty(name, out var commit) && commit.ValueKind == JsonValueKind.Object ? Text(commit, "sha") : null;

    /// <summary>A ref or path in a URL: each segment escaped, the slashes kept (<c>release/1.0</c>).</summary>
    private static string EscapeRef(string value) => string.Join('/', value.Split('/').Select(Uri.EscapeDataString));
}

/// <summary>
/// ETag-validated response bodies for code host GETs (design 8.4), keyed by host, media type and URL.
/// Bounded: past <see cref="MaxEntries"/> the memory copy starts again, and bodies over <see cref="MaxBodyChars"/>
/// are not kept. GitHub #324: each answer is also kept in the store (namespace <see cref="Namespace"/>, its ETag as the entry's
/// version) while <c>Review:CodeHostCalls:PersistResponses</c> is on, so after a restart, or once the memory copy started again, a
/// read is still a conditional request that the host answers with a cheap <c>304</c>. The store's caps and unread rule bound it.
/// </summary>
public sealed class CodeHostResponseCache(ILocalStore? store = null, IOptions<ReviewCodeHostCallSettings>? settings = null) : IResettableCache
{
    public const int MaxEntries = 512;
    public const int MaxBodyChars = 4_000_000;

    /// <summary>GitHub #324: the store namespace of persisted answers.</summary>
    public const string Namespace = StoreSettings.CodeHost;

    public sealed record Entry(string ETag, string Body);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private bool Persist => store is not null && (settings?.Value.PersistResponses ?? true);

    public Entry? Get(string key) => _entries.TryGetValue(key, out var entry) ? entry : null;

    /// <summary>The memory copy, else (GitHub #324) the stored one, which the memory then keeps.</summary>
    public async Task<Entry?> GetAsync(string key, CancellationToken ct)
    {
        if (Get(key) is { } entry)
            return entry;
        if (!Persist)
            return null;
        try
        {
            if (await store!.GetAsync(Namespace, key, ct) is { Info.Version: { Length: > 0 } etag } stored)
            {
                entry = new Entry(etag, System.Text.Encoding.UTF8.GetString(stored.Value));
                Keep(key, entry);
                return entry;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // An unreadable store is a miss: the read goes to the host unconditionally.
        }

        return null;
    }

    public void Set(string key, string etag, string body)
    {
        if (body.Length > MaxBodyChars)
        {
            _entries.TryRemove(key, out _);
            return;
        }

        Keep(key, new Entry(etag, body));
    }

    /// <summary><see cref="Set"/>, and (GitHub #324) the store's copy.</summary>
    public async Task SetAsync(string key, string etag, string body, CancellationToken ct)
    {
        Set(key, etag, body);
        if (!Persist || body.Length > MaxBodyChars)
            return;
        try
        {
            await store!.PutAsync(Namespace, key, System.Text.Encoding.UTF8.GetBytes(body), new LocalStorePut(Version: etag), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The memory copy still serves this process.
        }
    }

    private void Keep(string key, Entry entry)
    {
        if (_entries.Count >= MaxEntries && !_entries.ContainsKey(key))
            _entries.Clear();
        _entries[key] = entry;
    }

    private readonly ConcurrentDictionary<string, (string Value, DateTimeOffset Until)> _memos = new(StringComparer.Ordinal);

    /// <summary>
    /// GitHub #324: a remembered fact about the host (a branch protection the token cannot read, GitHub #306) until its time runs out;
    /// kept in the store too, so a restart does not ask again. Null when none is remembered.
    /// </summary>
    public async Task<string?> RecallAsync(string key, DateTimeOffset now, CancellationToken ct)
    {
        if (_memos.TryGetValue(key, out var memo))
        {
            if (memo.Until > now)
                return memo.Value;
            _memos.TryRemove(key, out _);
        }

        if (store is null)
            return null;
        try
        {
            if (await store.GetAsync(Namespace, "memo|" + key, ct) is { Info.Expires: { } until } stored && until > now)
            {
                var value = System.Text.Encoding.UTF8.GetString(stored.Value);
                _memos[key] = (value, until);
                return value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
        }

        return null;
    }

    public async Task RememberAsync(string key, string value, TimeSpan duration, DateTimeOffset now, CancellationToken ct)
    {
        if (duration <= TimeSpan.Zero)
            return;
        _memos[key] = (value, now + duration);
        if (store is null)
            return;
        try
        {
            await store.PutAsync(Namespace, "memo|" + key, System.Text.Encoding.UTF8.GetBytes(value), new LocalStorePut(Ttl: duration), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Clear()
    {
        _entries.Clear();
        _memos.Clear();
        store?.DeleteNamespace(Namespace);
    }
}

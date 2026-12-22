using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review;

/// <summary>An adapter and the target it serves.</summary>
public sealed record CodeHostBinding(ICodeHost Host, CodeHostTarget Target);

/// <summary>
/// Resolves a subject to its code host through <c>Review:CodeHosts</c> (design 8): the repo's row
/// names a host id (absent: <c>github</c>, or <c>local</c> for a row with a path), the host's kind
/// must match the subject's, and the first adapter that serves that kind takes it.
/// </summary>
public sealed class CodeHostRouter(IEnumerable<ICodeHost> hosts, IOptions<ReviewCodeHostSettings> settings,
    IServiceScopeFactory? scopes = null, IOptions<ReviewKafkaEventSettings>? events = null)
{
    private readonly IReadOnlyList<ICodeHost> _hosts = hosts.ToList();

    public CodeHostBinding Resolve(ReviewHost kind, string repo, int? prNumber, string? baseRef, string? headRef)
    {
        var options = settings.Value;
        var row = options.FindRepo(repo);
        var hostId = row?.Host is { Length: > 0 } named
            ? named
            : kind == ReviewHost.Local ? ReviewCodeHostSettings.DefaultLocalHostId : ReviewCodeHostSettings.DefaultGitHubHostId;
        if (!options.Hosts.TryGetValue(hostId, out var host))
            throw new CodeHostException(CodeHostFailureKind.NotConfigured, $"Code host '{hostId}' for {repo} is not configured (Review:CodeHosts:Hosts).");
        if (host.Kind != kind)
            throw new CodeHostException(CodeHostFailureKind.InvalidRequest, $"{repo} is configured on the {host.Kind} host '{hostId}', not on {kind}.");
        if (kind == ReviewHost.Local && string.IsNullOrWhiteSpace(row?.LocalPath))
            throw new CodeHostException(CodeHostFailureKind.NotConfigured, $"No local path is configured for {repo} (Review:CodeHosts:Repos).");

        var adapter = _hosts.FirstOrDefault(h => h.Serves(kind))
            ?? throw new CodeHostException(CodeHostFailureKind.NotConfigured, $"No code host adapter serves {kind}.");
        return new CodeHostBinding(adapter, new CodeHostTarget(hostId, kind, repo, prNumber, row?.LocalPath, baseRef, headRef));
    }

    /// <summary>
    /// GitHub #253: the binding a related repo (a first-party package's source) is read through: on <paramref name="hostId"/> when
    /// given, else on the host its <c>Review:CodeHosts:Repos</c> row names, else on the reviewed repo's host, except that a reviewed
    /// repo on a local host (an eval's pinned commit pair) reads it on <c>github</c>: a local host has no credential for another repo.
    /// The reviewed host keeps its own adapter (a dry run's recorder included). A host that is not configured throws
    /// <see cref="CodeHostException"/>.
    /// </summary>
    public CodeHostBinding ResolveRelatedRepo(string repo, string? hostId, CodeHostBinding reviewed)
    {
        var options = settings.Value;
        var row = options.FindRepo(repo);
        var id = !string.IsNullOrWhiteSpace(hostId) ? hostId.Trim()
            : row?.Host is { Length: > 0 } rowHost ? rowHost
            : reviewed.Target.Kind != ReviewHost.Local ? reviewed.Target.HostId
            : ReviewCodeHostSettings.DefaultGitHubHostId;
        var localPath = row?.LocalPath is { Length: > 0 } path ? path : null;
        if (string.Equals(id, reviewed.Target.HostId, StringComparison.OrdinalIgnoreCase))
            return reviewed with
            {
                Target = reviewed.Target with
                {
                    Repo = repo, PrNumber = null, HeadRef = null, BaseRef = null, Repository = null,
                    LocalPath = reviewed.Target.Kind == ReviewHost.Local ? localPath : null,
                },
            };
        if (!options.Hosts.TryGetValue(id, out var host))
            throw new CodeHostException(CodeHostFailureKind.NotConfigured, $"Code host '{id}' for {repo} is not configured (Review:CodeHosts:Hosts).");
        if (host.Kind == ReviewHost.Local && localPath is null)
            throw new CodeHostException(CodeHostFailureKind.NotConfigured, $"No local path is configured for {repo} (Review:CodeHosts:Repos).");
        var adapter = _hosts.FirstOrDefault(h => h.Serves(host.Kind))
            ?? throw new CodeHostException(CodeHostFailureKind.NotConfigured, $"No code host adapter serves {host.Kind}.");
        return new CodeHostBinding(adapter, new CodeHostTarget(id, host.Kind, repo, null, host.Kind == ReviewHost.Local ? localPath : null));
    }

    /// <summary>
    /// GitHub #204 (owner steer 2026-12-08): why no configured code host (<c>Review:CodeHosts:Hosts</c>) can open a pull request (no adapter
    /// that serves its kind has <see cref="CodeHostCapabilities.CanOpenPullRequests"/>); null when one can.
    /// </summary>
    public string? PullRequestProblem()
    {
        var kinds = settings.Value.Hosts.Values.Select(h => h.Kind).Distinct().ToList();
        if (kinds.Count == 0)
            return "no code host is configured (Review:CodeHosts:Hosts)";
        return kinds.Any(kind => _hosts.Any(h => h.Serves(kind) && h.Capabilities.CanOpenPullRequests))
            ? null
            : $"no configured code host ({string.Join(", ", kinds)}) can open pull requests";
    }

    /// <summary>
    /// A stored subject. A local subject keeps the refs it was asked for (a branch can move); a
    /// GitHub subject is found by its PR number.
    /// </summary>
    public CodeHostBinding Resolve(ReviewSubject subject)
    {
        var binding = Resolve(subject.Host, subject.Repo, subject.PrNumber, Blank(subject.BaseRef), Blank(subject.HeadRef));
        return binding with { Target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(subject.ProviderRepositoryKey) } };
    }

    internal CodeHostBinding AuditWrites(CodeHostBinding binding, Guid? runId = null, string? headSha = null,
        CodeHostFindingWrite? finding = null, Guid? statusKey = null)
    {
        if (scopes is null || events?.Value.Enabled != true)
            return binding;

        return binding with { Host = new ReviewAuditedCodeHost(binding.Host, headSha, BeginAsync, FinishAsync, finding, statusKey) };

        async Task BeginAsync(CodeHostWriteIntent intent, CancellationToken ct)
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IReviewOutboxDispatcher>().RecordHostIntentAsync(runId, intent, ct);
        }

        async Task FinishAsync(CodeHostWriteIntent intent, object data)
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IReviewOutboxDispatcher>().RecordHostOutcomeAsync(runId, intent, data, CancellationToken.None);
        }
    }

    internal Task<CodeHostWriteEvidence?> FindWriteAsync(CodeHostWriteIntent intent, CancellationToken ct)
    {
        var binding = Resolve(intent.Host, intent.Repo, intent.Pr, null, null);
        if (binding.Target.HostId != intent.HostId)
            return Task.FromResult<CodeHostWriteEvidence?>(null);
        var target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(intent.RepositoryKey) };
        return binding.Host.FindWriteAsync(target, intent, ct);
    }

    /// <summary>A code host failure as the API reports it to a caller.</summary>
    public static HttpException ToHttp(CodeHostException ex) => ex.Kind switch
    {
        CodeHostFailureKind.NotConfigured or CodeHostFailureKind.InvalidRequest => new ValidationException("repo", ex.Message),
        CodeHostFailureKind.NotFound => new NotFoundException("Code host subject", "", ex.Message),
        CodeHostFailureKind.Rejected => new ServiceUnavailableException(ex.Message, "review_code_host_rejected", ex),
        CodeHostFailureKind.RateLimited => new ServiceUnavailableException(ex.Message, "review_code_host_rate_limited", ex),
        CodeHostFailureKind.TooLarge => new ServiceUnavailableException(ex.Message, "review_code_host_too_large", ex),
        _ => new ServiceUnavailableException(ex.Message, "review_code_host_unavailable", ex),
    };

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

using System.Diagnostics;
using System.Security.Claims;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>A GitHub user who completed the sign-in redirect.</summary>
public sealed record GitHubSignInUser(long Id, string Login, string? Name, Uri Issuer);

public sealed record ReviewRepositoryPermission(CodeHostRepositoryIdentity Repository, string Permission);

/// <summary>GitHub's user authorization (the OAuth web flow), for sign-in (<c>Review:Auth</c>).</summary>
public interface IGitHubSignIn
{
    /// <summary>Where the browser goes to sign in: GitHub's authorize page for this client, with the state and the callback.</summary>
    Uri AuthorizeUrl(string state, string redirectUri);

    /// <summary>Trades the callback's code for a user access token. Throws <see cref="GitHubSignInException"/>.</summary>
    Task<string> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct);

    /// <summary>The signed-in user (<c>GET /user</c>). Throws <see cref="GitHubSignInException"/>.</summary>
    Task<GitHubSignInUser> GetUserAsync(string accessToken, CancellationToken ct);
}

/// <summary>A GitHub sign-in step that failed; the message is safe to show (it never carries a token or the secret).</summary>
public sealed class GitHubSignInException(string message) : Exception(message);

/// <summary>A person's access to one reviewed repo, as the code host reports it.</summary>
public interface IReviewRepoAccess
{
    /// <summary>Returns an issuer-bound permission when the code host can prove it.</summary>
    Task<ReviewRepositoryPermission?> GetPermissionAsync(string repo, GitHubSignInUser user, CancellationToken ct);

    /// <summary>GitHub #96: a header-named viewer's permission by login, through the instance's token; null when unknown.</summary>
    Task<string?> GetLoginPermissionAsync(string repo, string login, CancellationToken ct) => Task.FromResult<string?>(null);

    Task<string?> GetLoginPermissionAsync(string repo, string repositoryKey, string login, CancellationToken ct) =>
        Task.FromResult<string?>(null);
}

/// <summary>Whether a person may sign in, and the repos they may decide gates on.</summary>
/// <param name="AllRepos">True for an allowed login, or when repo access is not checked.</param>
public sealed record ReviewSignInDecision(bool Allowed, bool AllRepos, IReadOnlyList<string> RepositoryKeys, IReadOnlyList<string>? WritableRepositoryKeys = null);

/// <summary>
/// Who may sign in (<c>Review:Auth</c>): a login in <c>AllowedLogins</c> decides on every repo; anyone else
/// needs <c>RequiredRepoPermission</c> on at least one reviewed repo, and decides on those repos only. The
/// reviewed repos are the configured ones (polling, reviewers, code host rows) and every GitHub repo with
/// a review run. Repo access is read here, once, and carried in the session.
/// </summary>
public sealed class ReviewSignInService(
    IOptions<ReviewSettings> settings,
    IOptions<ReviewPollingSettings> polling,
    IOptions<ReviewAgentSettings> agents,
    IOptions<ReviewCodeHostSettings> hosts,
    AppDbContext db,
    IReviewRepoAccess access,
    ILogger<ReviewSignInService> logger, IReviewTriggerStore? triggerStore = null)
{
    /// <summary>At most this many repos are checked for one sign-in.</summary>
    public const int MaxReposChecked = 100;

    private static readonly TimeSpan RefusalDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PermissionBudget = RefusalDelay - TimeSpan.FromSeconds(1);

    private async Task<IReadOnlyList<string>> ReviewedReposAsync(CancellationToken ct)
    {
        var configured = polling.Value.Repos.Select(r => r.Repo)
            .Concat(agents.Value.Repos.Select(r => r.Repo))
            .Concat(hosts.Value.Repos.Where(r => string.IsNullOrWhiteSpace(r.LocalPath)).Select(r => r.Repo));
        var reviewed = await db.ReviewSubjects.AsNoTracking().Where(s => s.Host == ReviewHost.GitHub).Select(s => s.Repo).Distinct().ToListAsync(ct);
        var triggerRepos = triggerStore is null ? [] : await triggerStore.RepositoriesAsync(ct);
        return configured.Concat(reviewed).Concat(triggerRepos.Where(r => r.Host == ReviewHost.GitHub).Select(r => r.FullName))
            .Select(r => r?.Trim() ?? "")
            .Where(r => r.Split('/') is [{ Length: > 0 }, { Length: > 0 }])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<ReviewSignInDecision> DecideAsync(GitHubSignInUser user, CancellationToken ct)
    {
        var auth = settings.Value.Auth;
        if (auth.IsAllowedLogin(user.Login) || !auth.ChecksRepoAccess)
            return new ReviewSignInDecision(true, true, []);

        var started = Stopwatch.GetTimestamp();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(PermissionBudget);
        var required = ReviewAuthSettings.Rank(auth.RequiredRepoPermission);
        IReadOnlyList<string> repos = [];
        var granted = new HashSet<string>(StringComparer.Ordinal);
        var writable = new HashSet<string>(StringComparer.Ordinal);
        var failures = 0;
        try
        {
            repos = await ReviewedReposAsync(budget.Token);
            foreach (var repo in repos.Take(MaxReposChecked))
            {
                budget.Token.ThrowIfCancellationRequested();
                try
                {
                    var permission = await access.GetPermissionAsync(repo, user, budget.Token);
                    if (permission is not null && permission.Repository.Issuer == user.Issuer
                        && permission.Repository.Id > 0 && ReviewAuthSettings.Rank(permission.Permission) >= required)
                        granted.Add(permission.Repository.Key);
                    if (permission is not null && permission.Repository.Issuer == user.Issuer && permission.Repository.Id > 0
                        && ReviewAuthSettings.Rank(permission.Permission) >= ReviewAuthSettings.Rank("write"))
                        writable.Add(permission.Repository.Key);
                }
                catch (CodeHostException ex)
                {
                    failures++;
                    logger.LogWarning("Sign-in: {Repo} did not report @{Login}'s access: {Reason}", repo, user.Login, ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Sign-in: repository permission checks reached the time limit for @{Login}", user.Login);
        }

        if (granted.Count > 0)
            return new ReviewSignInDecision(true, false, granted.ToArray(), writable.ToArray());

        logger.LogWarning("Sign-in refused for @{Login}: no {Permission} grant across {RepositoryCount} reviewed repositories ({Repositories}); {Failures} provider failures",
            user.Login, auth.RequiredRepoPermission, repos.Count, string.Join(", ", repos.Take(MaxReposChecked)), failures);

        // A fast empty catalog and slow permission checks share one refusal deadline.
        var remaining = RefusalDelay - Stopwatch.GetElapsedTime(started);
        if (remaining > TimeSpan.Zero)
            await Task.Delay(remaining, ct);
        return new ReviewSignInDecision(false, false, []);
    }

    /// <summary>The session principal: the login as the name, the display name, and the repos the person may decide on.</summary>
    public static ClaimsPrincipal Principal(GitHubSignInUser user, ReviewSignInDecision decision)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, user.Login),
            new(ReviewViewer.IssuerClaim, user.Issuer.AbsoluteUri),
        };
        if (!string.IsNullOrWhiteSpace(user.Name))
            claims.Add(new Claim(ReviewViewer.DisplayNameClaim, user.Name.Trim()));
        if (decision.AllRepos)
            claims.Add(new Claim(ReviewViewer.AllReposClaim, "true"));
        claims.AddRange(decision.RepositoryKeys.Select(key => new Claim(ReviewViewer.RepoClaim, key)));
        claims.AddRange((decision.WritableRepositoryKeys ?? []).Select(key => new Claim(ReviewViewer.WritableRepoClaim, key)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, ReviewViewer.AuthScheme, ClaimTypes.Name, ClaimTypes.Role));
    }
}

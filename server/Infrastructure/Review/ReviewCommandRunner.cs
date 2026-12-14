using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>
/// CARD-2424 (D-3, D-7, D-8, D-11): runs a command node. It requires the script launcher (<see cref="IReviewCommandProcess"/>,
/// registered with <c>Review:ScriptExtensionsEnabled</c>), refuses <c>Review:CommandIsolation</c> <c>none</c> and a timeout
/// setting outside 1 to 30 seconds before any checkout, cuts a detached worktree of the pinned head through
/// <see cref="IReviewCheckout"/> (the mirror under <c>Review:Agents:MirrorRoot</c>), and removes it afterwards. It takes no
/// git credential: the fetch credential stays in the checkout's own git process.
/// </summary>
public sealed class ReviewCommandRunner(
    IReviewCheckout checkout,
    IOptionsMonitor<ReviewCommandSettings> settings,
    IOptions<ReviewAgentSettings> agents,
    IReviewCommandProcess? process = null) : IReviewCommandRunner
{
    /// <summary>Removal runs even when the call was cancelled, within this budget.</summary>
    private static readonly TimeSpan CleanupBudget = TimeSpan.FromSeconds(30);

    public async Task<ReviewCommandResult> RunAsync(ReviewCommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        // D-3: no script backend, no checkout.
        if (process is null)
            return new("script-extensions-disabled");

        var current = settings.CurrentValue;
        // D-8: the node cannot choose a mode, and none is refused before any checkout (the launcher refuses it again).
        if (current.CommandIsolation is "none")
            return new("isolation-unavailable", Isolation: "none");
        if (current.CommandIsolation is not ("sandbox" or "job-limits"))
            return new("invalid-configuration");
        // D-5: the setting is refused, never clamped, even when the node carries its own timeout.
        if (current.CommandTimeoutSeconds is < ReviewCommandSettings.MinTimeoutSeconds or > ReviewCommandSettings.MaxTimeoutSeconds)
            return new("invalid-configuration");
        var seconds = request.TimeoutSeconds ?? current.CommandTimeoutSeconds;
        if (seconds is < ReviewCommandSettings.MinTimeoutSeconds or > ReviewCommandSettings.MaxTimeoutSeconds)
            return new("invalid-configuration");

        var options = agents.Value;
        var repoPath = RepoPath(request, options);
        if (repoPath is null)
            return new("checkout-unavailable");

        // D-7: the same detached-worktree path the one-shot reviewers use; a GitHub PR fetches refs/pull/<n>/head when the
        // commit is missing. The remote names the repository only; the credential stays inside GitReviewCheckout.
        var remote = request.Host == ReviewHost.GitHub
            ? new ReviewCheckoutRemote(request.Repo, CreateMirror: repoPath == CliReviewAgentRunner.MirrorPath(options.MirrorRoot, request.Repo))
            : null;
        var directory = Path.Combine(Path.GetTempPath(), "antiphon-command-" + Guid.NewGuid().ToString("N"));
        try
        {
            try
            {
                await checkout.AddAsync(repoPath, remote, request.Host == ReviewHost.GitHub ? request.PrNumber : null, request.HeadSha,
                    directory, ct);
            }
            catch (Exception ex) when (ex is ReviewAgentRunnerException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                ct.ThrowIfCancellationRequested();
                return new("checkout-failed");
            }

            return await process.RunCommandAsync(
                new(request.Executable, request.Arguments, directory, current.CommandIsolation, seconds, request.AcceptExit), ct);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                using var cleanup = new CancellationTokenSource(CleanupBudget);
                await checkout.RemoveAsync(repoPath, directory, cleanup.Token);
            }
        }
    }

    /// <summary>
    /// The repository to cut the worktree from, as <see cref="CliReviewAgentRunner.RepoPath"/> chooses it: the repo row's
    /// <c>LocalPath</c>, else a local-git subject's own path, else a GitHub repo's mirror under <c>MirrorRoot</c>, else none.
    /// </summary>
    private static string? RepoPath(ReviewCommandRequest request, ReviewAgentSettings options) =>
        options.FindRepo(request.Repo)?.LocalPath is { Length: > 0 } configured ? configured
        : request.Host == ReviewHost.Local && !string.IsNullOrWhiteSpace(request.LocalPath) ? request.LocalPath
        : request.Host == ReviewHost.GitHub ? CliReviewAgentRunner.MirrorPath(options.MirrorRoot, request.Repo)
        : null;
}

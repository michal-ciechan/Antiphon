using System.Collections.Concurrent;
using System.Threading.Channels;
using Antiphon.RepoCommands;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>GitHub #257: a repo's default branch head and its <c>.antiphon/commands.yaml</c> there (empty when the file is absent).</summary>
public sealed record RepoCommandsAtHead(string? Branch, string? Sha, RepoCommandsFile File, string? Error)
{
    public static RepoCommandsAtHead Unreadable(string error) => new(null, null, RepoCommandsFile.Empty, error);
}

/// <summary>GitHub #257: where a Command schedule's commands come from: the repo's default branch head, read through the code host.</summary>
public interface IRepoCommandCatalog
{
    Task<RepoCommandsAtHead> AtHeadAsync(ReviewHost host, string repo, CancellationToken ct);
}

/// <summary>GitHub #257: reads the default branch head and the commands file at it as screens.yaml is read (#241).</summary>
public sealed class CodeHostRepoCommandCatalog(CodeHostRouter router, ILogger<CodeHostRepoCommandCatalog> logger) : IRepoCommandCatalog
{
    public async Task<RepoCommandsAtHead> AtHeadAsync(ReviewHost host, string repo, CancellationToken ct)
    {
        try
        {
            var binding = router.Resolve(host, repo, null, null, null);
            if (!binding.Host.Capabilities.CanReadFiles)
                return RepoCommandsAtHead.Unreadable($"the {host} code host cannot read files of {repo}");
            var branches = await binding.Host.ReadTemplateEvidenceAsync(binding.Target, CodeHostTemplateEvidence.DefaultBranch, "", ct);
            if (branches is not { Count: > 0 })
                return RepoCommandsAtHead.Unreadable($"{repo} has no default branch Antiphon can read");
            var branch = branches[0];
            var head = (await binding.Host.GetBranchStateAsync(binding.Target, branch, branch, ct)).BaseTipSha;
            if (string.IsNullOrWhiteSpace(head))
                return RepoCommandsAtHead.Unreadable($"the head of {repo} {branch} could not be read");
            var text = await binding.Host.ReadFileAsync(binding.Target, head, RepoCommandsFile.FilePath, ct);
            return new RepoCommandsAtHead(branch, head, RepoCommandsFile.Parse(text?.Replace("\r\n", "\n", StringComparison.Ordinal)), null);
        }
        catch (Exception ex) when (ex is CodeHostException or HttpException or InvalidOperationException)
        {
            logger.LogDebug(ex, "The commands of {Repo} could not be read", repo);
            return RepoCommandsAtHead.Unreadable($"{repo} could not be read ({ex.Message})");
        }
    }
}

/// <summary>
/// GitHub #257: a machine that may run a repo command: <c>server</c> or a runner. <see cref="OptedIn"/> is the server's
/// <c>Schedules:CommandsOnServer</c> or a runner's <c>scheduledCommandsV1</c>; <see cref="Repos"/> the repos a runner allows (null:
/// any, for the server).
/// </summary>
public sealed record RepoCommandTarget(string Where, string? Os, IReadOnlyList<string> Tags, bool OptedIn, bool Connected, IReadOnlyList<string>? Repos)
{
    public bool IsServer => Where == ScheduledCommandRequest.Server;

    public bool Allows(string repo) => Repos is null || Repos.Contains(repo, StringComparer.OrdinalIgnoreCase);
}

/// <summary>GitHub #257: where a started command is: still running, finished, or lost (the runner no longer knows it).</summary>
public sealed record RepoCommandProgress(bool Running, RepoCommandRun? Run);

/// <summary>
/// GitHub #257: the machines that run Command schedules' commands, and how a command is run on each. Tests use a fake: nothing real is
/// ever run by a test.
/// </summary>
public interface IRepoCommandHosts
{
    IReadOnlyList<string> KnownRunnerIds { get; }

    /// <summary>The server (<c>server</c>) or a runner; null for a runner id nobody knows.</summary>
    Task<RepoCommandTarget?> DescribeAsync(string where, CancellationToken ct);

    /// <summary>Starts the command; the run is then followed with <see cref="ProgressAsync"/>. A run that cannot start comes back finished.</summary>
    Task<RepoCommandProgress> StartAsync(RepoCommandTarget target, Guid runId, string repo, string sha, string name, CancellationToken ct);

    Task<RepoCommandProgress> ProgressAsync(RepoCommandTarget target, Guid runId, string repo, string sha, string name, CancellationToken ct);
}

/// <summary>
/// GitHub #257: the server runs a command itself (in a scratch worktree of the project's checkout, as the deployer runs a deploy
/// command, #239) or asks a runner over phone-home (<see cref="PhoneHomeOperation.RunRepoCommand"/>, then
/// <see cref="PhoneHomeOperation.RepoCommandStatus"/>): the runner reads and runs the command from its own checkout. GitHub #256: the
/// direct-mode desktop runner takes the same requests over loopback HTTP (<see cref="IDirectRepoCommandClient"/>).
/// </summary>
public sealed class RepoCommandHosts(
    ISessionRunnerDirectory runners,
    IServiceScopeFactory scopes,
    IOptions<ScheduleSettings> settings,
    IScratchFolders folders,
    ILogger<RepoCommandHosts> logger) : IRepoCommandHosts
{
    private readonly ConcurrentDictionary<Guid, Task<RepoCommandRun>> _serverRuns = new();

    public IReadOnlyList<string> KnownRunnerIds => runners.KnownRunnerIds;

    public async Task<RepoCommandTarget?> DescribeAsync(string where, CancellationToken ct)
    {
        if (where == ScheduledCommandRequest.Server)
            return new RepoCommandTarget(where, RepoCommandPlatform.Current, settings.Value.CommandServerTags, settings.Value.CommandsOnServer, true, null);
        if (!runners.KnownRunnerIds.Contains(where, StringComparer.Ordinal))
            return null;
        var described = await runners.DescribeAsync(where, ct);
        var capabilities = described?.Capabilities;
        var tags = (capabilities?.Features ?? []).Concat(capabilities?.SessionBackends ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new RepoCommandTarget(where, RepoCommandPlatform.Normalize(capabilities?.Platform ?? described?.Platform), tags,
            capabilities?.Features?.Contains(RunnerCapabilityFeatures.ScheduledCommandsV1, StringComparer.Ordinal) == true,
            described?.Available == true, capabilities?.ScheduledCommandRepos ?? []);
    }

    public async Task<RepoCommandProgress> StartAsync(RepoCommandTarget target, Guid runId, string repo, string sha, string name, CancellationToken ct)
    {
        if (target.IsServer)
        {
            string? checkout;
            await using (var scope = scopes.CreateAsyncScope())
                checkout = await scope.ServiceProvider.GetRequiredService<IChangeStore>().LocalRepositoryPathAsync(repo, ct);
            if (checkout is null)
                return Done(RepoCommandRun.NotRun(repo, sha, name, target.Where,
                    $"No project has a local checkout of {repo}: add it as a project so the server can run its commands."));
            var scratch = string.IsNullOrWhiteSpace(settings.Value.CommandScratchRoot)
                ? Path.Combine(Path.GetTempPath(), "antiphon-commands")
                : settings.Value.CommandScratchRoot!;
            var job = new RepoCommandJob(repo, sha, name, target.Where, checkout, scratch, target.Tags);
            // The run belongs to the process, not to the request that started it.
            _serverRuns[runId] = Task.Run(() => RepoCommandExecutor.RunAsync(job, MakeScratch, CancellationToken.None), CancellationToken.None);
            return new RepoCommandProgress(true, null);
        }

        var request = new PhoneHomeRunRepoCommandRequest(runId, repo, sha, name);
        var started = runners.Resolve(target.Where) switch
        {
            IPhoneHomeRunnerClient phoneHome => await phoneHome.RunRepoCommandAsync(request, ct),
            IDirectRepoCommandClient direct => await direct.RunRepoCommandAsync(request, ct),
            _ => RunnerCannotRun(runId, target.Where),
        };
        return started is null
            ? Done(RepoCommandRun.NotRun(repo, sha, name, target.Where, $"Runner '{target.Where}' did not start the command (not connected, or it has not opted in)."))
            : FromStatus(started, repo, sha, name, target.Where);
    }

    private Func<string?> MakeScratch(string folder)
    {
        folders.Make(folder);
        return () =>
        {
            var left = folders.Delete(folder);
            if (left is not null)
                logger.LogWarning("The checkout of a command is still there: {Reason}", left);
            return left;
        };
    }

    public async Task<RepoCommandProgress> ProgressAsync(RepoCommandTarget target, Guid runId, string repo, string sha, string name, CancellationToken ct)
    {
        if (target.IsServer)
        {
            if (!_serverRuns.TryGetValue(runId, out var run))
                return Done(RepoCommandRun.NotRun(repo, sha, name, target.Where, "The server no longer knows this run (it restarted)."));
            if (!run.IsCompleted)
                return new RepoCommandProgress(true, null);
            _serverRuns.TryRemove(runId, out _);
            try
            {
                return Done(await run);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Command {Name} of {Repo} failed on the server", name, repo);
                return Done(RepoCommandRun.NotRun(repo, sha, name, target.Where, $"The run failed: {ex.Message}"));
            }
        }

        try
        {
            var request = new PhoneHomeRepoCommandStatusRequest(runId);
            var status = runners.Resolve(target.Where) switch
            {
                IPhoneHomeRunnerClient phoneHome => await phoneHome.RepoCommandStatusAsync(request, ct),
                IDirectRepoCommandClient direct => await direct.RepoCommandStatusAsync(request, ct),
                _ => RunnerCannotRun(runId, target.Where),
            };
            return status is null
                ? new RepoCommandProgress(true, null) // not connected now: ask again on the next poll
                : FromStatus(status, repo, sha, name, target.Where);
        }
        catch (ServiceUnavailableException)
        {
            return new RepoCommandProgress(true, null);
        }
    }

    private static RepoCommandProgress Done(RepoCommandRun run) => new(false, run);

    private static PhoneHomeRepoCommandStatus RunnerCannotRun(Guid runId, string where) =>
        new(runId, PhoneHomeRepoCommandStatus.Done, Error: $"Runner '{where}' has no way to run commands (neither phone-home nor the direct desktop runner).");

    internal static RepoCommandProgress FromStatus(PhoneHomeRepoCommandStatus status, string repo, string sha, string name, string where) => status.State switch
    {
        PhoneHomeRepoCommandStatus.Running => new RepoCommandProgress(true, null),
        PhoneHomeRepoCommandStatus.Done => Done(new RepoCommandRun(repo, sha, name, where, status.ExitCode, status.TimedOut, status.Error, status.DurationMs,
            status.LogTail, status.LastLine, status.TimedOut || status.Error is not null ? null : RepoCommandReport.TryParse(status.LastLine), status.Display)),
        _ => Done(RepoCommandRun.NotRun(repo, sha, name, where, $"Runner '{where}' no longer knows this run (it restarted, or the result expired).")),
    };
}

/// <summary>GitHub #257: one started command a fire is waiting on.</summary>
public sealed record ScheduleCommandJob(Guid ScheduleId, int FireNumber, Guid RunId, string Repo, string Sha, string Name, string Where, DateTime StartedAt, TimeSpan Limit);

/// <summary>
/// GitHub #257: the hand-off between a Command fire and the worker that follows the run (<c>ScheduleCommandHostedService</c>), so the
/// schedule fire worker never waits on a command. In memory: a server restart fails the fires it held (the worker does that at start).
/// </summary>
public sealed class ScheduleCommandQueue
{
    private readonly Channel<ScheduleCommandJob> _channel = Channel.CreateUnbounded<ScheduleCommandJob>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });

    public bool TryEnqueue(ScheduleCommandJob job) => _channel.Writer.TryWrite(job);

    public IAsyncEnumerable<ScheduleCommandJob> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);

    public int PendingCount => _channel.Reader.Count;
}

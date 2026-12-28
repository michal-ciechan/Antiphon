using System.Text.RegularExpressions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-1450 (CARD-1432 F-5): the maintenance ref sweep uses the S2 retained-operation rule
/// and runs its update-ref batch under the child journal.</summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class RepositoryMaintenanceTests
{
    /// <summary>An unprotected terminal task keeps the recovery pins of its latest operation and of
    /// every Refused operation. A protected terminal task loses only observations. A missing task's
    /// refs go. A task that is not terminal, another namespace, and refs/heads stay.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task C1450_sweep_keeps_latest_and_refused_operation_pins()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        var open = SeedTask(db, Guid.NewGuid(), AgentTaskStatus.Queued, fixture.Repository);
        var terminal = SeedTask(db, fixture.TaskId, AgentTaskStatus.Succeeded, fixture.Repository);
        var protectedTask = SeedTask(db, Guid.NewGuid(), AgentTaskStatus.Succeeded, fixture.Repository);
        var missing = Guid.NewGuid();
        var refused = Landing(terminal.Id, LandPhase.Refused, active: false);
        refused.CreatedAt = now.AddMinutes(-30);
        var superseded = Landing(terminal.Id, LandPhase.Complete, active: false);
        superseded.CreatedAt = now.AddMinutes(-20);
        var latest = Landing(terminal.Id, LandPhase.Complete);
        latest.CreatedAt = now;
        db.AgentTaskLandings.AddRange(refused, superseded, latest);
        db.AgentTaskSyncDebts.Add(Debt(protectedTask.Id, AgentTaskSyncDebtState.Pending));
        await db.SaveChangesAsync();
        terminal.ActiveLandingId = latest.Id;
        await db.SaveChangesAsync();

        string Prefix(Guid taskId, Guid operation) => $"refs/antiphon/land/{taskId:N}/{operation:N}/";
        var latestPrefix = Prefix(terminal.Id, latest.Id);
        var refusedPrefix = Prefix(terminal.Id, refused.Id);
        var protectedOp = Guid.NewGuid();
        string[] kept =
        [
            latestPrefix + "source", latestPrefix + "target-before", latestPrefix + "prepared",
            refusedPrefix + "source", refusedPrefix + "target-before", refusedPrefix + "prepared",
            Prefix(protectedTask.Id, protectedOp) + "source",
            Prefix(protectedTask.Id, protectedOp) + "target-before",
            Prefix(protectedTask.Id, protectedOp) + "prepared",
            $"refs/antiphon/progress/{protectedTask.Id:N}/settlement-sync",
            $"refs/antiphon/land/{open.Id:N}/{Guid.NewGuid():N}/source",
            $"refs/antiphon/land/{open.Id:N}/{Guid.NewGuid():N}/remote-observed/{Guid.NewGuid():N}",
            $"refs/antiphon/progress/{open.Id:N}/baseline-1",
            $"refs/antiphon/retirement/{Guid.NewGuid():N}/source",
            "refs/heads/feat/c1450-keep",
        ];
        string[] dropped =
        [
            latestPrefix + "remote-observed/" + Guid.NewGuid().ToString("N"),
            refusedPrefix + "cleanup-observed/" + Guid.NewGuid().ToString("N"),
            Prefix(terminal.Id, superseded.Id) + "source",
            $"refs/antiphon/land/{terminal.Id:N}/{Guid.NewGuid():N}/adopt/source",
            $"refs/antiphon/land/{terminal.Id:N}/{Guid.NewGuid():N}/mirror-observed",
            $"refs/antiphon/progress/{terminal.Id:N}/settlement-sync",
            $"refs/antiphon/progress/{terminal.Id:N}/baseline-1",
            Prefix(protectedTask.Id, protectedOp) + "remote-observed/" + Guid.NewGuid().ToString("N"),
            $"refs/antiphon/land/{missing:N}/{Guid.NewGuid():N}/source",
            $"refs/antiphon/progress/{missing:N}/baseline-1",
        ];
        foreach (var name in kept.Concat(dropped))
            await fixture.RequiredAsync(fixture.Repository, "update-ref", name, fixture.SeedSha);

        var deleted = await new RepositoryMaintenanceService(new Antiphon.Server.Infrastructure.Data.AgentTaskSnapshotReader(db), new Antiphon.Server.Infrastructure.Data.RefProtectionReader(db), new Antiphon.Server.Infrastructure.Data.LandingOperationReader(db), fixture.Git, NullLogger.Instance)
            .SweepRefsAsync(fixture.Repository, CancellationToken.None);

        deleted.ShouldNotBeNull().Order(StringComparer.Ordinal).ToArray()
            .ShouldBe(dropped.Order(StringComparer.Ordinal).ToArray());
        (await ListAsync(fixture, "refs/antiphon/")).Concat(await ListAsync(fixture, "refs/heads/feat/c1450-keep"))
            .Order(StringComparer.Ordinal).ToArray()
            .ShouldBe(kept.Order(StringComparer.Ordinal).ToArray());
        fixture.Git.Trace.Count(a => a is ["update-ref", "--stdin"]).ShouldBe(1, "one transaction");
    }

    /// <summary>The sweep's update-ref --stdin batch is a mutating child: a journal record names its
    /// process while the reference-transaction hook holds the batch, and the record is gone after exit.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task C1450_sweep_update_ref_batch_runs_under_the_child_journal(CancellationToken ct)
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = SeedTask(db, fixture.TaskId, AgentTaskStatus.Succeeded, fixture.Repository);
        await db.SaveChangesAsync();
        var pin = $"refs/antiphon/land/{task.Id:N}/{Guid.NewGuid():N}/source";
        await fixture.RequiredAsync(fixture.Repository, "update-ref", pin, fixture.SeedSha);
        var hooks = Path.Combine(fixture.Repository, ".git", "hooks");
        Directory.CreateDirectory(hooks);
        var hook = Path.Combine(hooks, "reference-transaction");
        using var hold = ShellHold.Create();
        await File.WriteAllTextAsync(hook, "#!/bin/sh\n[ \"$1\" = prepared ] && " + hold.ReadCommand + "\nexit 0\n", ct);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        fixture.Git.HooksPathOverride = hooks;

        var common = await fixture.Git.CommonDirectoryAsync(fixture.Repository, ct);
        var children = Path.Combine(common, "antiphon", "children");
        var sweeping = new RepositoryMaintenanceService(new Antiphon.Server.Infrastructure.Data.AgentTaskSnapshotReader(db), new Antiphon.Server.Infrastructure.Data.RefProtectionReader(db), new Antiphon.Server.Infrastructure.Data.LandingOperationReader(db), fixture.Git, NullLogger.Instance)
            .SweepRefsAsync(fixture.Repository, ct);

        string? path = null;
        RepositoryChildJournal.ChildRecord? record = null;
        using (var poll = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            poll.CancelAfter(TimeSpan.FromSeconds(15));
            while (record?.ProcessId is null)
            {
                if (Directory.Exists(children))
                    path = Directory.EnumerateFiles(children, "*.json").FirstOrDefault();
                if (path is not null)
                    record = await RepositoryChildJournalReader.ReadAsync(path, ct);
                if (record?.ProcessId is not null) break;
                if (sweeping.IsCompleted) break;
                try { await Task.Delay(50, poll.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
            }
        }

        record.ShouldNotBeNull("a fencing record exists while the batch runs");
        record.ProcessId.ShouldNotBeNull("the started child is recorded");
        record.CommonDirectory.ShouldBe(common);
        record.Purpose.ShouldBeNull("the batch is the untagged journal, like every other update-ref");
        hold.Release();
        var deleted = await sweeping;
        deleted.ShouldNotBeNull().ShouldBe([pin]);
        File.Exists(path!).ShouldBeFalse("the owner deletes its record after the exact handle exited");
        Directory.EnumerateFiles(children).ShouldBeEmpty();
        var gone = await fixture.Git.RunAsync(fixture.Repository, ["show-ref", "--verify", pin], ct);
        gone.Succeeded.ShouldBeFalse("the batch applied");
    }

    /// <summary>CARD-1442 (CARD-1432 F-2). Retirement and start-ref-probe refs are never deleted.
    /// A ref whose loose file (or reflog, when one exists) is older than 24 hours is reported;
    /// a younger one, and a name that only shares the probe prefix, is not.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task C1442_sweep_reports_stale_retirement_and_start_ref_probe_without_deleting()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var terminal = SeedTask(db, fixture.TaskId, AgentTaskStatus.Succeeded, fixture.Repository);
        await db.SaveChangesAsync();

        var staleRetirement = $"refs/antiphon/retirement/{Guid.NewGuid():N}/source";
        var freshRetirement = $"refs/antiphon/retirement/{Guid.NewGuid():N}/cleanup-observed";
        const string staleProbe = "refs/antiphon/start-ref-probe";
        const string unrelated = "refs/antiphon/start-ref-probe-other";
        var dropped = $"refs/antiphon/land/{terminal.Id:N}/{Guid.NewGuid():N}/source";
        const string keptHead = "refs/heads/feat/c1442-keep";
        foreach (var name in new[] { staleRetirement, freshRetirement, staleProbe, unrelated, dropped, keptHead })
            await fixture.RequiredAsync(fixture.Repository, "update-ref", name, fixture.SeedSha);
        await AgeRefAsync(fixture, staleRetirement, TimeSpan.FromHours(25));
        await AgeRefAsync(fixture, freshRetirement, TimeSpan.FromHours(1));
        await AgeRefAsync(fixture, staleProbe, TimeSpan.FromHours(25));
        await AgeRefAsync(fixture, unrelated, TimeSpan.FromHours(25));

        var logger = new RecordingLogger();
        var deleted = await new RepositoryMaintenanceService(new Antiphon.Server.Infrastructure.Data.AgentTaskSnapshotReader(db), new Antiphon.Server.Infrastructure.Data.RefProtectionReader(db), new Antiphon.Server.Infrastructure.Data.LandingOperationReader(db), fixture.Git, logger)
            .SweepRefsAsync(fixture.Repository, CancellationToken.None);

        deleted.ShouldNotBeNull().ShouldBe([dropped]);
        var remaining = await ListAsync(fixture, "refs/antiphon/");
        remaining.ShouldContain(staleRetirement);
        remaining.ShouldContain(freshRetirement);
        remaining.ShouldContain(staleProbe);
        remaining.ShouldContain(unrelated);
        remaining.ShouldNotContain(dropped);
        (await ListAsync(fixture, keptHead)).ShouldBe([keptHead]);
        logger.Lines.Where(line => line.StartsWith("Repository maintenance transient refs ", StringComparison.Ordinal))
            .ShouldHaveSingleItem()
            .ShouldBe("Repository maintenance transient refs retirement=2 staleRetirement=1 startRefProbe=1 staleStartRefProbe=1 ageUnknown=0");
        logger.Lines.ShouldContain($"Repository maintenance stale transient ref {staleRetirement}");
        logger.Lines.ShouldContain($"Repository maintenance stale transient ref {staleProbe}");
        logger.Lines.ShouldNotContain(line => line.Contains(freshRetirement, StringComparison.Ordinal));
        logger.Lines.ShouldNotContain(line => line.Contains(unrelated, StringComparison.Ordinal));
    }

    /// <summary>Backdate the loose ref and, when git wrote one, its reflog. These namespaces do not
    /// get a reflog unless <c>core.logAllRefUpdates</c> is <c>always</c>, so the file time is the age.</summary>
    private static async Task AgeRefAsync(LandingGitFixture fixture, string fullRef, TimeSpan age)
    {
        var common = await fixture.Git.CommonDirectoryAsync(fixture.Repository, CancellationToken.None);
        var when = DateTimeOffset.UtcNow - age;
        var loose = Path.Combine(common, fullRef);
        File.Exists(loose).ShouldBeTrue(fullRef);
        var reflog = Path.Combine(common, "logs", fullRef);
        if (File.Exists(reflog))
        {
            var lines = (await File.ReadAllTextAsync(reflog)).Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            var match = Regex.Match(lines[^1], @"^(?<head>.+\s)(?<unix>\d+)(?<tail>\s[+-]\d{4}\t.*)$");
            match.Success.ShouldBeTrue(lines[^1]);
            lines[^1] = match.Groups["head"].Value + when.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture) + match.Groups["tail"].Value;
            await File.WriteAllTextAsync(reflog, string.Join('\n', lines) + "\n");
        }
        File.SetLastWriteTimeUtc(loose, when.UtcDateTime);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }

    private static async Task<string[]> ListAsync(LandingGitFixture fixture, string prefix) =>
        (await fixture.RequiredAsync(fixture.Repository, "for-each-ref", "--format=%(refname)", prefix))
        .Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static AgentTask SeedTask(AppDbContext db, Guid id, AgentTaskStatus status, string repository)
    {
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "C1450", Goal = "C1450",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = repository, RepoPath = repository, Status = status,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow,
            CompletedAt = status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled ? DateTime.UtcNow : null,
        };
        db.AgentTasks.Add(task);
        return task;
    }

    private static AgentTaskLanding Landing(Guid taskId, LandPhase phase, bool active = true) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, SchemaVersion = 3, Active = active, Phase = phase,
        Publication = LandPublicationOutcome.Unconfirmed, RepositoryPath = "/repo", WorktreePath = "/trees/x",
        CommonDirectory = "/repo/.git", GitDirectory = "/repo/.git", SourceFullRef = "refs/heads/feat/x",
        TargetFullRef = "refs/heads/master", DestinationFullRef = "refs/heads/master",
        OriginalSourceSha = new string('a', 40), TargetBeforeSha = new string('b', 40),
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    private static AgentTaskSyncDebt Debt(Guid taskId, AgentTaskSyncDebtState state) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, Attempt = 1, SettlementEventId = Guid.NewGuid(), State = state,
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };
}

using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using Shouldly;
using Antiphon.SessionRunner.Contracts;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace Antiphon.Tests.TestHelpers;

/// <summary>Real Git, external report storage and isolated PostgreSQL. Every tree is fixture-owned.</summary>
internal sealed class CompletedCardCleanupFixture : IAsyncDisposable
{
    public LandingSafetyHarness Host { get; }
    public Guid CardId { get; private set; }
    public Guid DoneColumnId { get; private set; }
    public Guid ReviewColumnId { get; private set; }
    private Guid? _activeTaskId;
    public Guid TaskId => _activeTaskId ?? Host.Fixture.TaskId;
    public string Tree { get; private set; } = "";
    public string Sentinel => Path.Combine(Tree, ".antiphon", "checkpoints", "sentinel.trx");
    public string OriginalBytes => "fixture evidence survives refusal\n";
    public Guid TargetId { get; private set; }
    public Guid EndpointId { get; private set; }

    /// <summary>CARD-1230: AgentReportStore warnings carry the reason behind artifact_unpreserved.</summary>
    public ReportStoreLog ReportLog { get; } = new();

    /// <summary>Fixture-only cohort. Shipped configuration stays Execute=false and CardDoneAfterUtc=null.</summary>
    public WorktreeResidueSettings Residue { get; } = new() { Execute = true, MinSettledMinutes = 120 };

    internal CompletedCardCleanupFixture(TimeProvider? clock, string? sourceRoot = null, string? reportRoot = null, Guid? taskId = null)
    {
        var checkout = new DirectoryInfo(AppContext.BaseDirectory);
        while (checkout is not null && !File.Exists(Path.Combine(checkout.FullName, "Antiphon.sln"))) checkout = checkout.Parent;
        var root = sourceRoot ?? Path.Combine(checkout?.FullName ?? throw new InvalidOperationException("checkout missing"),
            ".antiphon", "test-output", "c1017", Guid.NewGuid().ToString("N"));
        if (FixtureRootRefusal(root, reportRoot, Path.GetTempPath()) is { } refusal)
            throw new InvalidOperationException($"{refusal}: {root} is under {Path.GetTempPath()}; run from a checkout outside the temp directory.");
        Host = new LandingSafetyHarness(root, taskId)
        {
            Clock = clock ?? TimeProvider.System,
            ConfigureServices = services =>
            {
                if (reportRoot is not null)
                    services.Configure<DelegationSettings>(s => s.ReportStorageRoot = reportRoot);
                services.AddSingleton<CardDoneArtifactPreservation>();
                services.AddScoped<CardWorktreeCleanupExecutor>();
                services.AddScoped<ICardWorktreeExecutorStore, CardWorktreeExecutorStore>();
                services.AddScoped<ICardWorktreeMirrorCleanupStore, CardWorktreeMirrorCleanupStore>();
                services.AddScoped<ISetBasedWriter, EfSetBasedWriter>();
                services.AddScoped<ICardWorktreeCleanupStore, CardWorktreeCleanupStore>();
                services.AddScoped<IUnitOfWork, EfUnitOfWork>();
                services.AddScoped<IRowLocks, EfRowLocks>();
                services.AddScoped<ITaskWorkspaceContextStore, TaskWorkspaceContextStore>();
                services.AddScoped<ITaskWorkspaceContextReader, TaskWorkspaceContextResolver>();
                services.AddScoped<CardWorktreeCleanupService>();
                services.AddSingleton(Options.Create(Residue));
                services.AddSingleton<ILoggerProvider>(ReportLog);
            }
        };
    }

    public static async Task<CompletedCardCleanupFixture> CreateAsync(string? leaf = null, TimeProvider? clock = null,
        string? sourceRoot = null, string? reportRoot = null, bool seedReport = false)
    {
        var f = new CompletedCardCleanupFixture(clock, sourceRoot, reportRoot);
        Console.WriteLine($"C1017_FIXTURE stage=host-initialize task={f.TaskId} root={f.Host.Fixture.Root}");
        await f.Host.InitializeAsync();
        // FixtureGit ignores global configuration, while WorktreeManager starts native Git.
        // Bind both readers/writers to the fixture's LF bytes even on a CRLF-configured host.
        await f.Host.Fixture.RequiredAsync(f.Host.Fixture.Repository, "config", "core.autocrlf", "false");
        await f.Host.Fixture.RequiredAsync(f.Host.Fixture.Repository, "config", "core.eol", "lf");
        var branch = "feat/card-task-" + f.TaskId.ToString("N")[..8];
        f.Tree = Path.Combine(f.Host.Fixture.Root, "trees", leaf ?? "card-task-" + f.TaskId.ToString("N")[..8]);
        Console.WriteLine($"C1017_FIXTURE stage=worktree-create task={f.TaskId} tree={f.Tree}");
        if (leaf is null)
        {
            await using var lease = await f.Host.Services.GetRequiredService<IRepositoryMutationLease>()
                .TryAcquireAsync(f.Host.Fixture.Repository, CancellationToken.None);
            lease.ShouldNotBeNull();
            await f.Host.Services.GetRequiredService<IWorktreeManager>().CreateVerificationAsync(
                f.Host.Fixture.Repository, "task-" + f.TaskId.ToString("N")[..8], f.Host.Fixture.SeedSha, lease!, CancellationToken.None);
        }
        else await f.Host.Fixture.RequiredAsync(f.Host.Fixture.Repository, "worktree", "add", "-b", branch, f.Tree, "HEAD");
        Console.WriteLine($"C1017_FIXTURE stage=worktree-created task={f.TaskId} tree={f.Tree}");
        Directory.CreateDirectory(Path.GetDirectoryName(f.Sentinel)!);
        await File.WriteAllTextAsync(f.Sentinel, f.OriginalBytes);
        await using var db = f.Host.CreateContext();
        var project = new Project { Id = Guid.NewGuid(), Name = "c1017 " + Guid.NewGuid(), GitRepositoryUrl = "https://example.test/fixture.git", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var board = new Board { Id = Guid.NewGuid(), Project = project, Name = "fixture", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var review = new BoardColumn { Id = Guid.NewGuid(), Board = board, StateKey = "review", Name = "Review", CardStatus = CardStatus.Review, ColumnOrder = 0 };
        var done = new BoardColumn { Id = Guid.NewGuid(), Board = board, StateKey = "done", Name = "Done", CardStatus = CardStatus.Done, IsTerminal = true, ColumnOrder = 1 };
        board.Columns.Add(review); board.Columns.Add(done);
        var card = new Card { Id = Guid.NewGuid(), Board = board, BoardColumn = review, Identifier = "CARD-1017", Title = "cleanup fixture",
            Status = CardStatus.Review, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, ConcurrencyToken = Guid.NewGuid() };
        db.Cards.Add(card);
        f.CardId = card.Id; f.DoneColumnId = done.Id; f.ReviewColumnId = review.Id;
        var task = await db.AgentTasks.SingleAsync(t => t.Id == f.TaskId);
        task.CardId = card.Id; task.Attempt = 1; task.WorktreePath = f.Tree; task.WorkingDirectory = f.Tree;
        task.WorktreeBranch = branch; task.WorktreeBaseSha = f.Host.Fixture.SeedSha;
        task.CompletedAt = f.Host.Clock.GetUtcNow().UtcDateTime.AddHours(-3); task.Result = "complete canonical report\n";
        if (seedReport)
            await SeedReportAsync(f.Host.Fixture.Repository, task.Id, task.Result, CancellationToken.None);
        await db.SaveChangesAsync();
        await f.MoveAsync(f.DoneColumnId);
        await f.OptIntoFixtureCohortAsync();
        return f;
    }

    // CARD-1239/2677: a settled report can already exist. Seed its exact bytes in the fixture's
    // primary checkout so admission can verify and reuse them without waiting on another publisher.
    internal static async Task<string> SeedReportAsync(string main, Guid taskId, string result, CancellationToken ct)
    {
        var bytes = new UTF8Encoding(false, true).GetBytes(result);
        var path = Path.Combine(main, ".antiphon", "reports", taskId.ToString("D"),
            Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes, ct);
        return path;
    }

    /// <summary>One day before the immutable Done revision. Tests that refuse a cohort overwrite this.</summary>
    public async Task OptIntoFixtureCohortAsync()
    {
        await using var db = Host.CreateContext();
        var doneAt = await db.CardRevisions.AsNoTracking()
            .Where(r => r.CardId == CardId && r.ToStatus == CardStatus.Done && r.FromStatus != CardStatus.Done)
            .OrderByDescending(r => r.RevisionNumber)
            .Select(r => r.CreatedAt)
            .FirstAsync();
        Residue.Execute = true;
        SetCutoff(doneAt.AddDays(-1));
    }

    public void SetCutoff(DateTime? utc) =>
        Residue.CardDoneAfterUtc = utc is null ? null : WorktreeResidueSettings.FormatCardDoneAfterUtc(utc.Value);

    public async Task<DateTime> PersistedDoneAtAsync()
    {
        if (TargetId == Guid.Empty) await DiscoverAsync();
        await using var db = Host.CreateContext();
        return await db.CardWorktreeCleanups.AsNoTracking()
            .Where(c => c.CardId == CardId)
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => c.DoneAt)
            .FirstAsync();
    }

    public async Task SetCompletedAgeAsync(TimeSpan? age)
    {
        var now = Host.Clock.GetUtcNow().UtcDateTime;
        await ChangeTaskAsync(t => t.CompletedAt = age is null
            ? null
            : DateTime.SpecifyKind(now - age.Value, DateTimeKind.Utc));
    }

    public async Task MoveAsync(Guid column, CancellationToken ct = default)
    {
        await using var db = Host.CreateContext();
        await using var scope = Host.Services.CreateAsyncScope();
        var card = await db.Cards.SingleAsync(c => c.Id == CardId);
        var cards = new CardService(new CardStore(db), new CardContextUsageReader(db), new EfUnitOfWork(db), new EfRowLocks(db), new EfAdvisoryLocks(db), null!, null!, null!, new MockEventBus(), TimeProvider.System, null!,
            workspaceUse: scope.ServiceProvider.GetRequiredService<WorkspaceUseAdmission>());
        if (card.Status == CardStatus.Done && column != DoneColumnId)
            await cards.ReopenAsync(CardId, new ReopenCardRequest(card.ConcurrencyToken, "fixture reopen", column), ct);
        else await cards.MoveAsync(CardId, new MoveCardRequest(column, card.ConcurrencyToken, "fixture"), ct);
    }

    public async Task ChangeTaskAsync(Action<AgentTask> change)
    {
        await using var db = Host.CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == TaskId);
        change(task);
        await db.SaveChangesAsync();
    }

    public async Task CreateNextTaskAsync()
    {
        var priorId = TaskId;
        var id = Guid.NewGuid();
        var branch = "feat/card-task-" + id.ToString("N")[..8];
        var tree = Path.Combine(Host.Fixture.Root, "trees", "card-task-" + id.ToString("N")[..8]);
        await using (var lease = await Host.Services.GetRequiredService<IRepositoryMutationLease>()
                         .TryAcquireAsync(Host.Fixture.Repository, CancellationToken.None))
        {
            lease.ShouldNotBeNull();
            await Host.Services.GetRequiredService<IWorktreeManager>().CreateVerificationAsync(
                Host.Fixture.Repository, "task-" + id.ToString("N")[..8], Host.Fixture.SeedSha, lease!, CancellationToken.None);
        }
        await Host.Fixture.RequiredAsync(Host.Fixture.Repository, "push", "origin", "refs/heads/" + branch);
        await using var db = Host.CreateContext();
        var prior = await db.AgentTasks.SingleAsync(t => t.Id == priorId);
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, CardId = CardId, Role = prior.Role, Workspace = WorkspaceMode.Worktree,
            Status = AgentTaskStatus.Succeeded, WorkingDirectory = tree, RepoPath = Host.Fixture.Repository,
            WorktreePath = tree, WorktreeBranch = branch, WorktreeBaseSha = Host.Fixture.SeedSha,
            Result = prior.Result, CompletedAt = Host.Clock.GetUtcNow().UtcDateTime.AddHours(-3),
            CreatedAt = Host.Clock.GetUtcNow().UtcDateTime.AddHours(-4), MergeTargetRef = "master", Attempt = 1
        };
        prior.CardId = null; // Keep its immutable endpoint/journal history; this fixture's next task owns the current card.
        db.AgentTasks.Add(task); await db.SaveChangesAsync();
        _activeTaskId = id; Tree = tree; TargetId = EndpointId = Guid.Empty;
        Directory.CreateDirectory(Path.GetDirectoryName(Sentinel)!);
        await File.WriteAllTextAsync(Sentinel, OriginalBytes);
    }

    public async Task BindRepairOwnerAsync(bool borrowed)
    {
        await using var db = Host.CreateContext();
        var ownerId = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = ownerId, RootTaskId = ownerId, Title = "repair source", Goal = "fixture",
            Status = AgentTaskStatus.Succeeded, Workspace = WorkspaceMode.Worktree,
            WorktreePath = borrowed ? Tree : Host.Fixture.Source,
            WorktreeBranch = borrowed ? "feat/card-task-" + TaskId.ToString("N")[..8] : Host.Fixture.SourceRef,
            CreatedAt = DateTime.UtcNow
        });
        var task = await db.AgentTasks.SingleAsync(t => t.Id == TaskId);
        task.RepairSourceTaskId = ownerId;
        if (borrowed) task.Workspace = WorkspaceMode.Shared;
        await db.SaveChangesAsync();
    }

    public async Task RebindProtectedRootAsync(string kind)
    {
        if (kind == "canonical") Tree = Host.Fixture.Repository;
        else
        {
            var relocated = Path.Combine(Host.Fixture.Root, "trees", kind, Path.GetFileName(Tree));
            Directory.CreateDirectory(Path.GetDirectoryName(relocated)!);
            await Host.Fixture.RequiredAsync(Host.Fixture.Repository, "worktree", "move", Tree, relocated);
            Tree = relocated;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Sentinel)!);
        await File.WriteAllTextAsync(Sentinel, OriginalBytes);
        await ChangeTaskAsync(t => { t.WorktreePath = Tree; t.WorkingDirectory = Tree; });
    }

    public async Task BindSourceLandingAsync()
    {
        await using var db = Host.CreateContext();
        var sourceTaskId = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask { Id = sourceTaskId, RootTaskId = sourceTaskId, Title = "source publication", Goal = "fixture",
            Status = AgentTaskStatus.Succeeded, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Shared, CreatedAt = DateTime.UtcNow });
        var operationId = Guid.NewGuid();
        var common = await Host.Fixture.Git.CommonDirectoryAsync(Host.Fixture.Repository, CancellationToken.None);
        var admin = (await Host.Fixture.RequiredAsync(Tree, "rev-parse", "--absolute-git-dir")).Trim();
        var branch = "feat/card-task-" + TaskId.ToString("N")[..8];
        var destination = await Host.Fixture.Git.DestinationAsync(Host.Fixture.Repository, "refs/heads/master", CancellationToken.None);
        var publication = new AgentTaskLanding
        {
            Id = operationId, TaskId = sourceTaskId, SchemaVersion = 1, Phase = LandPhase.Complete,
            Publication = LandPublicationOutcome.Landed, VerifiedSourceSha = Host.Fixture.SeedSha,
            OriginalSourceSha = Host.Fixture.SeedSha, CommonDirectory = common, RepositoryPath = Host.Fixture.Repository,
            WorktreePath = Host.Fixture.Source, GitDirectory = admin, SourceFullRef = Host.Fixture.SourceRef,
            TargetFullRef = "refs/heads/master", DestinationFullRef = "refs/heads/master", TargetBeforeSha = Host.Fixture.SeedSha,
            RemoteConfirmedAt = DateTime.UtcNow, ObservedRemoteTargetSha = Host.Fixture.SeedSha,
            RemoteFingerprint = destination.Fingerprint, SourcePinned = true, TargetPinned = true,
            VerificationSkipReason = "exact_remote_containment", VerifiedAt = DateTime.UtcNow,
            RecoveryRefPrefix = $"refs/antiphon/land/{sourceTaskId:N}/{operationId:N}",
            ConfirmationMethod = "push-endpoint-read-fetch-ancestry", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        new AgentTaskLandingState().HasPublication(publication).ShouldBeTrue();
        db.AgentTaskLandings.Add(publication);
        await db.SaveChangesAsync();
        var recorded = await Host.Services.GetRequiredService<IWorktreeManager>().ReadVerificationCreationAsync(Tree, CancellationToken.None);
        recorded.ShouldNotBeNull();
        var creation = new VerificationCreationCoordinates(Host.Fixture.Repository, common, Tree, admin, branch, recorded!.CreationId);
        var seal = new VerificationCleanupSeal(Guid.NewGuid(), 0, creation, [], true, DateTime.UtcNow);
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == TaskId);
        var restoration = new VerificationRestoration(1, new(TaskId, operationId, Host.Fixture.SeedSha), creation.CreationId,
            true, "fixture fully restored", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Result!))), []);
        var root = Path.Combine(common, "antiphon", "verification", operationId.ToString("N"), TaskId.ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "restoration.json"), JsonSerializer.Serialize(restoration, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await db.AgentTasks.Where(t => t.Id == TaskId).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.SourceLandingOperationId, operationId).SetProperty(t => t.Role, AgentTaskRole.Mutation)
            .SetProperty(t => t.SourceLandingSha, Host.Fixture.SeedSha).SetProperty(t => t.MergeTargetRef, (string?)null)
            .SetProperty(t => t.VerificationCustodyContractVersion, 1)
            .SetProperty(t => t.VerificationCreationJson, JsonSerializer.Serialize(creation, (JsonSerializerOptions?)null))
            .SetProperty(t => t.VerificationCleanupSealJson, JsonSerializer.Serialize(seal, (JsonSerializerOptions?)null)));
        await using var lease = await Host.Services.GetRequiredService<IRepositoryMutationLease>()
            .TryAcquireAsync(Host.Fixture.Repository, CancellationToken.None);
        lease.ShouldNotBeNull();
        var request = new WorktreeRemovalRequest(WorktreeRemovalPurpose.Verification,
            new(TaskId, Host.Fixture.Repository, Tree, "refs/heads/" + branch, "refs/heads/master"), common, admin,
            Host.Fixture.SeedSha, Host.Fixture.SeedSha, null, lease!, VerificationSealId: seal.Id);
        (await Host.Services.GetRequiredService<IWorktreeRemovalEvidence>()
            .ReadVerificationAsync(request, CancellationToken.None)).ShouldNotBeNull("the excluded snapshot has genuine sealed restoration authority");
    }

    public async Task DiscoverAsync()
    {
        await using var scope = Host.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<CardWorktreeCleanupService>();
        TargetId = (await service.DiscoverAsync(CardId, CancellationToken.None)).Single();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        EndpointId = await db.CardWorktreeCleanupEndpoints.Where(e => e.TargetId == TargetId && e.EndpointIdentity == "local").Select(e => e.Id).SingleOrDefaultAsync();
    }

    public async Task<WorktreeRemoval> CleanupAsync(Action<CardWorktreeCleanupExecutor>? configure = null)
    {
        if (TargetId == Guid.Empty) await DiscoverAsync();
        await using var scope = Host.Services.CreateAsyncScope();
        configure?.Invoke(scope.ServiceProvider.GetRequiredService<CardWorktreeCleanupExecutor>());
        var result = await scope.ServiceProvider.GetRequiredService<CardWorktreeCleanupService>()
            .TryCleanupLocalAsync(TargetId, null, CancellationToken.None);
        await DiagnoseAsync(result);
        return result;
    }

    public async Task<WorktreeRemoval> CleanupDirectAsync(Guid? runId = null)
    {
        if (EndpointId == Guid.Empty) await DiscoverAsync();
        await using var scope = Host.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<CardWorktreeCleanupExecutor>()
            .TryAsync(EndpointId, runId, CancellationToken.None);
        await DiagnoseAsync(result);
        return result;
    }

    private async Task DiagnoseAsync(WorktreeRemoval result)
    {
        Console.WriteLine($"C1017_CLEANUP task={TaskId} endpoint={EndpointId} result={JsonSerializer.Serialize(result)}");
        if (result.Residue == "artifact_unpreserved" && ReportLog.Text is { Length: > 0 } warning)
            Console.WriteLine(warning);
        if (result.IsClean || !OperatingSystem.IsWindows()) return;
        try
        {
            FixtureFileDiagnostics.Write(Tree);
            FixtureFileDiagnostics.Write(Path.Combine(Tree, ".git"));
            // These commands inspect only the fixture repository, through its existing bounded runner.
            foreach (var args in new[]
                     {
                         new[] { "worktree", "list", "--porcelain" },
                         new[] { "status", "--porcelain=v1", "--untracked-files=all" },
                     })
            {
                var observed = await Host.Fixture.Git.RunAsync(Host.Fixture.Repository, args, CancellationToken.None);
                Console.WriteLine($"C1017_GIT command={string.Join(' ', args)} exit={observed.ExitCode} stdout={observed.Output} stderr={observed.Diagnostic}");
            }
        }
        catch (Exception ex) { Console.WriteLine("C1017_DIAGNOSTIC unavailable: " + ex.Message); }
    }

    /// <summary>
    /// CARD-1230: AgentReportStore refuses a report root under the OS temp directory
    /// (docs/orchestration-loop.md, report storage), and this fixture keeps its repository, so its
    /// report root, inside the checkout. From a checkout there each admitted cleanup ends artifact_unpreserved.
    /// The store falls back to a configured ReportStorageRoot, so a temp source with a persistent
    /// configured root is admitted (CARD-0824 R-5; rc ae84478d g97).
    /// </summary>
    internal static string? FixtureRootRefusal(string root, string? reportRoot, string temp) =>
        TempCheckoutRefusal(root, temp) is { } refusal && (reportRoot is null || TempCheckoutRefusal(reportRoot, temp) is not null)
            ? refusal : null;

    internal static string? TempCheckoutRefusal(string root, string temp)
    {
        var full = Path.GetFullPath(root);
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(temp));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(full, tempRoot, comparison) || full.StartsWith(tempRoot + Path.DirectorySeparatorChar, comparison)
            ? "c1017_checkout_under_temp" : null;
    }

    public async Task<string?> SentinelAsync() => File.Exists(Sentinel) ? await File.ReadAllTextAsync(Sentinel) : null;
    public async Task<int> IntentsAsync()
    {
        await using var db = Host.CreateContext();
        return await db.CardWorktreeCleanupEndpoints.CountAsync(e => e.OperationId != null);
    }
    public async Task AssertRemovedAsync()
    {
        Directory.Exists(Tree).ShouldBeFalse();
        var registrations = await Host.Fixture.Git.LiveRegistrationsAsync(Host.Fixture.Repository, CancellationToken.None);
        registrations.Any(r => r.Path == Tree).ShouldBeFalse();
        await using var db = Host.CreateContext();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == TaskId);
        (await File.ReadAllTextAsync(task.ResultFilePath!)).ShouldBe(task.Result);
        (await Host.Fixture.RequiredAsync(Host.Fixture.Remote, "rev-parse", "refs/heads/master")).Trim().ShouldBe(Host.Fixture.SeedSha);
    }
    public async ValueTask DisposeAsync()
    {
        await Host.Services.DisposeAsync();
        await Host.Schema.DisposeAsync();
        var root = Path.GetFullPath(Host.Fixture.Root);
        if (Path.GetFileName(Path.GetDirectoryName(root)) != "c1017"
            || !Guid.TryParseExact(Path.GetFileName(root), "N", out _)
            || (await File.ReadAllTextAsync(Path.Combine(Host.Fixture.Repository, "fixture-owner.txt"))).Trim() != Host.Fixture.TaskId.ToString("N"))
            throw new InvalidOperationException("C1017 fixture ownership changed");
        try
        {
            Console.WriteLine($"C1017_FIXTURE stage=delete-root task={TaskId} root={root}");
            Antiphon.Server.Infrastructure.Git.WorktreeNoFollowDelete.Delete(root);
        }
        catch (Exception ex)
        {
            FixtureFileDiagnostics.WriteLandingLocks(root, ex);
            throw;
        }
    }
}

internal sealed class ReportStoreLog : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _lines = new();
    public string Text => string.Join(" | ", _lines);
    public ILogger CreateLogger(string categoryName) =>
        categoryName == typeof(AgentReportStore).FullName ? new Sink(_lines) : NullLogger.Instance;
    public void Dispose() { }

    private sealed class Sink(ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) lines.Enqueue(formatter(state, exception));
        }
    }
}

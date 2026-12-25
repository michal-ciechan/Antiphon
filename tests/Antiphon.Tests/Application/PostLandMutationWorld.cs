using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.Application;

/// <summary>
/// A landed task with its verification task, worktree and runner: the state that a post-land mutation, its custody records and
/// its cleanup start from. The post-land mutation tests compile this file, and so do the retained classes that need the state.
/// </summary>
internal sealed class PostLandMutationWorld : IAsyncDisposable
{
    public LandingSafetyHarness Host { get; private init; } = new();
    public ISessionRunnerClient Runner { get; private set; } = null!;
    public Guid TaskId { get; private set; }
    public Guid Operation { get; private set; }
    public Guid Original { get; private set; }
    public Guid Companion { get; private set; }
    public Guid OtherCompanion { get; private set; }
    public AgentTaskService.Caller Caller => new(null, null, Host.Fixture.Repository);
    public CreateAgentTaskRequest Request(Guid card) => new("post-land battery", Role: AgentTaskRole.Mutation,
        Workspace: WorkspaceMode.Worktree, Card: card.ToString("D"), SourceLandingOperationId: Operation);
    public AgentTaskService TaskService(IServiceProvider services, DelegationSettings? settings = null)
    {
        var options = Options.Create(settings ?? new DelegationSettings());
        var db = services.GetRequiredService<AppDbContext>();
        return new(new AgentTaskStore(db), new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance), options,
            new MockEventBus(), new RecordingSessionStopper(), TimeProvider.System, NullLogger<AgentTaskService>.Instance,
            openGate: new DelegationOpenGate(new DelegationOpenGateStore(db), new EfAdvisoryLocks(db), options),
            sourceLanding: services.GetRequiredService<SourceLandingAdmission>());
    }

    /// <summary>
    /// The default world (fake runner, provisioned, custody support) is a copy of one built per
    /// test process (<see cref="PostLandWorldSnapshot"/>): the setup land is ~110 git processes.
    /// Other shapes, and ANTIPHON_TEST_WORLD_SNAPSHOT=off, build their own.
    /// </summary>
    public static Task<PostLandMutationWorld> CreateAsync(bool native = false, bool provision = true,
        bool custodySupport = true) =>
        !native && provision && custodySupport && PostLandWorldSnapshot.Enabled
            ? PostLandWorldSnapshot.CopyAsync(() => BuildAsync(false, true, true))
            : BuildAsync(native, provision, custodySupport);

    private void Wire()
    {
        Host.ConfigureServices = services =>
        {
            services.AddSingleton(Runner);
            // CARD-0604 D-19: custody support, custody reads and verification removal now
            // resolve through the TASK's runner id, so the world needs a directory, not a
            // bare client. This one has a single runner and everything resolves to it.
            services.AddSingleton<ISessionRunnerDirectory>(new SingleRunnerDirectory(Runner));
            services.AddScoped<ISourceLandingAdmissionStore, SourceLandingAdmissionStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
            services.AddScoped<SourceLandingAdmission>();
            services.AddScoped<VerificationExecutionService>();
            services.AddScoped<IVerificationExecutionStore, VerificationExecutionStore>();
            services.AddScoped<IRowLocks, EfRowLocks>();
            services.AddScoped<IVerificationCleanupStore, VerificationCleanupStore>();
            services.AddScoped<IRunnerSlotStore, RunnerSlotStore>();
            services.AddScoped<IVerificationCustodyReleaseRecorder, VerificationCustodyReleaseRecorder>();
            services.AddScoped<ISetBasedWriter, EfSetBasedWriter>();
            services.AddScoped<VerificationCleanupService>();
        };
    }

    /// <summary>The identities a snapshot copy restores; paths are rewritten by the caller.</summary>
    internal PostLandWorldSnapshot.WorldState Capture() => new(Host.Fixture.TaskId, Host.Fixture.SeedSha,
        TaskId, Operation, Original, Companion, OtherCompanion,
        (Runner as FakeSessionRunnerClient)?.VerificationStoreId, Host.Verifier.Calls, [.. Host.Verifier.Invocations]);

    internal static PostLandMutationWorld FromSnapshot(string root, PostLandWorldSnapshot.WorldState state,
        IsolatedTestSchema schema, Func<string, string> rewrite)
    {
        var world = new PostLandMutationWorld
        {
            Host = new LandingSafetyHarness(root, state.HostTaskId),
            Runner = new FakeSessionRunnerClient { VerificationStoreId = state.VerificationStoreId },
            TaskId = state.TaskId, Operation = state.Operation, Original = state.Original,
            Companion = state.Companion, OtherCompanion = state.OtherCompanion,
        };
        world.Wire();
        world.Host.Attach(schema, state.SeedSha);
        world.Host.Verifier.Calls = state.VerifierCalls;
        foreach (var (worktree, filter) in state.VerifierInvocations)
            world.Host.Verifier.Invocations.Add((rewrite(worktree), filter));
        return world;
    }

    private static async Task<PostLandMutationWorld> BuildAsync(bool native, bool provision, bool custodySupport)
    {
        var world = new PostLandMutationWorld();
        world.Runner = native
            ? new DirectSessionRunnerClient(Path.Combine(world.Host.Fixture.Root, "runner"), "modern")
                { AdvertiseVerificationCustody = custodySupport }
            : new FakeSessionRunnerClient { VerificationStoreId = custodySupport ? Guid.NewGuid() : null };
        world.Wire();
        await world.Host.InitializeAsync();
        try
        {
        // WorktreeManager deliberately uses production Git I/O. Pin the fixture's local
        // checkout policy too, so it agrees with FixtureGit's isolated global config.
        await world.Host.Fixture.RequiredAsync(world.Host.Fixture.Repository, "config", "core.autocrlf", "false");
        await world.Host.RunAsync();
        await using (var db = world.Host.CreateContext())
        {
            var project = new Project { Id = Guid.NewGuid(), Name = "custody fixture", GitRepositoryUrl = "https://example.test/custody.git" };
            var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "custody fixture" };
            var column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, Name = "Backlog", StateKey = "backlog", CardStatus = CardStatus.Backlog };
            db.Projects.Add(project); db.Boards.Add(board); db.BoardColumns.Add(column);
            var cards = Enumerable.Range(1, 3).Select(i => new Card { Id = Guid.NewGuid(), BoardId = board.Id,
                BoardColumnId = column.Id, Identifier = $"CARD-{i:0000}", Title = "fixture " + i }).ToArray();
            db.Cards.AddRange(cards);
            world.Original = cards[0].Id; world.Companion = cards[1].Id; world.OtherCompanion = cards[2].Id;
            (await db.AgentTasks.SingleAsync(t => t.Id == world.Host.Fixture.TaskId)).CardId = world.Original;
            world.Operation = (await db.AgentTaskLandings.SingleAsync(o => o.TaskId == world.Host.Fixture.TaskId)).Id;
            await db.SaveChangesAsync();
        }
        if (!provision) return world;
        await using var scope = world.Host.Services.CreateAsyncScope();
        world.TaskId = (await world.TaskService(scope.ServiceProvider).CreateAsync(world.Request(world.Companion), world.Caller, default)).Id;
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await context.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
        await using var lease = await world.Host.Services.GetRequiredService<IRepositoryMutationLease>().TryAcquireAsync(task.RepoPath!, default);
        await scope.ServiceProvider.GetRequiredService<DelegationWorktreeService>().CreateForTaskAsync(task, lease!, default);
        await context.SaveChangesAsync();
        return world;
        }
        catch { await world.DisposeAsync(); throw; }
    }

    public async Task<VerificationExecutionBinding> ReserveAsync()
    {
        await using var scope = Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var task = await db.AgentTasks.FromSqlInterpolated($"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {TaskId} FOR UPDATE").SingleAsync();
        var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Starting,
            Cwd = task.WorktreePath!, StartedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, AgentKind = AgentKind.Raw };
        db.AgentSessions.Add(session);
        task.AgentSessionId = session.Id; task.Status = AgentTaskStatus.Dispatched;
        var binding = await scope.ServiceProvider.GetRequiredService<VerificationExecutionService>().ReserveAsync(task, session, default);
        await db.SaveChangesAsync(); await tx.CommitAsync(); return binding;
    }
    public AgentLaunchSpec Spec(VerificationExecutionBinding binding) => new("custody fixture", AgentKind.Raw,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), ["/d", "/c", "exit", "0"],
        new Dictionary<string, string>(), binding.Creation.WorktreePath, 80, 24, SessionId: binding.Generation.SessionId, VerificationBinding: binding);
    public async Task<string> PathAsync()
    {
        await using var db = Host.CreateContext(); return (await db.AgentTasks.SingleAsync(t => t.Id == TaskId)).WorktreePath!;
    }
    public async Task<string> EvidencePathAsync()
    {
        await using var db = Host.CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == TaskId);
        var creation = JsonSerializer.Deserialize<VerificationCreationCoordinates>(task.VerificationCreationJson!)!;
        return Path.Combine(creation.CommonGitDirectory, "antiphon", "verification", Operation.ToString("N"), TaskId.ToString("N"), "restoration.json");
    }
    public async Task WriteRestorationAsync(VerificationOutput[] outputs)
    {
        await using var db = Host.CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == TaskId);
        var creation = JsonSerializer.Deserialize<VerificationCreationCoordinates>(task.VerificationCreationJson!)!;
        var restoration = new VerificationRestoration(1, new(TaskId, Operation, task.SourceLandingSha!), creation.CreationId,
            true, "ordinary fixture completed; no PCs executed", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Result!))), outputs);
        var path = await EvidencePathAsync(); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(restoration, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
    /// <summary>
    /// CARD-0604 D-19: the exact restoration bytes a REMOTE runner would return from its own
    /// evidence root. Written locally too, so a test can compare the two reads.
    /// </summary>
    public async Task<byte[]> RestorationBytesAsync(params VerificationOutput[] outputs)
    {
        await WriteRestorationAsync(outputs);
        return await File.ReadAllBytesAsync(await EvidencePathAsync());
    }

    public async Task TerminalAsync(Guid? sessionId = null)
    {
        await using var db = Host.CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == TaskId); task.Status = AgentTaskStatus.Succeeded; task.Result = "fixture result";
        if (sessionId is Guid id) (await db.AgentSessions.SingleAsync(s => s.Id == id)).Status = SessionStatus.Stopped;
        await db.SaveChangesAsync();
    }

    public async Task CancelOpenAsync()
    {
        await using var db = Host.CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == TaskId);
        task.Status = AgentTaskStatus.Canceled;
        await db.SaveChangesAsync();
    }

    public static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public VerificationCustodyReceipt ValidReceipt(VerificationExecutionBinding binding)
    {
        var now = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);
        var host = new VerificationHostIdentity(binding.RunnerStoreId, Guid.NewGuid(), Guid.NewGuid(),
            Math.Max(1, Environment.ProcessId), now);
        return new(1, binding, host, 3, now, now, "JobObjectBasicAccountingInformation", 0, true,
            VerificationCustodyState.Exited, 124, now);
    }

    public async Task SeedImportedReceiptAsync(VerificationExecutionBinding binding, VerificationCustodyReceipt receipt,
        VerificationHostIdentity? storedHost = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, WebJson);
        await using var db = Host.CreateContext();
        var row = await db.VerificationExecutions.SingleAsync(e => e.Id == binding.ExecutionId);
        row.ReceiptBytes = bytes;
        row.HostIdentityJson = JsonSerializer.Serialize(storedHost ?? receipt.Host);
        row.ReceiptDigest = Convert.ToHexString(SHA256.HashData(bytes));
        row.ReceiptImportedAt = DateTime.UtcNow;
        row.CustodyReason = receipt.Disposition.ToString();
        await db.SaveChangesAsync();
    }

    public static bool IsDestructive(IReadOnlyList<string> arguments) =>
        arguments.Contains("remove") || arguments.Contains("--force")
        || (arguments.Contains("update-ref") && arguments.Contains("-d"));

    public async ValueTask DisposeAsync()
    {
        if (Runner is IAsyncDisposable disposable) await disposable.DisposeAsync();
        await Host.DisposeAsync();
    }
}

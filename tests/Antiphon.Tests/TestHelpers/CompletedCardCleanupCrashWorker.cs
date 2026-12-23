using System.Text.Json;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

/// <summary>Parent owns the disposable clone, checkout and worker. The child can spend just one visit.</summary>
internal static class CompletedCardCleanupCrashWorker
{
    internal const string Marker = "ANTIPHON_C1033_DEBIT_WORKER";
    private const string Connection = "ANTIPHON_C1033_TEST_CONNECTION";
    private const string Cut = "after-debit";
    private sealed record Request(string Root, Guid Owner, Guid TaskId, Guid EndpointId, string SeedSha);

    internal static async Task CrashAsync(CompletedCardCleanupFixture f)
    {
        var root = f.Host.Fixture.Root;
        var owner = Guid.NewGuid();
        await File.WriteAllTextAsync(Path.Combine(root, "owner"), owner.ToString());
        var ready = Path.Combine(root, "debit-ready");
        var request = new Request(root, owner, f.TaskId, f.EndpointId, f.Host.Fixture.SeedSha);
        var prepared = CrashWorkerProcess.Prepare(new(Marker, JsonSerializer.Serialize(request), Connection,
            f.Host.Schema.ConnectionString, "/*/*/CardWorktreeCleanupRecoveryTests/C1033_AdmissionPrecedesIo", ready, Cut));
        await using var worker = CrashWorkerProcess.Start(prepared);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var observed = await CrashWorkerProcess.ObserveAsync(worker.Process, ready, Cut, deadline.Token);
        observed.Error.ShouldBeNull();
        observed.Outcome.ShouldBe("accepted");
        observed.Pid.ShouldBe(worker.Process.Id);
        worker.Process.Kill(entireProcessTree: true);
        await worker.Process.WaitForExitAsync(deadline.Token);
    }

    internal static async Task RunAsync(string payload)
    {
        var r = JsonSerializer.Deserialize<Request>(payload)!;
        var checkout = new DirectoryInfo(AppContext.BaseDirectory);
        while (checkout is not null && !File.Exists(Path.Combine(checkout.FullName, "Antiphon.sln"))) checkout = checkout.Parent;
        var parent = Path.Combine(checkout!.FullName, ".antiphon", "test-output", "c1017");
        if (Path.GetDirectoryName(Path.GetFullPath(r.Root)) != parent || !Guid.TryParseExact(Path.GetFileName(r.Root), "N", out _)
            || r.Owner == Guid.Empty || await File.ReadAllTextAsync(Path.Combine(r.Root, "owner")) != r.Owner.ToString())
            throw new InvalidOperationException("unowned fixture");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(Environment.GetEnvironmentVariable(Connection)!));
        var endpoint = await db.CardWorktreeCleanupEndpoints.Include(e => e.Target).ThenInclude(t => t.Cleanup)
            .SingleAsync(e => e.Id == r.EndpointId && e.Target.TaskId == r.TaskId, ct);
        if (endpoint.WorktreePath != Path.Combine(r.Root, "trees", "card-task-" + r.TaskId.ToString("N")[..8]))
            throw new InvalidOperationException("foreign endpoint");
        // The parent owns disposal. Drive the real sweep to its first Git boundary.
        var fixture = new CompletedCardCleanupFixture(null, r.Root, taskId: r.TaskId);
        fixture.SetCutoff(endpoint.Target.Cleanup.DoneAt.AddDays(-1));
        fixture.Host.Attach(new IsolatedTestSchema("worker-observer-only", Environment.GetEnvironmentVariable(Connection)!), r.SeedSha);
        fixture.Host.Fixture.Git.BeforeCommandAsync = async (_, _, token) =>
        {
            await File.WriteAllTextAsync(Path.Combine(r.Root, "debit-ready"),
                JsonSerializer.Serialize(new { cut = Cut, worker = Environment.ProcessId }), token);
            await Task.Delay(Timeout.Infinite, token);
        };
        await new CompletedCardSchedulingFixture(fixture).RunAsync(ct);
        throw new InvalidOperationException("scheduled visit did not reach inspection");
    }
}

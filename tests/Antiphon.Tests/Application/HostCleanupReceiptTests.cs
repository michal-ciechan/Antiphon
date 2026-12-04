using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.HostCleanupReceiptFixture;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class HostCleanupReceiptTests
{
    [Test]
    public async Task Reclaimed_bytes_exclude_worktree_backlog()
    {
        var f = new Fixture();
        var receipt = f.Receipt();
        var scratch = f.Candidate(4096, "/virtual/scratch") with
        {
            Family = "task-scratch", Worktree = false, Disposition = "eligible", ReservedBytes = 4096,
            Outcome = "removed", ReclaimedBytes = 2048,
        };
        receipt = receipt with { Candidates = [.. receipt.Candidates, scratch], Attempts = 1, ReservedBytes = 4096 };
        await f.Service.IngestAsync(receipt, default);
        var page = (await f.Service.ReadAsync(f.BoardId, receipt.RunId, 0, 50, default)).ShouldNotBeNull();
        page.ReclaimedBytes.ShouldBe(2048, "C826.scratch-only-reclamation");
        page.EligibleWorktreeBytes.ShouldBe(20 * GiB, "C826.separate-worktree-bytes");
    }

    [Test]
    public async Task Receipt_replay_is_idempotent()
    {
        var f = new Fixture();
        var receipt = f.Receipt();
        (await f.Service.IngestAsync(receipt, default)).ShouldBe(receipt.RunId, "C826.receipt-persisted");
        (await f.Service.IngestAsync(receipt, default)).ShouldBe(receipt.RunId, "C826.receipt-replay-id");
        f.Store.Runs.Snapshot().Count.ShouldBe(1, "C826.one-run");
        f.Store.Runs.Snapshot().Single().Candidates.Count.ShouldBe(1, "C826.one-candidate");
        f.Events.Names.Count.ShouldBe(1, "C826.one-invalidation");
    }

    [Test]
    public async Task Changed_receipt_digest_is_refused()
    {
        var f = new Fixture();
        var receipt = f.Receipt();
        await f.Service.IngestAsync(receipt, default);
        var error = await Should.ThrowAsync<ConflictException>(() =>
            f.Service.IngestAsync(receipt with { FreeBytesAfter = 1 }, default));
        error.Code.ShouldBe("host_cleanup_receipt_conflict", "C826.receipt-integrity");
        f.Store.Runs.Snapshot().Single().FreeBytesAfter
            .ShouldBe(receipt.FreeBytesAfter, "C826.original-receipt-retained");
    }

    [Test]
    public async Task Partial_receipt_is_not_complete_success()
    {
        var f = new Fixture();
        var receipt = f.Receipt() with
        {
            Candidates = [f.Candidate(4096) with
            {
                Family = "task-scratch", Worktree = false, Disposition = "eligible", ReservedBytes = 4096,
                Outcome = "partial", ReclaimedBytes = 100,
            }],
            Attempts = 1, ReservedBytes = 4096,
        };
        await f.Service.IngestAsync(receipt, default);
        var page = (await f.Service.ReadAsync(f.BoardId, receipt.RunId, 0, 50, default)).ShouldNotBeNull();
        page.Complete.ShouldBeFalse("C826.partial-not-complete");
        page.Candidates.Single().Outcome.ShouldBe("partial");
        f.Store.Runs.Snapshot().Single().ReservedBytes.ShouldBe(4096);
    }

    [Test]
    public async Task Null_sample_never_becomes_zero_usage()
    {
        var f = new Fixture();
        var receipt = f.Receipt() with
        {
            SampleComplete = false, NamespaceAllocatedBytes = null,
            DiskCapacityBytes = null, FreeBytesBefore = null, FreeBytesAfter = null,
        };
        await f.Service.IngestAsync(receipt, default);
        var page = (await f.Service.ReadAsync(f.BoardId, receipt.RunId, 0, 50, default)).ShouldNotBeNull();
        page.Sample.NamespaceAllocatedBytes.ShouldBeNull("C826.unknown-not-zero");
        page.Sample.FreeBytesAfter.ShouldBeNull();
        page.Sample.SampledAt.ShouldBe(receipt.SampledAt);
        page.Sample.Complete.ShouldBeFalse();
    }

    private sealed class Fixture : HostCleanupReceiptFixture
    {
        public Fixture()
        {
            var database = new InMemoryDatabase();
            var unitOfWork = database.OpenUnitOfWork();
            Store = new StoreFake(unitOfWork);
            Service = new HostCleanupService(Store, unitOfWork, new InMemorySetBasedWriter(database), Events, Clock);
        }

        public StoreFake Store { get; }
        public HostCleanupService Service { get; }
    }

    private sealed class StoreFake : IHostCleanupStore
    {
        private HostCleanupRun? _pending;
        public InMemoryRows<HostCleanupRun> Runs { get; }

        public StoreFake(InMemoryUnitOfWork unitOfWork)
        {
            Runs = unitOfWork.Database.Table(new InMemoryRows<HostCleanupRun>(row => row.Id), row => row.Id);
            unitOfWork.Participate(Flush, () => _pending = null);
        }

        private void Flush()
        {
            if (_pending is { } run)
                Runs.Insert(run);
            _pending = null;
        }

        public void Add(HostCleanupRun run) => _pending = run;
        public Task<HostCleanupRun?> FindAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Runs.FirstOrDefault(row => row.Id == id));
        public Task<HostCleanupRun?> FindForBoardAsync(Guid boardId, Guid id, CancellationToken ct) =>
            Task.FromResult(Runs.FirstOrDefault(row => row.Id == id && row.BoardId == boardId));
        public Task<HostCleanupRun?> FindPendingAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Runs.FirstOrDefault(row => row.Id == id && row.InvalidationPending));
        public Task<IReadOnlyList<Guid>> ListPendingIdsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>(Runs.Snapshot().Where(row => row.InvalidationPending)
                .OrderBy(row => row.PlannedAt).ThenBy(row => row.Id).Select(row => row.Id).Take(200).ToArray());

        public Task<(int Count, IReadOnlyList<HostCleanupCandidate> Rows)> ReadCandidatesAsync(
            Guid runId, int offset, int take, CancellationToken ct)
        {
            var rows = Runs.FirstOrDefault(row => row.Id == runId)?.Candidates ?? [];
            return Task.FromResult<(int, IReadOnlyList<HostCleanupCandidate>)>(
                (rows.Count, rows.OrderBy(row => row.Ordinal).Skip(offset).Take(take).ToArray()));
        }
    }
}

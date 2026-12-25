using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public class AlertPersistenceTests
{
    [Test]
    public async Task An_oversized_detail_is_clipped_to_fit_rather_than_dropped()
    {
        const string head = "the problem this alert exists to report";
        var alert = await RaiseAsync(new AlertRaise(
            AlertSeverity.Critical, "reconciler", new string('T', 900),
            Detail: head + new string('x', 20_000)));

        alert.Detail.ShouldNotBeNull();
        alert.Detail.Length.ShouldBe(Alert.DetailMaxLength);
        alert.Detail.ShouldStartWith(head);
        alert.Detail.ShouldEndWith("…");
        alert.Title.Length.ShouldBe(Alert.TitleMaxLength);
    }

    [Test]
    public async Task A_detail_that_fits_is_stored_verbatim()
    {
        var detail = new string('x', Alert.DetailMaxLength);
        var alert = await RaiseAsync(new AlertRaise(
            AlertSeverity.Warning, "reconciler", "census", Detail: detail));

        alert.Detail.ShouldBe(detail);
    }

    [Test]
    public async Task An_oversized_dedup_key_is_clipped_rather_than_dropped()
    {
        var alert = await RaiseAsync(new AlertRaise(
            AlertSeverity.Warning, "reconciler", "census", Detail: "short", DedupKey: new string('k', 900)));

        alert.DedupKey.Length.ShouldBe(Alert.DedupKeyMaxLength);
    }

    private static async Task<Alert> RaiseAsync(AlertRaise raise)
    {
        var unit = new InMemoryDatabase().OpenUnitOfWork();
        var store = new AlertStoreFake(unit);
        using var provider = new ServiceCollection().BuildServiceProvider();
        var service = new AlertService(store, unit, new MockEventBus(), new NullAlertRouter(),
            provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            NullLogger<AlertService>.Instance);

        await service.RaiseAsync(raise, CancellationToken.None);

        return store.Saved.ShouldNotBeNull();
    }

    private sealed class AlertStoreFake : IAlertStore
    {
        private Alert? _pending;

        public AlertStoreFake(InMemoryUnitOfWork unit)
        {
            unit.Participate(
                () => { Saved = _pending; _pending = null; },
                () => _pending = null);
        }

        public Alert? Saved { get; private set; }

        public void Add(Alert alert) => _pending = alert;

        public void Detach(Alert alert) => _pending = null;

        public Task<bool> ExistsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> IsQueuedRevisionAsync(Guid taskId, Guid revision, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> TryAdvanceAdmissionAsync(AdmissionQueueEntry entry, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
